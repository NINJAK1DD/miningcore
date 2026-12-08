using System.Data;
using Dapper;

namespace Miningcore.Persistence.Postgres.Repositories;

// Bound at ownership acquisition, not inferred from whatever a later wallet
// connection happens to resolve. All six physical relations must be visible
// in the ownership namespace. Missing tables never authorize a wallet send.
internal static class WalletLedger
{
    internal enum Scope { Wallet, Intake, AccountedIntake, Reward, Pps, Pearl, Retention }
    internal sealed record Snapshot(string Wallet, string Intake, string AccountedIntake, string Reward, string Pps, string Pearl, string Retention)
    {
        internal string JournalOrigin { get; init; }
        internal string For(Scope scope) => scope switch
        {
            Scope.Wallet => Wallet, Scope.Intake => Intake, Scope.AccountedIntake => AccountedIntake,
            Scope.Reward => Reward, Scope.Pps => Pps, Scope.Pearl => Pearl, Scope.Retention => Retention,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
    }

    private static readonly string[] Common = ["payout_manager_ownership", "balances", "miner_settings", "balance_changes", "payments", "payment_batches"];
    private static readonly string[] Reward = [.. Common, "blocks", "shares"];
    private static readonly string[] Intake = ["payout_manager_ownership", "blocks", "shares"];
    private static readonly string[] BeamReservation = [.. Intake, "beam_proof_claims", "beam_journal_receipts", "beam_receipt_gate", "beam_receipt_windows"];
    // A replay of an identified non-PPS envelope checks the receipt and credit evidence.
    private static readonly string[] AccountedIntake = [.. Intake, "share_accounting_groups", "pps_share_credits"];
    private static readonly string[] Pps = [.. Reward, "share_accounting_groups", "pps_credit_remainders", "pps_share_credits", "pps_arithmetic_transitions"];
    private static readonly string[] Pearl = [.. Reward, "pearl_payout_intents", "pearl_payout_holds"];
    private static readonly string[] Retention = ["payout_manager_ownership", "shares", "balance_changes", "pps_share_credits", "share_accounting_groups", "share_accounting_prune_state"];
    private static string[] Names(Scope scope) => scope switch
    {
        Scope.Wallet => Common, Scope.Intake => Intake, Scope.AccountedIntake => AccountedIntake,
        Scope.Reward => Reward, Scope.Pps => Pps, Scope.Pearl => Pearl, Scope.Retention => Retention,
        _ => throw new ArgumentOutOfRangeException(nameof(scope))
    };
    // Capture physical routes, not just the stable partitioned parent OID.
    // Catalog reads do not lock unrelated leaves during ordinary intake.
    internal const string RouteVersion = @"(WITH RECURSIVE tree(parent,child,pending) AS (
        SELECT inhparent,inhrelid,inhdetachpending FROM pg_catalog.pg_inherits WHERE inhparent=pg_catalog.to_regclass('shares')
        UNION ALL SELECT i.inhparent,i.inhrelid,i.inhdetachpending FROM pg_catalog.pg_inherits i JOIN tree t ON t.child=i.inhparent)
        SELECT pg_catalog.encode(pg_catalog.sha256(pg_catalog.convert_to(coalesce(pg_catalog.jsonb_agg(pg_catalog.jsonb_build_array(
            parent::text,child::text,pending,c.relpartbound::text) ORDER BY parent,child)::text,'[]'),'UTF8')),'hex')
        FROM tree JOIN pg_catalog.pg_class c ON c.oid=tree.child)";
    private const string RelationId = @"c.oid::text || CASE WHEN c.relkind='p' AND c.oid=pg_catalog.to_regclass('shares')
        THEN '@'||"+RouteVersion+" ELSE '' END";
    private const string Relations = @" FROM pg_catalog.pg_class o
        JOIN pg_catalog.pg_namespace n ON n.oid=o.relnamespace
        CROSS JOIN LATERAL (SELECT string_agg("+RelationId+@", '/' ORDER BY names.pos) AS ids
          FROM pg_catalog.unnest(@names::text[])
            WITH ORDINALITY AS names(name,pos)
          JOIN pg_catalog.pg_class c ON c.oid=pg_catalog.to_regclass(names.name)
          WHERE c.relnamespace=n.oid AND c.relkind IN ('r','p') AND NOT pg_catalog.row_security_active(c.oid)
          HAVING count(*)=pg_catalog.cardinality(@names::text[])) ids
        WHERE o.oid=pg_catalog.to_regclass('payout_manager_ownership')";
    private static Task<string> CaptureAsync(IDbConnection con,IDbTransaction tx,string[] names,CancellationToken ct) =>
        con.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT ids.ids"+Relations,new { names },tx,cancellationToken:ct));

    internal static Task<string> JournalRelationsAsync(IDbConnection con,IDbTransaction tx,Scope scope) =>
        JournalRelationsAsync(con,tx,Names(scope),true);

    internal static Task<string> BeamReservationRelationsAsync(IDbConnection con,IDbTransaction tx,bool offline) =>
        JournalRelationsAsync(con,tx,BeamReservation,offline);

    private static async Task<string> JournalRelationsAsync(IDbConnection con,IDbTransaction tx,string[] names,bool offline)
    {
        if(tx != null)
        {
            await con.ExecuteAsync("LOCK TABLE ONLY "+string.Join(", ONLY ",names)+" IN ACCESS SHARE MODE",transaction:tx);
            // Offline import/rebind/retirement: pin the leaves as well. Unlike
            // live intake, these operations must protect a whole mixed file.
            if(offline && names.Contains("shares"))
                await con.ExecuteAsync("LOCK TABLE shares IN ACCESS SHARE MODE",transaction:tx);
        }
        return await CaptureAsync(con,tx,names,default);
    }

    internal static async Task<Snapshot> CaptureAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct)
    {
        // All scopes must derive from the same statement snapshot. An optional
        // scheme's missing migration must not stop unrelated coin families.
        var names=Pps.Concat(Pearl).Concat(Retention).Distinct().ToArray();
        var relations=(await con.QueryAsync<(string Name,string Id)>(new CommandDefinition(@"
            SELECT s.name,"+RelationId+@" FROM pg_catalog.unnest(@names::text[]) s(name)
            JOIN pg_catalog.pg_class c ON c.oid=pg_catalog.to_regclass(s.name)
            JOIN pg_catalog.pg_class owner_table ON owner_table.oid=pg_catalog.to_regclass('payout_manager_ownership')
                AND owner_table.relnamespace=c.relnamespace
            WHERE c.relkind IN ('r','p') AND NOT pg_catalog.row_security_active(c.oid)",
            new {names},tx,cancellationToken:ct))).ToDictionary(x=>x.Name,x=>x.Id,StringComparer.Ordinal);
        string Id(string[] required) => required.All(relations.ContainsKey)
            ? string.Join("/",required.Select(name=>relations[name])) : null;
        return new Snapshot(Id(Common),Id(Intake),Id(AccountedIntake),Id(Reward),Id(Pps),Id(Pearl),Id(Retention))
            { JournalOrigin = await ShareRepository.CaptureJournalOriginAsync(con,tx,ct) };
    }

    internal static async Task PinAsync(IDbConnection con,IDbTransaction tx,Snapshot snapshot,Scope scope,CancellationToken ct)
    {
        var names=Names(scope);
        var expected=snapshot?.For(scope);
        var binding=await con.QuerySingleOrDefaultAsync<(string Version,long Xid,string Path)>(new CommandDefinition(
            "SELECT "+LedgerNamespaceGuard.VersionSql+@",pg_catalog.pg_current_xact_id()::text::bigint,
            pg_catalog.set_config('search_path',pg_catalog.format('pg_catalog,%I,pg_temp',n.nspname),true)"+
            Relations+" AND ids.ids=@expected",new {expected,names},tx,cancellationToken:ct));
        if(binding.Version==null) throw new LedgerVerificationException("Wallet accounting tables do not match the payout owner's ledger; verify the schema and restart the payout owner after schema changes");
        LedgerNamespaceGuard.Remember(tx,binding.Version,binding.Xid);
        // All identifiers come exclusively from the closed lists above.
        await con.ExecuteAsync(new CommandDefinition("LOCK TABLE ONLY "+string.Join(", ONLY ",names)+" IN ACCESS SHARE MODE",
            transaction:tx,cancellationToken:ct));
        if(await CaptureAsync(con,tx,names,ct)!=expected)
            throw new LedgerVerificationException("Wallet accounting tables changed while binding the payout ledger");
        var route=expected.Split('/').FirstOrDefault(id=>id.Contains('@'));
        if(route!=null) LedgerNamespaceGuard.RememberShareRoutes(tx,route.Split('@')[1]);
    }
}
