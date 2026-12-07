using System.Data;
using Dapper;

namespace Miningcore.Persistence.Postgres.Repositories;

// Bound at ownership acquisition, not inferred from whatever a later wallet
// connection happens to resolve. All six physical relations must be visible
// in the ownership namespace. Missing tables never authorize a wallet send.
internal static class WalletLedger
{
    private const string Relations = @" FROM pg_catalog.pg_class o
        JOIN pg_catalog.pg_namespace n ON n.oid=o.relnamespace
        CROSS JOIN LATERAL (SELECT string_agg(c.oid::text, '/' ORDER BY names.pos) AS ids
          FROM unnest(ARRAY['payout_manager_ownership','balances','miner_settings','balance_changes','payments','payment_batches'])
            WITH ORDINALITY AS names(name,pos)
          JOIN pg_catalog.pg_class c ON c.oid=pg_catalog.to_regclass(names.name)
          WHERE c.relnamespace=n.oid AND c.relkind IN ('r','p') AND NOT pg_catalog.row_security_active(c.oid)
          HAVING count(*)=6) ids
        WHERE o.oid=pg_catalog.to_regclass('payout_manager_ownership')";
    internal static Task<string> CaptureAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct) =>
        con.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT ids.ids"+Relations,transaction:tx,cancellationToken:ct));

    internal static async Task PinAsync(IDbConnection con,IDbTransaction tx,string expected,CancellationToken ct)
    {
        var binding=await con.QuerySingleOrDefaultAsync<(string Version,long Xid,string Path)>(new CommandDefinition(
            "SELECT "+LedgerNamespaceGuard.VersionSql+@",pg_catalog.pg_current_xact_id()::text::bigint,
            pg_catalog.set_config('search_path',pg_catalog.format('pg_catalog,%I,pg_temp',n.nspname),true)"+
            Relations+" AND ids.ids=@expected",new {expected},tx,cancellationToken:ct));
        if(binding.Version==null) throw new InvalidDataException("Wallet accounting tables do not match the payout owner's ledger");
        LedgerNamespaceGuard.Remember(tx,binding.Version,binding.Xid);
        await con.ExecuteAsync(new CommandDefinition(@"LOCK TABLE ONLY payout_manager_ownership, ONLY balances,
            ONLY miner_settings, ONLY balance_changes, ONLY payments, ONLY payment_batches IN ACCESS SHARE MODE",
            transaction:tx,cancellationToken:ct));
        if(await CaptureAsync(con,tx,ct)!=expected)
            throw new InvalidDataException("Wallet accounting tables changed while binding the payout ledger");
    }
}
