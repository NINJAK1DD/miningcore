using System.Data;
using Dapper;
using Miningcore.Extensions;

namespace Miningcore.Persistence.Postgres.Repositories;

// Bound at ownership acquisition, not inferred from whatever a later wallet
// connection happens to resolve. Accounting tables belong to the ownership
// namespace; the protected Beam control tables are explicitly schema-qualified.
internal static class WalletLedger
{
    internal enum Scope { Wallet, Intake, AccountedIntake, Reward, Pps, Pearl, Retention, BeamWallet, MergedWallet }
    internal sealed record Snapshot(string Wallet, string Intake, string AccountedIntake, string Reward, string Pps, string Pearl, string Retention)
    {
        internal string JournalOrigin { get; init; }
        internal string BeamWalletId { get; init; }
        internal string MergedWalletId { get; init; }
        internal string For(Scope scope) => scope switch
        {
            Scope.Wallet => Wallet, Scope.BeamWallet => BeamWalletId, Scope.MergedWallet => MergedWalletId, Scope.Intake => Intake, Scope.AccountedIntake => AccountedIntake,
            Scope.Reward => Reward, Scope.Pps => Pps, Scope.Pearl => Pearl, Scope.Retention => Retention,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
    }

    private static readonly string[] Common = ["payout_manager_ownership", "balances", "miner_settings", "balance_changes", "payments", "payment_batches"];
    private static readonly string[] MergedWallet = [.. Common, "blocks"];
    private static readonly string[] Reward = [.. Common, "blocks", "shares"];
    private static readonly string[] Intake = ["payout_manager_ownership", "blocks", "shares"];
    private static readonly string[] BeamReservation = [.. Intake, "beam_proof_claims", "beam_journal_receipts", "beam_receipt_gate", "beam_receipt_windows"];
    private static readonly string[] BeamWallet = [.. Common, .. BeamReservation.Skip(1),
        "miningcore_beam_control.ledgers","miningcore_beam_control.decisions","miningcore_beam_control.holds"];
    // A replay of an identified non-PPS envelope checks the receipt and credit evidence.
    private static readonly string[] AccountedIntake = [.. Intake, "share_accounting_groups", "pps_share_credits"];
    private static readonly string[] Pps = [.. Reward, "share_accounting_groups", "pps_credit_remainders", "pps_share_credits", "pps_arithmetic_transitions"];
    private static readonly string[] Pearl = [.. Reward, "pearl_payout_intents", "pearl_payout_holds"];
    private static readonly string[] Retention = ["payout_manager_ownership", "shares", "balance_changes", "pps_share_credits", "share_accounting_groups", "share_accounting_prune_state"];
    private static string[] Names(Scope scope) => scope switch
    {
        Scope.Wallet => Common, Scope.BeamWallet => BeamWallet, Scope.MergedWallet => MergedWallet, Scope.Intake => Intake, Scope.AccountedIntake => AccountedIntake,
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
    // The shares appendix is the only supported partitioned financial layout.
    // A regular inheritance parent can also route reads into unbound children.
    private const string SupportedLayout = @"((c.relkind='p' AND c.oid=pg_catalog.to_regclass('shares')) OR
        (c.relkind='r' AND NOT EXISTS(SELECT FROM pg_catalog.pg_inherits i WHERE i.inhparent=c.oid)))";
    private const string Control = " IN ('miningcore_beam_control.ledgers','miningcore_beam_control.decisions','miningcore_beam_control.holds')";
    private const string Relations = @" FROM pg_catalog.pg_class o
        JOIN pg_catalog.pg_namespace n ON n.oid=o.relnamespace
        CROSS JOIN LATERAL (SELECT string_agg("+RelationId+@", '/' ORDER BY names.pos) AS ids
          FROM pg_catalog.unnest(@names::text[])
            WITH ORDINALITY AS names(name,pos)
          JOIN pg_catalog.pg_class c ON c.oid=pg_catalog.to_regclass(names.name)
          WHERE (names.name"+Control+@" OR (c.relnamespace=n.oid AND NOT pg_catalog.row_security_active(c.oid))) AND "+SupportedLayout+@"
          HAVING count(*)=pg_catalog.cardinality(@names::text[])) ids
        WHERE o.oid=pg_catalog.to_regclass('payout_manager_ownership')";
    private static Task<string> CaptureAsync(IDbConnection con,IDbTransaction tx,string[] names,CancellationToken ct) =>
        con.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT ids.ids"+Relations,new { names },tx,cancellationToken:ct));

    internal static Task<string> JournalRelationsAsync(IDbConnection con,IDbTransaction tx,Scope scope) =>
        JournalRelationsAsync(con,tx,Names(scope),true);

    internal static Task<string> BeamReservationRelationsAsync(IDbConnection con,IDbTransaction tx,bool offline) =>
        JournalRelationsAsync(con,tx,BeamReservation,offline);

    internal static async Task LockRetirementRoutesAsync(IDbConnection con,IDbTransaction tx)
    {
        // Also exclude INHERIT on an initially childless plain table.
        try
        {
            // Queue behind short maintenance (including ordinary autovacuum), but
            // respect a tighter operator timeout. Do not change later lock waits.
            var previous = await con.ExecuteScalarAsync<string>("SHOW lock_timeout",transaction:tx);
            await con.ExecuteAsync(@"SELECT set_config('lock_timeout',
                least(nullif(setting::int,0),5000)::text || 'ms',true)
                FROM pg_catalog.pg_settings WHERE name='lock_timeout';
                LOCK TABLE shares IN SHARE UPDATE EXCLUSIVE MODE",transaction:tx);
            await con.ExecuteAsync("SELECT set_config('lock_timeout',@previous,true)",new {previous},tx);
        }
        catch(Npgsql.PostgresException ex) when(ex.SqlState=="55P03")
        {
            throw new Mining.PoolStartupException("The shares tree is busy (vacuum or maintenance). Keep the journal and marker; retry offline recovery after maintenance.");
        }
    }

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
        var ids=await CaptureAsync(con,tx,names,default);
        if(!offline && tx!=null && ids!=null)
        {
            // The caller has already pinned the recovery namespace. Verify this same
            // table set and share route again before acknowledging the transaction.
            var physical=ids.Split('/');
            LedgerNamespaceGuard.RememberLeafRelations(tx,names,physical);
            if(physical.FirstOrDefault(id=>id.Contains('@')) is {} route)
                LedgerNamespaceGuard.RememberShareRoutes(tx,route.Split('@')[1]);
        }
        return ids;
    }

    internal static async Task<Snapshot> CaptureAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct)
    {
        // All scopes must derive from the same statement snapshot. An optional
        // scheme's missing migration must not stop unrelated coin families.
        var names=Pps.Concat(Pearl).Concat(Retention).Concat(BeamWallet).Distinct().ToArray();
        var rows=await con.QueryAsync<(string Name,string Id,bool Supported)>(new CommandDefinition(@"
            SELECT s.name,"+RelationId+","+SupportedLayout+@" FROM pg_catalog.unnest(@names::text[]) s(name)
            JOIN pg_catalog.pg_class c ON c.oid=CASE WHEN s.name"+Control+@" THEN
                (SELECT t.oid FROM pg_catalog.pg_class t JOIN pg_catalog.pg_namespace ns ON ns.oid=t.relnamespace
                 WHERE ns.nspname='miningcore_beam_control' AND t.relname=split_part(s.name,'.',2))
                ELSE pg_catalog.to_regclass(s.name)::oid END
            JOIN pg_catalog.pg_class owner_table ON owner_table.oid=pg_catalog.to_regclass('payout_manager_ownership')
            WHERE (s.name"+Control+@" OR (owner_table.relnamespace=c.relnamespace AND NOT pg_catalog.row_security_active(c.oid)))
                AND c.relkind IN ('r','p')",
            new {names},tx,cancellationToken:ct));
        if(rows.Any(row=>!row.Supported))
            throw new LedgerVerificationException($"Unsupported financial table layout for {string.Join(", ",rows.Where(row=>!row.Supported).Select(row=>row.Name))}; only shares may have declarative partitions, and inheritance parents are not supported");
        var relations=rows.ToDictionary(x=>x.Name,x=>x.Id,StringComparer.Ordinal);
        string Id(string[] required) => required.All(relations.ContainsKey)
            ? string.Join("/",required.Select(name=>relations[name])) : null;
        return new Snapshot(Id(Common),Id(Intake),Id(AccountedIntake),Id(Reward),Id(Pps),Id(Pearl),Id(Retention))
            { BeamWalletId=Id(BeamWallet), MergedWalletId=Id(MergedWallet), JournalOrigin = await ShareRepository.CaptureJournalOriginAsync(con,tx,ct) };
    }

    internal static string MergedApproval(Snapshot snapshot)
    {
        if(snapshot?.JournalOrigin==null || snapshot.Intake==null)
            throw new LedgerVerificationException("Cannot identify the merged payout ledger and its intake tables");
        // Legacy SOLO-only installations need not have the optional accounting
        // tables. Keep their block-only approval distinct from a pooled approval.
        var evidence=snapshot.AccountedIntake==null || snapshot.Reward==null
            ? string.Join("|","merged-outcome-only-v1",snapshot.JournalOrigin,snapshot.Intake)
            : string.Join("|","merged-ledger-v1",snapshot.JournalOrigin,snapshot.AccountedIntake,snapshot.Reward,snapshot.Pps ?? "-");
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(evidence)));
    }

    internal static Task<string> InspectMergedApprovalAsync(IConnectionFactory cf,CancellationToken ct) =>
        PgConnectionFactory.ForBeamReservation(cf).RunTx((c,t)=>MergedApprovalAsync(c,t,ct),ct:ct);

    internal static async Task<string> MergedApprovalAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct) =>
        MergedApproval(await CaptureAsync(con,tx,ct));

    internal static async Task PinMergedApprovalAsync(IDbConnection con,IDbTransaction tx,string approved,Scope scope,CancellationToken ct)
    {
        if(string.IsNullOrEmpty(approved))
            throw new LedgerVerificationException("No approved merged mining ledger. Pooled intake and legacy recovery (including unstamped single accounting shares and SOLO block-only outcomes) require persistence.postgres.mergedMiningLedger from --inspect-merged-ledger on the verified payout database");
        var snapshot=await CaptureAsync(con,tx,ct);
        if(scope!=Scope.Intake && (snapshot.AccountedIntake==null || snapshot.Reward==null))
            throw new LedgerVerificationException("Block-only ledger approval cannot authorize pooled merged intake");
        if(!string.Equals(approved,MergedApproval(snapshot),StringComparison.Ordinal))
            throw new LedgerVerificationException("Merged mining ledger differs from the approved payout database; reconcile the route before resuming");
        await PinAsync(con,tx,snapshot,scope,ct);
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
        var physical=expected.Split('/');
        LedgerNamespaceGuard.RememberLeafRelations(tx,names,physical);
        var route=physical.FirstOrDefault(id=>id.Contains('@'));
        if(route!=null) LedgerNamespaceGuard.RememberShareRoutes(tx,route.Split('@')[1]);
    }
}
