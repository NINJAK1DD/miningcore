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
    private sealed record Witness(string Version);
    private static readonly ConditionalWeakTable<IDbTransaction,Witness> witnesses = new();
    internal const string VersionSql = "n.oid::text||':'||n.xmin::text";

    internal static void Remember(IDbTransaction tx, string version)
    {
        if(tx.IsolationLevel != IsolationLevel.ReadCommitted ||
            witnesses.GetValue(tx,_=>new Witness(version)).Version != version)
            throw new InvalidDataException("Ledger namespace changed or cannot be verified in this transaction");
    }

    internal static void Forget(IDbTransaction tx) => witnesses.Remove(tx);

    internal static async Task VerifyAsync(IDbConnection con, IDbTransaction tx, CancellationToken ct)
    {
        if(witnesses.TryGetValue(tx,out var witness) && !await con.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT FROM pg_catalog.pg_namespace n WHERE n.oid=split_part(@version,':',1)::oid AND "+
            VersionSql+"=@version)",new {version=witness.Version},tx,cancellationToken:ct)))
            throw new InvalidDataException("Ledger namespace changed before commit; transaction rolled back");
    }
}
