using System.Data;
using System.Runtime.CompilerServices;
using Dapper;

namespace Miningcore.Persistence.Postgres.Repositories;

// Table locks protect the relation OIDs, but do not pin the namespace name on
// all supported PostgreSQL versions. Compare its catalog row version using a
// fresh READ COMMITTED snapshot after the last write, before allowing COMMIT.
// xmin also detects a rename followed by a rename back between statements.
internal static class LedgerNamespaceGuard
{
    private sealed record Witness(string Version,long TransactionId)
    {
        internal string ShareRoutes { get; set; }
        internal Dictionary<string,string> LeafRelations { get; } = new(StringComparer.Ordinal);
    }
    private static readonly ConditionalWeakTable<IDbTransaction,Witness> witnesses = new();
    internal const string VersionSql = "n.oid::text||':'||n.xmin::text";

    internal static void Remember(IDbTransaction tx, string version,long transactionId)
    {
        if(tx.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new LedgerVerificationException("Ledger verification requires a READ COMMITTED transaction");
        // Npgsql may reuse the public transaction object, including across
        // independently managed transactions on an already-open connection.
        if(witnesses.TryGetValue(tx,out var prior) && prior.TransactionId==transactionId)
        {
            if(prior.Version!=version) throw new LedgerNamespaceChangedException();
            return;
        }
        witnesses.AddOrUpdate(tx,new Witness(version,transactionId));
    }

    internal static void Forget(IDbTransaction tx) => witnesses.Remove(tx);
    internal static void RememberShareRoutes(IDbTransaction tx,string routes) => witnesses.GetValue(tx,
        _=>throw new LedgerVerificationException("Missing payout transaction witness")).ShareRoutes=routes;
    internal static void RememberLeafRelations(IDbTransaction tx,string[] names,string[] ids)
    {
        var bound=witnesses.GetValue(tx,_=>throw new LedgerVerificationException("Missing payout transaction witness")).LeafRelations;
        for(var i=0;i<names.Length;i++)
            if(!ids[i].Contains('@'))
            {
                if(bound.TryGetValue(names[i],out var prior) && prior!=ids[i]) throw new LedgerNamespaceChangedException();
                bound[names[i]]=ids[i];
            }
    }

    internal static async Task VerifyAsync(IDbConnection con, IDbTransaction tx, CancellationToken ct)
    {
        if(witnesses.TryGetValue(tx,out var witness) && !await con.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT FROM pg_catalog.pg_namespace n WHERE n.oid=split_part(@version,':',1)::oid AND "+
            VersionSql+@"=@version) AND NOT EXISTS(SELECT FROM unnest(@names::text[],@ids::oid[]) AS leaf(name,id)
                WHERE pg_catalog.to_regclass(leaf.name)::oid IS DISTINCT FROM leaf.id OR EXISTS(
                    SELECT FROM pg_catalog.pg_inherits WHERE inhparent=leaf.id))",
            new {version=witness.Version,names=witness.LeafRelations.Keys.ToArray(),ids=witness.LeafRelations.Values.ToArray()},tx,cancellationToken:ct)))
            throw new LedgerNamespaceChangedException();
        if(witness?.ShareRoutes is {} expected && !await con.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT "+WalletLedger.RouteVersion+"=@expected",new {expected},tx,cancellationToken:ct)))
            throw new LedgerVerificationException("Share partition routing changed before financial commit");
    }
}

// This can only originate before CommitAsync, never from an unknown commit outcome.
internal class LedgerVerificationException(string message,Exception inner=null) : Exception(message,inner);

internal sealed class BeamIntakeLedgerChangedException() :
    LedgerVerificationException("Beam intake no longer reaches the database approved at startup");

internal sealed class LedgerNamespaceChangedException() :
    LedgerVerificationException("Ledger namespace changed before commit; transaction rolled back");
