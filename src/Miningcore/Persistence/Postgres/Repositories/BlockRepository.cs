using System.Data;
using AutoMapper;
using Dapper;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Blockchain.Beam;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;

namespace Miningcore.Persistence.Postgres.Repositories;

public class BlockRepository : IBlockRepository
{
    public BlockRepository(IMapper mapper)
    {
        this.mapper = mapper;
    }

    private readonly IMapper mapper;
    internal const int BeamIntakeGate = 1111834958;

    // Admission writers only serialize with each other and the final commit
    // check, never the expensive payout window scan. Use READ COMMITTED.
    public async Task<long> BeamRevisionAsync(IDbConnection con, IDbTransaction tx, Block block, bool seal, bool solo = false)
    {
        // Never wait behind intake while holding share/block locks: intake
        // may itself be waiting to withdraw a just-disputed statistical share.
        await RequireBeamStorageAsync(con,tx);
        if(seal && !await con.ExecuteScalarAsync<bool>(@"SELECT bool_and(pg_try_advisory_xact_lock(
            hashtextextended(@PoolId || ':' || label,1111834958))) FROM unnest(@keys) k(label)",
            new {block.PoolId, keys=BeamWindowKeys(block,true).ToArray()},tx))
            return -1;
        return await con.ExecuteScalarAsync<long>(BeamWindowRevisionSql,
            new {block.PoolId, height=checked((long)block.BlockHeight),block.Created}, tx);
    }

    internal const string BeamWindowRevisionSql = @"SELECT coalesce((SELECT revision FROM beam_receipt_windows
        WHERE poolid=@PoolId AND (height<=@height OR earliest<=@Created)
        ORDER BY revision DESC LIMIT 1),0)";

    public async Task LockRecoveryIntakeAsync(IDbConnection con, IDbTransaction tx, string[] poolIds, bool requireBeam)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if(requireBeam)
            await RequireBeamStorageAsync(con,tx);
        // Same lock as FenceBeamJournalAsync. Order by actual key (including
        // hash collisions), not by the journal's or a particular client's ID order.
        await con.ExecuteAsync(@"SELECT pg_catalog.pg_advisory_xact_lock(@gate,k)
            FROM (SELECT DISTINCT pg_catalog.hashtext(p) AS k FROM pg_catalog.unnest(@poolIds) p ORDER BY k) keys",
            new {poolIds,gate=BeamIntakeGate},tx);
    }

    public async Task<bool> HasBeamJournalAsync(IDbConnection con, IDbTransaction tx)
    {
        // Ordinary recovery needs no control-schema privileges, but a hidden or
        // shadowed inbox is not evidence that these exact records have no holds.
        const string check=@"SELECT CASE
            WHEN j.oid IS NULL AND to_regclass('beam_journal_receipts') IS NULL THEN 0
            WHEN j.oid=to_regclass('beam_journal_receipts') AND j.relkind='r' AND NOT row_security_active(j.oid) THEN 1
            ELSE -1 END FROM pg_catalog.pg_class s LEFT JOIN pg_catalog.pg_class j
            ON j.relnamespace=s.relnamespace AND j.relname='beam_journal_receipts' WHERE s.oid='shares'::regclass";
        var visible=await con.ExecuteScalarAsync<int>(check,transaction:tx);
        if(tx != null && visible == 1)
        {
            await con.ExecuteAsync("LOCK TABLE ONLY beam_journal_receipts IN ACCESS SHARE MODE",transaction:tx);
            visible=await con.ExecuteScalarAsync<int>(check,transaction:tx);
        }
        return visible switch { 0=>false, 1=>true, _=>throw new InvalidDataException("Cannot verify recovery inbox visibility; preserve the journal") };
    }

    public Task<bool> HasBeamReservationsForPoolsAsync(IDbConnection con, string[] poolIds, IDbTransaction tx = null) =>
        con.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=ANY(@poolIds))", new {poolIds}, tx);

    public async Task<HashSet<string>> FindBeamReservationsAsync(IDbConnection con, IDbTransaction tx, string[] poolIds, string[] digests) =>
        (await con.QueryAsync<string>("SELECT receipt FROM beam_journal_receipts WHERE poolid=ANY(@poolIds) AND receipt=ANY(@digests)",
            new {poolIds,digests},tx)).ToHashSet(StringComparer.Ordinal);

    private const string LegacyWeightOverlap = @"SELECT EXISTS(SELECT FROM blocks b WHERE b.poolid=@poolId
            AND (CAST(@height AS bigint) IS NULL OR b.blockheight=@height)
            AND (((b.transactionconfirmationdata=b.blockheight::text OR b.transactionconfirmationdata ~ '^[0-9a-fA-F]{64}$')
                AND b.status IN ('pending','quarantined')) OR
                 (b.status='confirmed' AND starts_with(b.transactionconfirmationdata,'beam-released-v1:')))
            AND EXISTS(SELECT FROM shares s WHERE s.poolid=b.poolid
                AND s.blockheight=b.blockheight AND s.miner=b.miner AND s.beamproof IS NULL
                AND (b.status<>'confirmed' OR (s.created=b.created AND s.source IS NOT DISTINCT FROM b.source
                    AND s.networkdifficulty=b.networkdifficulty))))";

    public Task<bool> HasAmbiguousLegacyBeamWeightAsync(IDbConnection con, string poolId) =>
        con.ExecuteScalarAsync<bool>(LegacyWeightOverlap,new {poolId,height=(long?)null});

    private static async Task RequireReconciledLegacyWeightAsync(IDbConnection con,IDbTransaction tx,Block claim)
    {
        if(await con.ExecuteScalarAsync<bool>(LegacyWeightOverlap,new {claim.PoolId,height=checked((long)claim.BlockHeight)},tx))
            throw new InvalidDataException("Legacy Beam share weight is not bound to a proof; retain the recovery source and reconcile before admitting new claims");
        // Unlike the startup check, replay must also consider consumed weight.
        // Attribution is not a proof identifier: a competing finder may present
        // the same work. Only a distinct retained physical proof rules it out.
        if(await con.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM blocks WHERE poolid=@PoolId AND blockheight=@height
            AND ((transactionconfirmationdata=blockheight::text AND
                (nullif(hash,'') IS NULL OR length(hash)<>length(@Hash) OR lower(hash)=lower(@Hash)))
              OR (status='confirmed' AND starts_with(transactionconfirmationdata,'beam-released-v1:') AND
                  NOT EXISTS(SELECT FROM beam_proof_claims c WHERE c.poolid=blocks.poolid AND c.blockid=blocks.id))
              OR (transactionconfirmationdata ~ '^[0-9a-fA-F]{64}$' AND lower(transactionconfirmationdata)=
                encode(sha256(decode(left(@Hash,@solutionSize),'hex')),'hex'))))",
            new {claim.PoolId,height=checked((long)claim.BlockHeight),claim.Hash,solutionSize=(int)BeamConstants.SolutionSize},tx))
            throw new InvalidDataException("Legacy Beam candidate overlaps an existing record without a weight receipt; reconcile the journal against the block and share ledger before importing");
    }

    // Both the wallet and the Beam guard narrow search_path. Check the original
    // route before either can conceal a shadowed relation from the other.
    internal static async Task CheckVisibleBeamStorageAsync(IDbConnection con,IDbTransaction tx,bool financial=false)
    {
        if(!await con.ExecuteScalarAsync<bool>("SELECT "+BeamStorageIdentity+
            (financial ? " AND "+BalanceRepository.BeamBalanceLedger+" IS NOT NULL" : ""),transaction:tx))
            throw new LedgerVerificationException("Beam storage is not bound to one registered ledger; check the database search path");
    }

    internal static async Task RequireBeamStorageAsync(IDbConnection con, IDbTransaction tx, bool financial=false, string expectedLedger=null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        // Inspect the caller's actual path BEFORE narrowing it. Subsequent
        // statements must not pick up a newly visible earlier schema.
        var predicate=BeamStorageIdentity+(financial ? " AND "+BalanceRepository.BeamBalanceLedger+" IS NOT NULL" : "");
        var binding=await con.QuerySingleOrDefaultAsync<(long Claims,string Version,long Xid,string Path)>("SELECT c.oid::bigint,"+LedgerNamespaceGuard.VersionSql+@",pg_catalog.pg_current_xact_id()::text::bigint,
            pg_catalog.set_config('search_path',pg_catalog.format('pg_catalog,%I,pg_temp',n.nspname),true)
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n "+
            "ON n.oid=c.relnamespace WHERE c.oid='beam_proof_claims'::regclass AND "+predicate,transaction:tx);
        if(binding.Claims==0)
            throw new LedgerVerificationException("Beam storage is not bound to one registered ledger; check the database search path");
        LedgerNamespaceGuard.Remember(tx,binding.Version,binding.Xid);
        await con.ExecuteAsync("LOCK TABLE ONLY beam_proof_claims, ONLY shares, ONLY blocks, ONLY beam_journal_receipts, ONLY beam_receipt_gate, ONLY beam_receipt_windows"+
            (financial ? ", ONLY balances, ONLY miner_settings, ONLY balance_changes, ONLY payments, ONLY payment_batches" : "")+" IN ACCESS SHARE MODE",transaction:tx);
        if(!await con.ExecuteScalarAsync<bool>("SELECT 'beam_proof_claims'::regclass::oid::bigint=@claims AND "+predicate+
            (expectedLedger==null ? "" : " AND "+BalanceRepository.BeamBalanceLedger+"=@expectedLedger"),
            new {claims=binding.Claims,expectedLedger},tx))
            throw new LedgerVerificationException("Beam ledger identity changed; retain the batch for reconciliation");
    }

    private static async Task LockIntakeAsync(IDbConnection con,IDbTransaction tx,string poolId)
    {
        await RequireBeamStorageAsync(con,tx);
        await con.ExecuteAsync("SELECT pg_advisory_xact_lock(@gate,hashtext(@poolId))",new {poolId,gate=BeamIntakeGate},tx);
    }

    // Cover [0, cutoff] with disjoint power-of-two intervals. A receipt takes shared
    // locks on the ancestors of its timestamp point. The seal intersects it iff the
    // receipt is in the interval, has the winner's height, or lacks trusted bounds.
    // At most 60 time and 64 height locks per point; no blocking settlement seal.
    private static IEnumerable<string> BeamWindowKeys(Block b, bool seal)
    {
        if(seal || b == null) yield return "unscoped";
        if(b == null) yield break;
        yield return FormattableString.Invariant($"height/{b.BlockHeight}");
        foreach(var key in RangeKeys("time", (ulong)b.Created.Ticks/10, seal)) yield return key;
        // A late lower height can affect both SOLO cleanup and shared ordering.
        // Seal the union of both prefixes, exactly as in BeamWindowRevisionSql.
        foreach(var key in RangeKeys("cleanup-height", b.BlockHeight, seal)) yield return key;
    }

    private static IEnumerable<string> RangeKeys(string domain, ulong point, bool seal)
    {
        if(seal)
        {
            for(var end=point+1;end!=0;end &= end-1)
            {
                var shift=System.Numerics.BitOperations.TrailingZeroCount(end);
                yield return FormattableString.Invariant($"{domain}/{shift}/{(end>>shift)-1}");
            }
        }
        else
            for(var shift=0;shift<=(domain == "time" ? 59 : 63);shift++)
                yield return FormattableString.Invariant($"{domain}/{shift}/{point>>shift}");
    }

    private static async Task AdvanceBeamRevisionAsync(IDbConnection con, IDbTransaction tx, string poolId, Block claim)
    {
        await con.ExecuteAsync(@"SELECT pg_advisory_xact_lock_shared(hashtextextended(@poolId || ':' || label,1111834958))
            FROM unnest(@keys) k(label)", new {poolId,keys=BeamWindowKeys(claim,false).ToArray()},tx);
        await con.ExecuteAsync(@"WITH bumped AS (INSERT INTO beam_receipt_gate(poolid,revision) VALUES(@poolId,1)
            ON CONFLICT(poolid) DO UPDATE SET revision=beam_receipt_gate.revision+1 RETURNING revision)
            INSERT INTO beam_receipt_windows(poolid,height,earliest,revision)
            SELECT @poolId,@height,@created,revision FROM bumped ON CONFLICT(poolid,height) DO UPDATE
            SET earliest=least(beam_receipt_windows.earliest,excluded.earliest),revision=excluded.revision",
            new {poolId,height=claim == null ? -1L : checked((long)claim.BlockHeight),created=claim?.Created},tx);
    }

    public async Task FenceBeamShareBatchAsync(IDbConnection con, IDbTransaction tx, Block earliest)
    {
        await RequireBeamStorageAsync(con,tx);
        await AdvanceBeamRevisionAsync(con,tx,earliest.PoolId,earliest);
    }

    private static string ClaimKey(Block b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new object[] {
            b.Miner,b.Source,b.Created.Ticks/10,b.NetworkDifficulty,BeamDeferredCredit.PendingMarker(b.TransactionConfirmationData)
        }))));

    public async Task FenceBeamJournalAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt, string record, Block claim)
    {
        await LockIntakeAsync(con,tx,poolId);
        if(claim != null) await RequireReconciledLegacyWeightAsync(con,tx,claim);
        var contested = claim != null && await HasCompetingBeamRecordAsync(con,tx,claim);
        // A conflict changes the eligibility of existing weight, not just the incoming
        // timestamp. Fence every window until the ledger and reservation agree.
        await AdvanceBeamRevisionAsync(con,tx,poolId,contested ? null : claim);
        var proofkey=claim == null ? null : BeamDeferredCredit.ProofKey(claim.BlockHeight,claim.Hash);
        await con.ExecuteAsync(@"INSERT INTO beam_journal_receipts(poolid,receipt,record,proofkey,claimkey,height,observed)
            VALUES(@poolId,@receipt,@record,@proofkey,@claimkey,@height,@observed)
            ON CONFLICT(poolid,receipt) DO UPDATE SET observed=NULL
                WHERE excluded.observed IS NULL AND beam_journal_receipts.observed IS NOT NULL",
            new { poolId, receipt, record, proofkey, claimkey=claim == null ? null : ClaimKey(claim),
                height=checked((long?)claim?.BlockHeight),observed=contested ? null : claim?.Created }, tx);
        if(contested)
            await WithdrawUnsettledBeamShareAsync(con,tx,claim);
    }

    private static Task<bool> HasCompetingBeamRecordAsync(IDbConnection con, IDbTransaction tx, Block claim) =>
        con.ExecuteScalarAsync<bool>($@"SELECT EXISTS(SELECT FROM blocks
            WHERE poolid=@PoolId AND blockheight=@Height AND lower(hash)=lower(@Hash)
            AND status IN ('pending','quarantined','orphaned') AND NOT (({SameBeamAttribution}) AND
                (transactionconfirmationdata IS NOT DISTINCT FROM @TransactionConfirmationData OR
                  (@ready IS NOT NULL AND transactionconfirmationdata=@ready))))
            OR EXISTS(SELECT FROM beam_proof_claims WHERE poolid=@PoolId AND proofkey=@proof AND claimkey<>@claim)
            OR (EXISTS(SELECT FROM blocks WHERE poolid=@PoolId AND blockheight=@Height AND status='confirmed')
                AND EXISTS(SELECT FROM shares WHERE poolid=@PoolId AND beamproof=@proof)
                AND NOT EXISTS(SELECT FROM blocks WHERE {SameBeamAttribution} AND
                    (transactionconfirmationdata=@released OR transactionconfirmationdata=@TransactionConfirmationData
                        AND (status='confirmed' OR lower(hash)=lower(@Hash)))))",ReceiptParameters(claim),tx);

    public Task ClearBeamJournalAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt) =>
        con.ExecuteAsync("DELETE FROM beam_journal_receipts WHERE poolid=@poolId AND receipt=@receipt AND NOT outcomepending", new { poolId, receipt }, tx);

    public Task SetBeamOutcomePendingAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt, bool pending) =>
        con.ExecuteAsync("UPDATE beam_journal_receipts SET outcomepending=@pending WHERE poolid=@poolId AND receipt=@receipt AND accepted IS NULL",
            new {poolId,receipt,pending},tx);

    public Task<bool?> ReadBeamOutcomeAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt) =>
        con.QuerySingleOrDefaultAsync<bool?>("SELECT accepted FROM beam_journal_receipts WHERE poolid=@poolId AND receipt=@receipt FOR UPDATE",new {poolId,receipt},tx);

    internal static async Task<bool> MatchesRebindReservationAsync(IDbConnection con,IDbTransaction tx,Block block,
        string record,string digest,bool outcome)
    {
        await LockIntakeAsync(con,tx,block.PoolId);
        var args=new DynamicParameters(ReceiptParameters(block));
        args.Add("record",record); args.Add("digest",digest); args.Add("outcome",outcome);
        return await con.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM beam_journal_receipts WHERE
            poolid=@PoolId AND receipt=@digest AND record=@record AND proofkey=@proof AND claimkey=@claim
            AND observed IS NOT NULL AND (accepted IS NULL OR accepted=@outcome))
            AND NOT EXISTS(SELECT FROM beam_proof_claims WHERE poolid=@PoolId AND proofkey=@proof
                AND (claimkey<>@claim OR outcomes NOT IN (0,CASE WHEN @outcome THEN 1 ELSE 2 END)))
            AND NOT EXISTS(SELECT FROM blocks b WHERE b.poolid=@PoolId AND b.blockheight=@Height AND NOT EXISTS(
                SELECT FROM beam_proof_claims c WHERE c.poolid=@PoolId AND c.proofkey=@proof AND c.claimkey=@claim
                AND c.blockid=b.id AND b.hash IS NOT NULL AND lower(b.hash)=lower(@Hash)
                AND b.created=@Created AND b.miner=@Miner AND b.source IS NOT DISTINCT FROM @Source
                AND b.networkdifficulty=@NetworkDifficulty AND b.transactionconfirmationdata=@TransactionConfirmationData))
            AND NOT EXISTS(SELECT FROM shares WHERE poolid=@PoolId AND miner=@Miner AND blockheight=@Height AND created=@Created
                AND (beamproof IS DISTINCT FROM @proof OR NOT @accepted))
            AND (EXISTS(SELECT FROM blocks WHERE poolid=@PoolId AND blockheight=@Height) OR NOT EXISTS(
                SELECT FROM shares WHERE poolid=@PoolId AND beamproof=@proof))",args,tx);
    }

    public Task MarkBeamCreditMaterializedAsync(IDbConnection con, IDbTransaction tx, Block claim,string receipt) =>
        con.ExecuteAsync(@"UPDATE beam_journal_receipts SET materializedminer=@Miner WHERE poolid=@PoolId AND receipt=@receipt
            AND observed IS NOT NULL AND claimkey=@key AND EXISTS(SELECT FROM shares WHERE poolid=@PoolId AND beamproof=@proof)",
            new {claim.PoolId,claim.Miner,receipt,key=ClaimKey(claim),proof=BeamDeferredCredit.ProofKey(claim.BlockHeight,claim.Hash)},tx);

    private const string LedgerNamespace = "(SELECT ledger FROM miningcore_beam_control.ledgers WHERE claims='beam_proof_claims'::regclass)";
    private const string ValidDecision = @"EXISTS(SELECT FROM blocks b WHERE b.id=c.blockid AND b.poolid=c.poolid
        AND miningcore_beam_control.valid_decision(d.resolutionaudit,d.resolution,to_jsonb(b),to_jsonb(c),
            CASE WHEN d.resolution IS NOT NULL THEN ARRAY(SELECT to_jsonb(s) FROM shares s
                WHERE s.poolid=c.poolid AND s.beamproof=c.proofkey LIMIT 2) END))";
    private const string DecisionJoin = @" LEFT JOIN miningcore_beam_control.decisions d
        ON d.ledger=" + LedgerNamespace + @"
        AND (d.poolid,d.proofkey,d.claimkey)=(c.poolid,c.proofkey,c.claimkey) AND " + ValidDecision + " ";
    private const string OpenHolds = @"SELECT h.* FROM miningcore_beam_control.holds h
        LEFT JOIN beam_proof_claims c ON (c.poolid,c.proofkey,c.claimkey)=(h.poolid,h.proofkey,h.claimkey)
        LEFT JOIN miningcore_beam_control.decisions d ON (d.ledger,d.poolid,d.proofkey,d.claimkey)=
          (h.ledger,h.poolid,h.proofkey,h.claimkey)
        WHERE h.poolid=@poolId AND h.ledger=" + LedgerNamespace + " AND NOT " + ValidDecision;
    // Test the policy contract in the same statement as admission: an empty
    // filtered result is not proof that the protected hold table is empty.
    internal const string BeamValidator = "miningcore_beam_control.valid_decision(jsonb,smallint,jsonb,jsonb,jsonb[])";
    private const string BeamStorageIdentity = "(" + LedgerNamespace + @" IS NOT NULL AND (SELECT count(*)=6 FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_class claims ON claims.oid='beam_proof_claims'::regclass AND claims.relnamespace=t.relnamespace
            WHERE t.oid=ANY(ARRAY['beam_proof_claims'::regclass,'shares'::regclass,'blocks'::regclass,
                'beam_journal_receipts'::regclass,'beam_receipt_gate'::regclass,'beam_receipt_windows'::regclass])
              AND t.relkind IN ('r','p') AND NOT row_security_active(t.oid)))";
    internal const string BeamHoldReadVisibility = "(" + BeamStorageIdentity + @" AND EXISTS(SELECT FROM pg_catalog.pg_policy p
        WHERE p.polrelid='miningcore_beam_control.holds'::regclass AND p.polcmd='r' AND p.polpermissive
        AND 0::oid=ANY(p.polroles) AND pg_catalog.pg_get_expr(p.polqual,p.polrelid)='true')
        AND NOT EXISTS(SELECT FROM pg_catalog.pg_policy p WHERE p.polrelid='miningcore_beam_control.holds'::regclass
            AND p.polcmd IN ('r','*') AND NOT p.polpermissive))";
    internal const string BeamConflictSql = "SELECT NOT " + BeamHoldReadVisibility + @" OR EXISTS(SELECT FROM beam_receipt_windows w LEFT JOIN blocks b
            ON b.poolid=w.poolid AND b.blockheight=w.height AND b.status='confirmed'
        WHERE w.poolid=@poolId AND w.allocatedmarker IS NOT NULL GROUP BY w.poolid,w.height,w.allocatedmarker
        HAVING count(b.id)<>1 OR NOT bool_and(w.allocatedmarker=CASE
            WHEN starts_with(b.transactionconfirmationdata,'beam-released-v1:') THEN b.transactionconfirmationdata
            ELSE jsonb_build_array('ordinary-v1',b.id,lower(b.hash),b.transactionconfirmationdata)::text END))
        OR EXISTS(SELECT FROM blocks WHERE poolid=@poolId AND status IN ('pending','quarantined')
            AND type IS DISTINCT FROM 'beam-submission-uncertain' AND
            (starts_with(transactionconfirmationdata,'beam-late-credit-v1:') OR starts_with(transactionconfirmationdata,'beam-ready-v1:')))
        OR EXISTS(" + OpenHolds + ") OR EXISTS(SELECT FROM beam_proof_claims c" +
        DecisionJoin + "WHERE c.poolid=@poolId AND c.outcomes=3 AND d.resolution IS NULL)";
    internal const int BeamWalletFence = 1111834959;
    // Unknown legacy policy is not proof of SOLO. Only an explicit independent
    // allocation can be exempted, never a change to the current payout config.
    private const string IndependentBeamAllocation = @"EXISTS (SELECT FROM beam_receipt_windows allocation
        WHERE allocation.poolid=candidate.poolid AND allocation.height=candidate.blockheight
          AND allocation.allocatedmarker IS NOT NULL AND allocation.soloallocation IS TRUE)";
    // Admission only: don't prevent the classifier from resolving a genuine orphan.
    internal const string BeamRoundWalletHold = @" OR EXISTS (
        SELECT FROM (
            SELECT poolid,blockheight,created FROM blocks
                WHERE poolid=@poolId AND status IN ('pending','quarantined')
            UNION ALL
            SELECT poolid,height,observed FROM beam_journal_receipts WHERE poolid=@poolId
        ) disputed
        WHERE NOT EXISTS (SELECT FROM blocks original WHERE original.poolid=disputed.poolid
              AND original.status='confirmed' AND original.blockheight=disputed.blockheight)
          AND EXISTS (SELECT FROM blocks candidate WHERE candidate.poolid=disputed.poolid
              AND candidate.status='confirmed' AND NOT " + IndependentBeamAllocation + @"
              AND (disputed.blockheight IS NULL OR disputed.created IS NULL OR candidate.blockheight>disputed.blockheight
                  OR (candidate.blockheight<>disputed.blockheight AND candidate.created>=disputed.created))))";
    public Task<bool> HasBeamOutcomeConflictAsync(IDbConnection con, IDbTransaction tx,string poolId) =>
        con.ExecuteScalarAsync<bool>(BeamConflictSql,new {poolId},tx);

    public async Task RecordUnknownBeamOutcomeAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt)
    {
        await LockIntakeAsync(con, tx, claim.PoolId);
        await SetBeamOutcomePendingAsync(con, tx, claim.PoolId, receipt, false);
        await ReleaseMaterializedBeamReservationAsync(con, tx, claim, receipt);
    }

    // If the inbox is still the sole recovery owner, retain it and its node result.
    // A block alone is not proof of ordinary share credit after a partial restore.
    // Never recreate absent weight here: it might already have been consumed.
    public Task<bool> CanClearBeamCreditAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt)
    {
        if(!BeamDeferredCredit.IsAccepted(claim.TransactionConfirmationData)) return Task.FromResult(true);
        var args=new DynamicParameters(ReceiptParameters(claim));
        args.Add("receipt",receipt);
        args.Add("weight",claim.BeamReceiptWeight);
        return con.ExecuteScalarAsync<bool>(@"SELECT NOT EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@PoolId AND receipt=@receipt)
            OR EXISTS(SELECT FROM beam_proof_claims c JOIN blocks b ON b.id=c.blockid " + DecisionJoin + @"
              WHERE c.poolid=@PoolId AND c.proofkey=@proof AND c.claimkey=@claim AND b.poolid=c.poolid AND b.blockheight=@Height
              AND b.miner IS NOT DISTINCT FROM @Miner AND b.source IS NOT DISTINCT FROM @Source
              AND b.created=@Created AND b.networkdifficulty=@NetworkDifficulty
              AND b.transactionconfirmationdata=@TransactionConfirmationData AND (lower(b.hash)=lower(@Hash) OR b.status='confirmed')
              AND (d.resolution IS NOT NULL OR (c.ordinaryposted=false AND c.withheldweight=@weight
                    AND NOT EXISTS(SELECT FROM shares s WHERE s.poolid=c.poolid AND s.beamproof=c.proofkey))
                OR (c.ordinaryposted AND (SELECT count(*)=1 AND bool_and(s.miner=@Miner AND s.created=@Created
                    AND s.source IS NOT DISTINCT FROM @Source AND s.networkdifficulty=@NetworkDifficulty
                    AND s.blockheight=@Height AND s.difficulty=@weight) FROM shares s WHERE s.poolid=c.poolid AND s.beamproof=c.proofkey))))",args,tx);
    }

    public async Task ReleaseMaterializedBeamReservationAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt)
    {
        if(!await CanClearBeamCreditAsync(con,tx,claim,receipt))
        {
            await con.ExecuteAsync("UPDATE beam_journal_receipts SET observed=NULL,materializedminer=NULL WHERE poolid=@PoolId AND receipt=@receipt",
                new {claim.PoolId,receipt},tx);
            return;
        }
        await con.ExecuteAsync($@"DELETE FROM beam_journal_receipts WHERE poolid=@PoolId AND receipt=@receipt
            AND EXISTS(SELECT FROM blocks WHERE {SameBeamAttribution} AND lower(hash)=lower(@Hash)
                AND (transactionconfirmationdata=@TransactionConfirmationData OR transactionconfirmationdata=@ready))",
            new {claim.PoolId,Height=checked((long)claim.BlockHeight),claim.Miner,claim.Source,claim.Created,
                claim.NetworkDifficulty,claim.Hash,claim.TransactionConfirmationData,receipt,
                ready=BeamDeferredCredit.IsPending(claim.TransactionConfirmationData) ? BeamDeferredCredit.Ready(claim.TransactionConfirmationData) : null},tx);
    }

    public async Task<bool> RecordBeamOutcomeAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt, bool accepted)
    {
        await LockIntakeAsync(con,tx,claim.PoolId);
        // The inbox may be the only durable owner while import is pending.
        var saved=await con.ExecuteAsync("UPDATE beam_journal_receipts SET accepted=@accepted,outcomepending=false WHERE poolid=@PoolId AND receipt=@receipt AND accepted IS NULL",
            new {claim.PoolId,receipt,accepted},tx);
        if(saved==0 && !await con.ExecuteScalarAsync<bool>($@"SELECT EXISTS(SELECT FROM blocks WHERE {SameBeamAttribution}
                AND ((lower(hash)=lower(@Hash) AND (transactionconfirmationdata=@TransactionConfirmationData OR transactionconfirmationdata=@ready))
                    OR transactionconfirmationdata=@released))
            OR EXISTS(SELECT FROM beam_proof_claims WHERE poolid=@PoolId AND proofkey=@proof AND claimkey=@key)
            OR EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@PoolId AND receipt=@digest AND claimkey=@key)",
            new {claim.PoolId, Height=checked((long)claim.BlockHeight),claim.Miner,claim.Source,claim.Created,claim.NetworkDifficulty,
                claim.TransactionConfirmationData,ready=BeamDeferredCredit.IsPending(claim.TransactionConfirmationData) ? BeamDeferredCredit.Ready(claim.TransactionConfirmationData) : null,
                released=BeamDeferredCredit.Released(claim.Hash,claim.TransactionConfirmationData),
                digest=receipt,key=ClaimKey(claim),claim.Hash,proof=BeamDeferredCredit.ProofKey(claim.BlockHeight,claim.Hash)},tx))
            throw new InvalidDataException("Beam submission outcome has no matching receipt; retain the recovery record for reconciliation");
        // Take the block before the claim, like settlement's duplicate
        // collapse. READ COMMITTED rechecks the marker if release won the lock.
        var rejectedReleased = !accepted && BeamDeferredCredit.IsPending(claim.TransactionConfirmationData) &&
            (await con.QueryAsync<string>($@"SELECT transactionconfirmationdata FROM blocks
                WHERE {SameBeamAttribution} AND ((lower(hash)=lower(@Hash) AND
                    transactionconfirmationdata IN (@TransactionConfirmationData,@ready)) OR transactionconfirmationdata=@released)
                ORDER BY id FOR UPDATE",ReceiptParameters(claim),tx)).Contains(BeamDeferredCredit.Released(claim.Hash,claim.TransactionConfirmationData));
        // Never resolve contradictory journal notes by their order. The inbox
        // is transient; this monotonic mask survives its removal and restart.
        var mask=await con.ExecuteScalarAsync<int>(@"INSERT INTO beam_proof_claims(poolid,proofkey,claimkey,outcomes)
            VALUES(@PoolId,@proof,@key,(@bit | coalesce((SELECT CASE accepted WHEN true THEN 1 WHEN false THEN 2 ELSE 0 END
                FROM beam_journal_receipts WHERE poolid=@PoolId AND receipt=@receipt),0))::smallint)
            ON CONFLICT(poolid,proofkey,claimkey) DO UPDATE SET outcomes=beam_proof_claims.outcomes | excluded.outcomes
            RETURNING outcomes",new {claim.PoolId,proof=BeamDeferredCredit.ProofKey(claim.BlockHeight,claim.Hash),
                key=ClaimKey(claim),bit=accepted ? 1 : 2,receipt},tx);
        if(mask==3 || (mask==2 && rejectedReleased))
            mask=await con.QuerySingleAsync<int>("SELECT coalesce(d.resolution,3) FROM beam_proof_claims c"+DecisionJoin+
                "WHERE c.poolid=@PoolId AND c.proofkey=@proof AND c.claimkey=@claim",ReceiptParameters(claim),tx);
        if(mask==3)
        {
            await con.ExecuteAsync("SELECT pg_advisory_xact_lock(@ns,hashtext(@PoolId))",new {ns=BeamWalletFence,claim.PoolId},tx);
            await AdvanceBeamRevisionAsync(con,tx,claim.PoolId,null);
            await con.ExecuteAsync(@"INSERT INTO miningcore_beam_control.holds(ledger,poolid,proofkey,claimkey)
                VALUES("+LedgerNamespace+",@PoolId,@proof,@claim) ON CONFLICT DO NOTHING",ReceiptParameters(claim),tx);
            // Older versions did not retain the block id. Bind only one exact
            // receipt match, including its commitment if the public hash changed.
            await con.ExecuteAsync($@"UPDATE beam_proof_claims SET blockid=(SELECT min(id) FROM blocks
                WHERE {SameBeamAttribution} AND ((lower(hash)=lower(@Hash) AND
                    transactionconfirmationdata IN (@TransactionConfirmationData,@ready)) OR
                    transactionconfirmationdata=@released OR (@accepted AND transactionconfirmationdata=@TransactionConfirmationData))
                HAVING count(*)=1)
                WHERE poolid=@PoolId AND proofkey=@proof AND claimkey=@claim
                AND NOT EXISTS(SELECT FROM blocks WHERE id=beam_proof_claims.blockid)", ReceiptParameters(claim),tx);
            await con.ExecuteAsync($@"UPDATE blocks SET status='quarantined',type='beam-submission-uncertain',reward=0
                WHERE {SameBeamAttribution} AND lower(hash)=lower(@Hash)
                AND (transactionconfirmationdata=@TransactionConfirmationData OR transactionconfirmationdata=@ready)
                AND status<>'confirmed' AND NOT (status='orphaned' AND EXISTS(
                  SELECT FROM beam_proof_claims c WHERE c.poolid=@PoolId AND c.proofkey=@proof AND c.claimkey=@claim
                    AND c.legacysupersession->'previous'=to_jsonb(blocks.id)
                    AND c.legacysupersession->'canonical'=to_jsonb(c.blockid)))",ReceiptParameters(claim),tx);
            return false; // Commit the hold. Throwing here would roll it back.
        }
        var disputed = await IsBeamProofDisputedAsync(con,tx,claim);
        await ReleaseMaterializedBeamReservationAsync(con,tx,claim,receipt);
        var effectiveAccepted = mask == 1;
        if(effectiveAccepted && (disputed || BeamDeferredCredit.IsPending(claim.TransactionConfirmationData))) return false;
        var transition = effectiveAccepted ? "type=NULL" : "status='orphaned', reward=0";
        // A ready marker is a prior positive chain observation. Keep it private
        // for the next maturity pass to recheck and report the contradiction.
        var transitionParams=new DynamicParameters(ReceiptParameters(claim));
        transitionParams.Add("effectiveAccepted",effectiveAccepted);
        return await con.ExecuteAsync($@"UPDATE blocks SET {transition} WHERE {SameBeamAttribution} AND
            type='beam-submission-uncertain' AND lower(hash)=lower(@Hash)
            AND (transactionconfirmationdata=@TransactionConfirmationData OR transactionconfirmationdata=@ready)
            AND status='pending' AND (@effectiveAccepted OR NOT starts_with(transactionconfirmationdata,'beam-ready-v1:'))",
            transitionParams,tx) == 1 && accepted == effectiveAccepted;
    }

    public Task<bool> IsBeamProofDisputedAsync(IDbConnection con, IDbTransaction tx, Block candidate) =>
        con.ExecuteScalarAsync<bool>(@"SELECT count(*)>1 OR EXISTS("+OpenHolds+@" AND h.proofkey=@proof)
            OR EXISTS(SELECT FROM beam_proof_claims c"+DecisionJoin+@"WHERE c.poolid=@PoolId AND c.proofkey=@proof
                AND (c.claimkey<>@claim OR (c.outcomes=3 AND d.resolution IS NULL)))
            OR EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@PoolId AND proofkey=@proof AND claimkey<>@claim)
            FROM blocks WHERE poolid=@PoolId AND blockheight=@Height AND lower(hash)=lower(@Hash)",
            new {candidate.PoolId, Height=checked((long)candidate.BlockHeight),candidate.Hash,
                proof=BeamDeferredCredit.ProofKey(candidate.BlockHeight,candidate.Hash),claim=ClaimKey(candidate)},tx);

    private static Task WithdrawUnsettledBeamShareAsync(IDbConnection con, IDbTransaction tx, Block block) =>
        // Only withdraw the tagged row from future reward windows. A confirmed
        // reward (possibly for another proof at this height) is never reversed.
        con.ExecuteAsync("DELETE FROM shares WHERE poolid=@PoolId AND beamproof=@proof",
            new { block.PoolId, proof=BeamDeferredCredit.ProofKey(block.BlockHeight,block.Hash) },tx);

    public async Task LockBeamSettlementAsync(IDbConnection con, IDbTransaction tx, string poolId)
    {
        await RequireBeamStorageAsync(con,tx,true);
        await con.ExecuteAsync("SELECT pg_advisory_xact_lock(1111834957, hashtext(@poolId))", new { poolId }, tx);
    }

    public async Task RecordBeamAllocationAsync(IDbConnection con, IDbTransaction tx, Block block, bool solo = false)
    {
        await con.ExecuteAsync("INSERT INTO beam_receipt_gate(poolid) VALUES(@PoolId) ON CONFLICT DO NOTHING",new {block.PoolId},tx);
        if(await con.ExecuteAsync(@"INSERT INTO beam_receipt_windows(poolid,height,revision,allocatedmarker,soloallocation)
            SELECT @PoolId,@height,0,CASE WHEN starts_with(b.transactionconfirmationdata,'beam-released-v1:') THEN b.transactionconfirmationdata
                ELSE jsonb_build_array('ordinary-v1',b.id,lower(b.hash),b.transactionconfirmationdata)::text END,@solo
            FROM blocks b WHERE b.id=@Id AND b.poolid=@PoolId AND b.blockheight=@height AND b.status='confirmed'
            ON CONFLICT(poolid,height) DO UPDATE
            SET allocatedmarker=excluded.allocatedmarker,soloallocation=excluded.soloallocation
            WHERE beam_receipt_windows.allocatedmarker IS NULL",
            new {block.PoolId,height=checked((long)block.BlockHeight),block.Id,solo},tx)!=1)
            throw new InvalidDataException("Beam reward allocation cannot be proved unique; retain for reconciliation");
    }

    // Classification has replaced Hash with the canonical header. Use the
    // physical winning proof and include the selected row even if it is stale.
    // Acquire the entire duplicate set in the same id order as outcome intake,
    // before locking the survivor. Never wait here behind a multi-height import.
    public Task LockBeamProofRowsAsync(IDbConnection con, IDbTransaction tx, Block block) =>
        con.ExecuteAsync(@"SELECT id FROM blocks WHERE poolid=@PoolId AND blockheight=@height
            AND (id=@Id OR lower(hash)=@proof) ORDER BY id FOR UPDATE NOWAIT",
            new {block.PoolId,block.Id,height=checked((long)block.BlockHeight),proof=block.BeamWinningProof?.ToLowerInvariant()},tx);

    public async Task RecordBeamOrdinaryCreditAsync(IDbConnection con, IDbTransaction tx, Block block, double weight,bool posted)
    {
        if(!BeamUtils.IsInRange(weight) || weight>block.NetworkDifficulty ||
            await con.ExecuteAsync(@"UPDATE beam_proof_claims SET ordinaryposted=@posted,withheldweight=CASE WHEN NOT @posted THEN @weight END
                WHERE poolid=@PoolId AND proofkey=@proof AND claimkey=@claim AND blockid IS NOT NULL AND ordinaryposted IS NULL",
                new {block.PoolId,proof=BeamDeferredCredit.ProofKey(block.BlockHeight,block.Hash),claim=ClaimKey(block),weight,posted},tx)!=1)
            throw new InvalidDataException("Unable to record ordinary Beam share credit");
    }

    // Called under the pool-wide Beam settlement lock. A replayed private evidence row
    // must not release a second share while its already-credited sibling is still pending.
    public Task<bool> HasOtherBeamProofCreditAsync(IDbConnection con, IDbTransaction tx, Block block) =>
        con.ExecuteScalarAsync<bool>(@"SELECT EXISTS (SELECT FROM blocks WHERE poolid=@PoolId
            AND blockheight=@BlockHeight AND id<>@Id AND lower(hash)=lower(@Hash)
            AND transactionconfirmationdata=CAST(blockheight AS text))",
            new { block.PoolId, BlockHeight = checked((long)block.BlockHeight), block.Id, block.Hash }, tx);

    private const string SameBeamAttribution = @"poolid=@PoolId AND blockheight=@Height
        AND miner IS NOT DISTINCT FROM @Miner AND source IS NOT DISTINCT FROM @Source
        AND created=@Created AND networkdifficulty=@NetworkDifficulty";
    private const string SamePendingProof = @"type='beam-submission-uncertain'
        AND lower(hash)=lower(@Hash) AND transactionconfirmationdata=@TransactionConfirmationData";
    private static object ReceiptParameters(Block b) => new { b.Id, b.PoolId, Height = checked((long)b.BlockHeight),
        b.Miner, b.Source, b.Created, b.NetworkDifficulty, b.Hash, proof=BeamDeferredCredit.ProofKey(b.BlockHeight,b.Hash),
        claim=ClaimKey(b),
        accepted = BeamDeferredCredit.IsAccepted(b.TransactionConfirmationData),
        TransactionConfirmationData = BeamDeferredCredit.PendingMarker(b.TransactionConfirmationData),
        ready = BeamDeferredCredit.IsPending(BeamDeferredCredit.PendingMarker(b.TransactionConfirmationData))
            ? BeamDeferredCredit.Ready(BeamDeferredCredit.PendingMarker(b.TransactionConfirmationData)) : null,
        released = BeamDeferredCredit.Released(b.Hash, BeamDeferredCredit.PendingMarker(b.TransactionConfirmationData)) };

    // Older writers could append the very same journal record twice. Only collapse
    // unspent, pending copies, inside the settlement lock, before checking chronology.
    public Task CollapsePendingBeamReplaysAsync(IDbConnection con, IDbTransaction tx, Block block) =>
        con.ExecuteAsync($@"WITH copies AS MATERIALIZED (
            SELECT id FROM blocks WHERE id<>@Id AND status='pending' AND {SameBeamAttribution} AND {SamePendingProof}
            ORDER BY id FOR UPDATE NOWAIT), bound AS MATERIALIZED (
            SELECT poolid,proofkey,claimkey FROM beam_proof_claims
            WHERE poolid=@PoolId AND proofkey=@proof AND claimkey=@claim AND blockid IN (SELECT id FROM copies)
            FOR UPDATE NOWAIT), retired AS (
            DELETE FROM blocks WHERE id IN (SELECT id FROM copies) RETURNING id)
            UPDATE beam_proof_claims SET blockid=@Id
            WHERE (poolid,proofkey,claimkey) IN (SELECT * FROM bound) AND blockid IN (SELECT id FROM retired)",
            ReceiptParameters(block), tx);

    public async Task<BeamSettlementBlocker> GetBeamSettlementBlockerAsync(IDbConnection con, IDbTransaction tx,
        Block block, bool shared, bool solo, bool finderBonus, string winningProof)
    {
        if(await HasBeamOutcomeConflictAsync(con,tx,block.PoolId))
            return new(block.Id, checked((long)block.BlockHeight), "conflicting-node-outcomes");
        if((BeamDeferredCredit.IsPending(block.TransactionConfirmationData) || BeamDeferredCredit.IsReady(block.TransactionConfirmationData)) &&
            Stratum.ProofHex.IsExact(block.Hash,BeamConstants.SolutionSize+BeamConstants.NonceSize) &&
            await con.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM shares WHERE poolid=@PoolId AND beamproof=@proof)",
                ReceiptParameters(block),tx))
            return new(block.Id,checked((long)block.BlockHeight),"premature-deferred-credit");
        if(BeamDeferredCredit.IsReceipt(block.TransactionConfirmationData) &&
            Stratum.ProofHex.IsExact(block.Hash,BeamConstants.SolutionSize+BeamConstants.NonceSize) &&
            await con.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM beam_proof_claims c"+DecisionJoin+@"
                WHERE c.poolid=@PoolId AND c.proofkey=@proof AND c.claimkey=@claim AND coalesce(d.resolution,c.outcomes)=2)",
                ReceiptParameters(block),tx))
            return new(block.Id,checked((long)block.BlockHeight),"node-rejected");
        if(await con.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@PoolId
            AND (height IS NULL OR observed IS NULL OR height=@height OR
                ((NOT @solo OR materializedminer IS NULL OR materializedminer=@Miner)
                 AND (((@solo OR @shared) AND height<=@height) OR observed<=@Created))))",
            new {block.PoolId,height=checked((long)block.BlockHeight),block.Created,block.Miner,solo,shared}, tx))
            return new(block.Id, checked((long)block.BlockHeight), "journal-awaiting-import");
        var blocker = await con.QuerySingleOrDefaultAsync<BeamSettlementBlocker>(@"SELECT id, blockheight AS height, CASE
            WHEN status = 'confirmed' AND blockheight = @height THEN 'height-already-settled'
            WHEN status = 'confirmed' THEN 'later-round-settled'
            WHEN claim.conflict THEN CASE WHEN @solo THEN 'conflicting-solo-recipient' ELSE 'conflicting-beam-claim' END
            WHEN status = 'quarantined' THEN 'earlier-quarantined'
            WHEN (blockheight < @height AND created > @created) OR
                 (blockheight > @height AND created < @created) THEN 'inverted-round-order'
            WHEN created = @created THEN 'equal-round-time' ELSE 'earlier-pending' END AS reason
            FROM blocks candidate CROSS JOIN LATERAL (SELECT
                   starts_with(transactionconfirmationdata, @pendingPrefix) OR
                   starts_with(transactionconfirmationdata, @readyPrefix) OR starts_with(transactionconfirmationdata, @acceptedPrefix) OR
                   starts_with(transactionconfirmationdata, @releasedPrefix) AS receipt) sibling
                CROSS JOIN LATERAL (SELECT blockheight = @height AND
                   ((status='orphaned' AND lower(hash)=@winningProof AND (@deferred OR sibling.receipt OR miner IS DISTINCT FROM @miner))
                    OR (status IN ('pending','quarantined') AND
                        ((miner IS DISTINCT FROM @miner AND (@solo OR @finderBonus OR @deferred OR sibling.receipt))
                          OR (@deferred AND sibling.receipt))))
                   AND CASE WHEN CAST(@winningProof AS text) IS NULL THEN true
                       WHEN nullif(hash,'') IS NULL AND transactionconfirmationdata ~ '^[0-9A-Fa-f]{64}$'
                         THEN lower(transactionconfirmationdata) = encode(sha256(decode(left(@winningProof, @solutionSize), 'hex')), 'hex')
                       ELSE hash IS NULL OR length(hash) <> length(@winningProof)
                         OR hash !~ '^[0-9A-Fa-f]+$' OR lower(hash) = @winningProof END AS conflict) claim
            WHERE poolid = @poolId AND id <> @id AND
              ((status = 'confirmed' AND (blockheight = @height OR ((created >= @created OR blockheight > @height)
                    AND (@shared OR NOT " + IndependentBeamAllocation + @"))))
               OR (@shared AND status IN ('pending','quarantined') AND (created <= @created OR
                   (blockheight < @height AND NOT EXISTS (
                       SELECT FROM blocks original WHERE original.poolid=candidate.poolid
                       AND original.status='confirmed' AND original.blockheight=candidate.blockheight))))
               OR claim.conflict)
            ORDER BY (status = 'confirmed') DESC, (blockheight = @height) DESC, created, id LIMIT 1",
            new { block.PoolId, height = checked((long) block.BlockHeight), block.Created, block.Id, shared, solo,
                finderBonus, block.Miner, winningProof, deferred = BeamDeferredCredit.IsReceipt(block.TransactionConfirmationData),
                pendingPrefix = BeamDeferredCredit.Prefix, releasedPrefix = BeamDeferredCredit.ReleasedPrefix,
                readyPrefix = BeamDeferredCredit.ReadyPrefix, acceptedPrefix = BeamDeferredCredit.AcceptedPrefix,
                solutionSize = (int) Miningcore.Blockchain.Beam.BeamConstants.SolutionSize }, tx);
        if(blocker?.Reason == "later-round-settled")
            await con.ExecuteAsync("SELECT pg_advisory_xact_lock(@ns,hashtext(@PoolId))",
                new { ns = BeamWalletFence, block.PoolId }, tx);
        return blocker;
    }

    public Task<bool> HasLaterConfirmedCustodialBlockAsync(IDbConnection con, IDbTransaction tx,
        string poolId, DateTime created, long id)
    {
        // Ordinary block types exclude direct settlements without requiring
        // optional direct-SOLO schema columns. Equal timestamps are ambiguous
        // allocation order and are conservatively held as well.
        const string query = @"SELECT EXISTS (SELECT 1 FROM blocks
            WHERE poolid = @poolId AND status = 'confirmed'
              AND (type IS NULL OR type = 'block') AND created >= @created AND id <> @id)";
        return con.ExecuteScalarAsync<bool>(query, new { poolId, created, id }, tx);
    }
    // Time bounds every shared cursor. Height-bounded histories must also
    // agree with chain order, even when both observations are ordinary.
    // Classifications may be absent from this cycle. Consult persisted history
    // through the writer, including merged rewards but not direct coinbases.
    internal const string SharedRoundQuery = @"SELECT id, status='confirmed' AS AlreadySettled,
            created=@Created AS EqualTime, status='quarantined' AS Quarantined, coalesce(type IN "+MergedRoundTypes+@",false) AS Merged FROM (
            (SELECT id,status,created,type,0 AS priority FROM blocks WHERE poolid=@PoolId AND id<>@Id AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
                AND status='confirmed' AND created>=@Created ORDER BY created,id LIMIT 1)
            UNION ALL
            (SELECT id,'confirmed' AS status,created,type,0 AS priority FROM blocks WHERE poolid=@PoolId AND id<>@Id AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
                AND status='quarantined' AND created>=@Created AND
                    (starts_with(transactionconfirmationdata,'merged-conflict:allocated:') OR
                     starts_with(transactionconfirmationdata,'merged-conflict:{""previousStatus"":""confirmed"",')) ORDER BY created,id LIMIT 1)
            UNION ALL
            (SELECT id,status,created,type,1 AS priority FROM blocks WHERE poolid=@PoolId AND id<>@Id AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
                AND status IN ('pending','quarantined') AND created=@Created ORDER BY id LIMIT 1)
            UNION ALL
            (SELECT id,status,created,type,2 AS priority FROM blocks WHERE poolid=@PoolId AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
                AND status IN ('pending','quarantined') AND created<@Created ORDER BY created,id LIMIT 1)
            ) candidates ORDER BY priority LIMIT 1";
    private const string MergedRoundTypes = "('auxpow','auxpow-claim','merged-parent','merged-parent-uncertain')";
    private const string MergedOrderProbe=@"SELECT id, (status='confirmed' OR (status='quarantined' AND
        (starts_with(coalesce(transactionconfirmationdata,''),'merged-conflict:allocated:') OR
         starts_with(coalesce(transactionconfirmationdata,''),'merged-conflict:{""previousStatus"":""confirmed"",')))) AS AlreadySettled,
        false AS EqualTime, status='quarantined' AS Quarantined, coalesce(type IN "+MergedRoundTypes+@",false) AS Merged
        FROM blocks WHERE poolid=@PoolId AND type IS DISTINCT FROM 'bitcoin-coinbase-direct' AND status IN ('pending','quarantined','confirmed') AND ";
    // Keep the settled and unresolved time ranges separate so each can use its
    // partial index even when there are years of earlier blocks in this pool.
    private const string TimeInversion="created>@Created AND blockheight<@height ";
    internal const string PaidMerged="(status='confirmed' OR (status='quarantined' AND (starts_with(transactionconfirmationdata,'merged-conflict:allocated:') OR starts_with(transactionconfirmationdata,'merged-conflict:{\"previousStatus\":\"confirmed\",'))))";
    internal static readonly string MergedOrderQuery = OrderQuery(MergedOrderProbe);
    private static string OrderQuery(string probe) => "("+probe+TimeInversion+"AND status='confirmed' ORDER BY created,id LIMIT 1) UNION ALL ("+
        probe+TimeInversion+"AND status IN ('pending','quarantined') ORDER BY AlreadySettled DESC,id LIMIT 1) UNION ALL ("+
        probe+"blockheight>@height AND created<@Created ORDER BY AlreadySettled DESC,id LIMIT 1) UNION ALL ("+
        probe+"blockheight=@height AND id<>@Id AND "+PaidMerged+" ORDER BY id LIMIT 1) ORDER BY AlreadySettled DESC,id LIMIT 1";

    // Compare the exact set of relevant row versions, not a count or max(id):
    // sequence order is not commit order. The winner itself changes in this tx.
    public async Task<string[]> GetSoloProtectionAsync(IDbConnection con,IDbTransaction tx,SoloCleanupWindow window,bool seal)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var args=new {window.PoolId,window.Id,window.Created,window.Height};
        if(seal && !await con.ExecuteScalarAsync<bool>("SELECT pg_catalog.pg_try_advisory_xact_lock("+RoundGate+")",args,tx))
            return null;
        // A separate READ COMMITTED statement sees inserts that finished during pruning.
        return (await con.QueryAsync<string>(@"SELECT id::text || ':' || xmin::text FROM blocks
            WHERE poolid=@PoolId AND id<>@Id AND status IN ('pending','quarantined')
              AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
              AND (blockheight<=@height OR created<=@Created) ORDER BY id",args,tx)).ToArray();
    }

    public async Task<long?> GetCustodialConflictAsync(IDbConnection con,IDbTransaction tx,Block block,bool seal,bool includeHistory)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if(seal && !await con.ExecuteScalarAsync<bool>("SELECT pg_catalog.pg_try_advisory_xact_lock("+RoundGate+")",new {poolid=block.PoolId},tx))
            return block.Id; // Concurrent writer: roll back, then classify again with a fresh snapshot.
        // The financial identity is pool + custodial height, not proof, route or
        // representation (including legacy NULL and ordinary bitcoin-direct).
        var args=new{block.PoolId,block.Id,height=checked((long)block.BlockHeight),block.Created};
        var same=await con.QueryFirstOrDefaultAsync<long?>("SELECT id FROM blocks WHERE poolid=@PoolId AND blockheight=@height AND id<>@Id "+
            "AND type IS DISTINCT FROM 'bitcoin-coinbase-direct' AND "+PaidMerged+" ORDER BY id LIMIT 1",
            args,tx);
        if(same.HasValue || !includeHistory) return same;

        var columns=await PolicyColumnsAsync(con,tx,default);
        var policy=HistoricalBoundary(columns.Merged,columns.Ordinary);
        // Each range can use its own index. Avoid sorting all paid history
        // under the commit gate just to identify one conflicting boundary.
        var probe=@"SELECT id FROM blocks WHERE poolid=@PoolId AND id<>@Id
            AND type IS DISTINCT FROM 'bitcoin-coinbase-direct' AND "+PaidMerged+" AND "+policy+" AND ";
        return await con.QueryFirstOrDefaultAsync<long?>("("+probe+"blockheight>@height LIMIT 1) UNION ALL ("+
            probe+"created>=@Created LIMIT 1) ORDER BY id LIMIT 1",args,tx);
    }

    public async Task<SharedRoundHold> GetSharedRoundHoldAsync(IDbConnection con, IDbTransaction tx, Block block, bool mixedHistory = false)
    {
        // Sender time bounds the share cursor, but cannot reverse chain order.
        // Check both sides, including already-paid history. Reuse this lookup
        // under the commit gate so a conflicting arrival rolls back the allocation.
        var args = new {block.PoolId,height=checked((long)block.BlockHeight),block.Created,block.Id};
        if(block.IsMergedReward || mixedHistory)
        {
            var conflict = await con.QuerySingleOrDefaultAsync<SharedRoundHold>(MergedOrderQuery,
                args, tx);
            if(conflict != null)
            {
                if(!conflict.AlreadySettled && await con.QuerySingleOrDefaultAsync<SharedRoundHold>(SharedRoundQuery,
                    new {block.PoolId,block.Id,block.Created},tx) is { AlreadySettled:true } settled)
                    return await PreferMergedBoundary(settled);
                return conflict with { HeightConflict=true };
            }
        }
        return await PreferMergedBoundary(await con.QuerySingleOrDefaultAsync<SharedRoundHold>(SharedRoundQuery,args,tx));

        // An ordinary paid row can be nearest in time while a later merged row
        // has also consumed this history. Retain the wallet-fencing evidence.
        async Task<SharedRoundHold> PreferMergedBoundary(SharedRoundHold hold)
        {
            if(!mixedHistory || block.IsMergedReward || hold is not { AlreadySettled:true, Merged:false })
                return hold;
            return await con.QuerySingleOrDefaultAsync<SharedRoundHold>(MergedOrderProbe+
                "type IN "+MergedRoundTypes+" AND created>=@Created AND id<>@Id AND "+PaidMerged+" ORDER BY created,id LIMIT 1",args,tx) ?? hold;
        }
    }

    public Task<bool> HasUnboundMergedRoundsAsync(IDbConnection con, string[] poolIds, CancellationToken ct) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition($@"SELECT EXISTS (SELECT FROM blocks WHERE poolid=ANY(@poolIds)
            AND type IN {MergedRoundTypes} AND status IN ('pending','quarantined') AND winningaccountingid IS NULL)",
            new {poolIds},cancellationToken:ct));

    public Task<bool> HasWinningShareColumnAsync(IDbConnection con, CancellationToken ct) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS (SELECT FROM pg_catalog.pg_attribute
            WHERE attrelid=to_regclass('blocks') AND attname='winningaccountingid' AND NOT attisdropped
              AND atttypid='uuid'::regtype AND NOT attnotnull)",cancellationToken:ct));

    public Task<bool> HasMergedSoloEntitlementColumnAsync(IDbConnection con, CancellationToken ct) =>
        HasSoloPolicyAsync(con,null,ct);

    private static Task<bool> HasSoloPolicyAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS (SELECT FROM pg_catalog.pg_attribute
            WHERE attrelid=to_regclass('blocks') AND attname='mergedsoloentitlement' AND NOT attisdropped
              AND atttypid='boolean'::regtype AND NOT attnotnull AND NOT atthasdef)",transaction:tx,cancellationToken:ct));

    public Task<bool> HasUnentitledSoloRoundsAsync(IDbConnection con, string[] poolIds, CancellationToken ct) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition($@"SELECT EXISTS (SELECT FROM blocks WHERE poolid=ANY(@poolIds)
            AND type IN {MergedRoundTypes} AND status IN ('pending','quarantined') AND mergedsoloentitlement IS NOT TRUE)",
            new {poolIds},cancellationToken:ct));

    public Task<bool> LockWinningShareAsync(IDbConnection con, IDbTransaction tx, Block block) =>
        con.ExecuteScalarAsync<bool>(@"SELECT EXISTS (SELECT FROM shares WHERE poolid=@PoolId AND accountingid=@WinningAccountingId
            AND miner=@Miner AND blockheight=@height AND created=@Created AND
            ((@aux AND accountingrole=3) OR (NOT @aux AND accountingrole IN (1,2))) FOR SHARE)",
            new {block.PoolId,block.WinningAccountingId,block.Miner,height=checked((long)block.BlockHeight),block.Created,
                aux=block.Type is "auxpow" or "auxpow-claim"},tx);

    // Independent of the Beam locks. Recorders share the gate, including
    // autocommit inserts; settlement and batch admission seal their own commits.
    internal const string RoundGate = "1111834963,pg_catalog.hashtext(@poolid)";

    // At most one open marker per pool. Identify the first disputed proof,
    // but never put its reward or a payable stamp on the classification queue.
    internal static async Task HoldRelayRewardAsync(IDbConnection con, IDbTransaction tx, Blockchain.Share first, string origin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var args = new { first.PoolId, first.BlockHeight, first.Miner, first.BlockHash, first.NetworkDifficulty,
            revision = "relay-review:" + Guid.NewGuid().ToString("N"),
            marker = "merged-conflict:relay-terms:" + origin };
        await con.ExecuteAsync(new CommandDefinition("SELECT pg_catalog.pg_advisory_xact_lock(" + RoundGate + ")", args, tx,
            cancellationToken:ct));
        // A later batch invalidates any offline review of this pool, even
        // when the first proof did not change. Never overwrite that proof.
        await con.ExecuteAsync(new CommandDefinition(@"WITH refreshed AS (
                UPDATE blocks SET source=@revision WHERE poolid=@poolId AND status='quarantined'
                    AND starts_with(transactionconfirmationdata, 'merged-conflict:relay-terms:')
                RETURNING id)
            INSERT INTO blocks(poolid, blockheight, miner, hash, status, type, networkdifficulty, created, transactionconfirmationdata, source)
            SELECT @poolId, @BlockHeight, @Miner, @BlockHash, 'quarantined', 'relay-reward-hold',
                @NetworkDifficulty, now(), @marker, @revision
            WHERE NOT EXISTS (SELECT FROM refreshed)", args, tx, cancellationToken:ct));
    }
    internal const string MergedWalletGate = "1297567564,pg_catalog.hashtext(@poolid)";
    private static Task<(bool Merged,bool Ordinary)> PolicyColumnsAsync(IDbConnection con,IDbTransaction tx,CancellationToken ct) =>
        con.QuerySingleAsync<(bool,bool)>(new CommandDefinition(@"SELECT
            count(*) FILTER (WHERE attname='mergedsoloentitlement' AND atttypid='boolean'::regtype)=1,
            count(*) FILTER (WHERE attname='ordinaryrewardpolicy' AND atttypid='text'::regtype)=1
            FROM pg_catalog.pg_attribute WHERE attrelid=to_regclass('blocks')
            AND NOT attisdropped AND NOT attnotnull AND NOT atthasdef",transaction:tx,cancellationToken:ct));

    // Only confirmed, independently allocated SOLO can exempt another height.
    // Missing columns, paid quarantines and unknown terms remain boundaries.
    private static string HistoricalBoundary(bool typed,bool ordinary) =>
        (typed ? "(type IN "+MergedRoundTypes+" AND mergedsoloentitlement) IS NOT TRUE" : "true") +
        (ordinary ? " AND (status='confirmed' AND (type IS NULL OR type NOT IN "+MergedRoundTypes+
            ") AND ordinaryrewardpolicy ~ '^ordinary-v[12]:SOLO:[0-9A-F]{64}$') IS NOT TRUE" : "");

    internal static async Task<bool> HasMergedWalletHoldAsync(IDbConnection con,IDbTransaction tx,string poolId,CancellationToken ct)
    {
        var columns=await PolicyColumnsAsync(con,tx,ct);
        return await con.ExecuteScalarAsync<bool>(new CommandDefinition(WalletHoldQuery(columns.Merged,columns.Ordinary),
            new {poolId},tx,cancellationToken:ct));
    }

    // A paid quarantine always has an explicit conflict marker. For confirmed
    // history compare each axis to its earliest unresolved boundary separately,
    // avoiding a history scan per pending row while the intake gate is held.
    // Keep ORDER BY ... LIMIT in scalar subqueries: EXISTS can discard the
    // ordering and plan sequential scans over the paid side under the gate.
    internal static string WalletHoldQuery(bool typed,bool ordinary) => @"WITH unresolved AS MATERIALIZED (
        SELECT blockheight,created,starts_with(transactionconfirmationdata,'merged-conflict:') AS conflict
        FROM blocks WHERE poolid=@poolId AND status IN ('pending','quarantined')
          AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
    ), paid AS NOT MATERIALIZED (
        SELECT * FROM blocks WHERE poolid=@poolId AND status='confirmed'
          AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
    )
    SELECT CASE WHEN NOT EXISTS (SELECT FROM unresolved) THEN false ELSE
        EXISTS (SELECT FROM unresolved WHERE conflict)
        OR EXISTS (SELECT FROM unresolved u CROSS JOIN LATERAL
            (SELECT FROM paid p WHERE p.blockheight=u.blockheight LIMIT 1) matched)
        OR (SELECT true FROM paid WHERE blockheight>(SELECT min(blockheight) FROM unresolved) AND "+HistoricalBoundary(typed,ordinary)+@"
            ORDER BY blockheight DESC LIMIT 1) IS TRUE
        OR (SELECT true FROM paid WHERE created>=(SELECT min(created) FROM unresolved) AND "+HistoricalBoundary(typed,ordinary)+@"
            ORDER BY created DESC LIMIT 1) IS TRUE
        END";
    private static Task FenceMergedConflictAsync(IDbConnection con,IDbTransaction tx,string poolId,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tx);
        return con.ExecuteAsync(new CommandDefinition("SELECT pg_catalog.pg_advisory_xact_lock_shared("+MergedWalletGate+")",
            new {poolid=poolId},tx,cancellationToken:ct));
    }
    public async Task<bool> SharedRoundChangedAtCommitAsync(IDbConnection con, IDbTransaction tx, Block block, bool mixedHistory = false)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if(!await con.ExecuteScalarAsync<bool>("SELECT pg_catalog.pg_try_advisory_xact_lock("+RoundGate+")",new {poolid=block.PoolId},tx))
            return true;
        // Separate READ COMMITTED statement: see candidates that committed before
        // acquisition, not the snapshot taken at the start of the lock statement.
        return block.IsMergedReward && await GetCustodialConflictAsync(con,tx,block,false,false)!=null ||
            await GetSharedRoundHoldAsync(con,tx,block,mixedHistory) != null;
    }

    internal const int MaximumPublicPageSize = 100;
    internal const string PublicBlockTypesFilter =
        "(type IS NULL OR type NOT IN ('auxpow-claim', 'parent-uncertain', 'merged-parent-uncertain', 'beam-submission-uncertain', 'relay-reward-hold'))" +
        // Older preview writers used NULL type. Do not hide real quarantines.
        " AND (type IS NULL AND status='quarantined' AND starts_with(transactionconfirmationdata,'merged-conflict:relay-terms:')) IS NOT TRUE";
    private const string BlockMetadataColumns = @"id, poolid, blockheight,
        networkdifficulty, status, type, confirmationprogress, effort,
        minereffort, transactionconfirmationdata, miner, reward, source,
        hash, created, settlementmode, grossrewardsatoshis,
        directminerrewardsatoshis, directminerscriptpubkey,
        directrecipientoutputs, directsettlementlastchecked,
        directsubmissionstate, directsubmissionattempts,
        directsubmissiondefinitivemisses, directsubmissionlastattempt";
    private const string BlockReplayColumns = BlockMetadataColumns +
        ", directsubmissionblock";

    public async Task BeginBeamRecoveryAsync(IDbConnection con, IDbTransaction tx, string poolId)
    {
        await LockIntakeAsync(con,tx,poolId);
        await AdvanceBeamRevisionAsync(con,tx,poolId,null);
    }

    public Task<bool> InsertAsync(IDbConnection con, IDbTransaction tx, Block block, CancellationToken ct = default) =>
        InsertCoreAsync(con,tx,block,false,ct);

    public Task<bool> InsertFencedRecoveryBlockAsync(IDbConnection con, IDbTransaction tx, Block block, CancellationToken ct) =>
        InsertCoreAsync(con,tx,block,true,ct);

    private async Task<bool> InsertCoreAsync(IDbConnection con, IDbTransaction tx,
        Block block, bool recoveryFenced, CancellationToken ct)
    {
        var mapped = mapper.Map<Entities.Block>(block);
        var rejected = block.IsMergedReward && block.TransactionConfirmationData?.StartsWith(
            AuxPowBlockConfirmation.RejectionPrefix,StringComparison.Ordinal) == true;
        if(rejected && !block.WinningAccountingId.HasValue)
            throw new InvalidDataException("Rejected merged candidate lacks a winning proof reference");
        if(block.IsMergedReward && tx==null)
        {
            using var local=con.BeginTransaction();
            var result=await InsertCoreAsync(con,local,block,recoveryFenced,ct);
            local.Commit();
            return result;
        }

        if(block.IsMergedReward && block.WinningAccountingId.HasValue &&
            !AuxPowBlockConfirmation.IsReservation(block.TransactionConfirmationData))
        {
            // The sender and journal importer complete the same pending row. Once a
            // classifier has advanced it, replay must not recreate or rewind it.
            await con.ExecuteAsync(new CommandDefinition("SELECT pg_catalog.pg_advisory_xact_lock_shared("+RoundGate+")",
                mapped,tx,cancellationToken:ct));
            var previous = await con.QuerySingleOrDefaultAsync<Entities.Block>(new CommandDefinition(
                @"SELECT id,status,type,transactionconfirmationdata,to_jsonb(blocks)->>'ordinaryrewardpolicy' AS ordinaryrewardpolicy FROM blocks
                  WHERE poolid=@PoolId AND blockheight=@BlockHeight AND winningaccountingid=@WinningAccountingId
                    AND hash=@Hash AND miner=@Miner AND created=@Created FOR UPDATE",mapped,tx,cancellationToken:ct));
            if(previous != null)
            {
                if(previous.OrdinaryRewardPolicy!=block.OrdinaryRewardPolicy)
                    throw new InvalidDataException("Merged outcome differs from the original reservation terms; retain and reconcile both records");
                var accepted = block.Type is "auxpow" or "merged-parent";
                // A replay of acceptance after an ordinary pre-maturity reorg is not
                // new evidence. Distinguish it from a new positive outcome for an
                // unsubmitted/rejected reservation that never reached acceptance.
                if((accepted && previous.Status == "orphaned" &&
                    previous.Type is "auxpow-claim" or "merged-parent-uncertain") ||
                    (rejected && previous.Status is "pending" or "confirmed" && previous.Type is "auxpow" or "merged-parent"))
                {
                    // Keep both observations, including whether funds had already been
                    // booked. Never reopen a paid round or consume any further shares.
                    var evidence = AuxPowBlockConfirmation.Conflict(previous.Status,previous.TransactionConfirmationData,block.TransactionConfirmationData);
                    await FenceMergedConflictAsync(con,tx,block.PoolId,ct);
                    await con.ExecuteAsync(new CommandDefinition(@"UPDATE blocks SET status='quarantined',
                        transactionconfirmationdata=@evidence WHERE id=@Id",new{previous.Id,evidence},tx,cancellationToken:ct));
                    block.Status=BlockStatus.Quarantined;
                    block.Id=previous.Id;
                    return true;
                }
                if(previous.Status=="quarantined") return false;
                if(rejected)
                {
                    if(previous.Status == "orphaned") return false;
                    if(previous.Status != "pending" || previous.Type != mapped.Type ||
                        !AuxPowBlockConfirmation.IsReservation(previous.TransactionConfirmationData) ||
                        block.TransactionConfirmationData != AuxPowBlockConfirmation.RejectionPrefix + previous.TransactionConfirmationData)
                        throw new InvalidDataException("Rejected merged candidate does not match pending reservation");
                    await con.ExecuteAsync(new CommandDefinition(@"UPDATE blocks SET status='orphaned',reward=0,
                        transactionconfirmationdata=@TransactionConfirmationData WHERE id=@Id",
                        new {previous.Id,block.TransactionConfirmationData},tx,cancellationToken:ct));
                    return false; // Not a block-found notification.
                }
                if(previous.Status != "pending" || !AuxPowBlockConfirmation.IsReservation(previous.TransactionConfirmationData))
                    return false;
                var auxiliary = previous.Type == "auxpow-claim";
                if(auxiliary != (block.Type is "auxpow" or "auxpow-claim") ||
                    (previous.Type == block.Type && previous.TransactionConfirmationData !=
                        AuxPowBlockConfirmation.ReservationPrefix + block.TransactionConfirmationData))
                    throw new InvalidDataException("Merged candidate outcome conflicts with its reservation");
                await con.ExecuteAsync(new CommandDefinition(@"UPDATE blocks SET type=@Type,
                    transactionconfirmationdata=@TransactionConfirmationData,reward=@Reward WHERE id=@Id",
                    new {previous.Id,mapped.Type,mapped.TransactionConfirmationData,mapped.Reward},tx,cancellationToken:ct));
                return true;
            }
            if(rejected)
                throw new InvalidDataException("Rejected merged candidate reservation is missing");
        }

        if(((block.Type == BeamConstants.UncertainBlockType && BeamDeferredCredit.IsPending(block.TransactionConfirmationData)) ||
            BeamDeferredCredit.IsAccepted(block.TransactionConfirmationData)) &&
            Stratum.ProofHex.IsExact(block.Hash, BeamConstants.SolutionSize + BeamConstants.NonceSize))
        {
            ArgumentNullException.ThrowIfNull(tx);
            await LockIntakeAsync(con,tx,block.PoolId);
            await RequireReconciledLegacyWeightAsync(con,tx,block);
            var receipt = ReceiptParameters(block);
            if(await con.ExecuteScalarAsync<bool>(new CommandDefinition($@"SELECT EXISTS (
                    SELECT FROM blocks WHERE {SameBeamAttribution} AND (({SamePendingProof})
                        OR transactionconfirmationdata=@released OR (lower(hash)=lower(@Hash) AND transactionconfirmationdata=@ready)
                        OR (@accepted AND transactionconfirmationdata=@TransactionConfirmationData)))",
                receipt, tx, cancellationToken: ct)))
                return false;
            if(!recoveryFenced) await AdvanceBeamRevisionAsync(con,tx,block.PoolId,
                await HasCompetingBeamRecordAsync(con,tx,block) ? null : block);
            await con.ExecuteAsync(@"INSERT INTO beam_proof_claims(poolid,proofkey,claimkey)
                VALUES(@PoolId,@proof,@claim) ON CONFLICT DO NOTHING",receipt,tx);
        }

        var winningColumn = block.WinningAccountingId.HasValue ? ",winningaccountingid" : "";
        var winningValue = block.WinningAccountingId.HasValue ? ",@WinningAccountingId" : "";
        if(block.OrdinaryRewardPolicy!=null)
        {
            if(block.SettlementMode!=null || block.OrdinaryRewardPolicy.Length>96 ||
                !block.OrdinaryRewardPolicy.StartsWith(block.Type switch {
                    "auxpow" or "auxpow-claim"=>"merged-v2:A:",
                    "merged-parent" or "merged-parent-uncertain"=>"merged-v2:P:",
                    _=>"ordinary-v2:"
                },StringComparison.Ordinal))
                throw new InvalidDataException("Invalid ordinary block reward policy envelope");
            winningColumn+=",ordinaryrewardpolicy";
            winningValue+=",@OrdinaryRewardPolicy";
        }
        if(block.MergedSoloEntitlement)
        {
            if(!block.IsMergedReward || block.WinningAccountingId.HasValue)
                throw new InvalidDataException("SOLO entitlement requires a standalone merged outcome");
            winningColumn+=",mergedsoloentitlement";
            winningValue+=",true";
        }
        var legacyQuery =
            @"INSERT INTO blocks(poolid, blockheight, networkdifficulty, status, type, transactionconfirmationdata,
                miner, reward, effort, minereffort, confirmationprogress, source, hash, created"+winningColumn+@")
            SELECT @poolid, @blockheight, @networkdifficulty, @status, @type, @transactionconfirmationdata,
                @miner, @reward, @effort, @minereffort, @confirmationprogress, @source, @hash, @created"+winningValue+@"
            FROM pg_catalog.pg_advisory_xact_lock_shared("+RoundGate+") WHERE true";
        const string directQuery =
            @"INSERT INTO blocks(poolid, blockheight, networkdifficulty, status, type, transactionconfirmationdata,
                miner, reward, effort, minereffort, confirmationprogress, source, hash, created,
                settlementmode, grossrewardsatoshis, directminerrewardsatoshis,
                directminerscriptpubkey, directrecipientoutputs,
                directsettlementlastchecked, directsubmissionstate,
                directsubmissionblock, directsubmissionattempts,
                directsubmissiondefinitivemisses, directsubmissionlastattempt)
            VALUES(@poolid, @blockheight, @networkdifficulty, @status, @type, @transactionconfirmationdata,
                @miner, @reward, @effort, @minereffort, @confirmationprogress, @source, @hash, @created,
                @settlementmode, @grossrewardsatoshis, @directminerrewardsatoshis,
                @directminerscriptpubkey, CAST(@directrecipientoutputs AS jsonb),
                @directsettlementlastchecked, @directsubmissionstate,
                @directsubmissionblock, @directsubmissionattempts,
                @directsubmissiondefinitivemisses, @directsubmissionlastattempt)";

        var hasSettlementEvidence = mapped.SettlementMode != null ||
            mapped.GrossRewardSatoshis.HasValue ||
            mapped.DirectMinerRewardSatoshis.HasValue ||
            mapped.DirectMinerScriptPubKey != null ||
            mapped.DirectRecipientOutputs != null;
        var isBitcoinDirect = string.Equals(mapped.SettlementMode,
            BitcoinDirectCoinbaseSettlement.Mode, StringComparison.Ordinal);

        if(hasSettlementEvidence && !isBitcoinDirect)
            throw new InvalidDataException(
                "Block settlement evidence requires the exact " +
                $"'{BitcoinDirectCoinbaseSettlement.Mode}' settlement mode");
        if(isBitcoinDirect && !string.Equals(mapped.Type,
               BitcoinDirectCoinbaseSettlement.BlockType,
               StringComparison.Ordinal))
            throw new InvalidDataException(
                "Direct coinbase settlement evidence requires the exact " +
                $"'{BitcoinDirectCoinbaseSettlement.BlockType}' block type");
        if(string.Equals(mapped.Type,
               BitcoinDirectCoinbaseSettlement.BlockType,
               StringComparison.Ordinal) && !isBitcoinDirect)
            throw new InvalidDataException(
                $"Block type '{BitcoinDirectCoinbaseSettlement.BlockType}' " +
                "requires complete direct coinbase settlement evidence");
        if(isBitcoinDirect)
            BitcoinDirectSubmission.ValidatePersistedBlock(block);

        var query = isBitcoinDirect ? directQuery : legacyQuery;

        var command = BlockOnlyCandidatePersistenceRules.TryGet(mapped.Type,
            out var persistenceRule)
            ? query + persistenceRule.ConflictClause
            : query;

        bool inserted;
        if(BeamDeferredCredit.IsReceipt(block.TransactionConfirmationData) &&
            Stratum.ProofHex.IsExact(block.Hash,BeamConstants.SolutionSize+BeamConstants.NonceSize))
        {
            var id=await con.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(command+" RETURNING id",mapped,tx,cancellationToken:ct));
            inserted=id.HasValue;
            if(inserted)
                await con.ExecuteAsync(@"UPDATE beam_proof_claims SET blockid=@id
                    WHERE poolid=@PoolId AND proofkey=@proof AND claimkey=@claim AND blockid IS NULL",
                    new {id,block.PoolId,proof=BeamDeferredCredit.ProofKey(block.BlockHeight,block.Hash),claim=ClaimKey(block)},tx);
        }
        else if(block.IsMergedReward && await Blockchain.MergedRouteContract.InstalledAsync(con,tx,ct))
        {
            var id=await con.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(command+" RETURNING id",mapped,tx,cancellationToken:ct));
            inserted=id.HasValue;
            if(inserted && !await con.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT miningcore_route_control.captured_v3('shares'::regclass,'blocks'::regclass,@id,@PoolId,@MergedSoloEntitlement)",
                new {id,block.PoolId,block.MergedSoloEntitlement},tx,cancellationToken:ct)))
                throw new LedgerVerificationException("Merged admission held: original round policy was not captured");
        }
        else inserted=await con.ExecuteAsync(new CommandDefinition(command, mapped, tx,cancellationToken:ct))>0;

        if(isBitcoinDirect && !inserted)
        {
            // ON CONFLICT can wait for another writer. Use a fresh statement snapshot
            // and lock its row through import commit. A matching hash alone does not
            // prove that the immutable outbox evidence survived a restore. Do not
            // compare mutable submission counters, status or maturity fields.
            const string match = @"SELECT 1 FROM blocks
                WHERE poolid = @poolid AND hash = @hash AND type = @type
                  AND settlementmode = @settlementmode AND blockheight = @blockheight
                  AND miner IS NOT DISTINCT FROM @miner
                  AND transactionconfirmationdata IS NOT DISTINCT FROM @transactionconfirmationdata
                  AND grossrewardsatoshis = @grossrewardsatoshis
                  AND directminerrewardsatoshis = @directminerrewardsatoshis
                  AND directminerscriptpubkey = @directminerscriptpubkey
                  AND directrecipientoutputs = CAST(@directrecipientoutputs AS jsonb)
                  AND directsubmissionblock IS NOT DISTINCT FROM @directsubmissionblock
                FOR UPDATE";
            if(await con.QuerySingleOrDefaultAsync<int>(new CommandDefinition(match, mapped, tx,
                   cancellationToken: ct)) != 1)
                throw new InvalidDataException("Conflicting direct coinbase evidence; preserve the journal and reconcile the original block");
        }
        if(inserted && BeamDeferredCredit.IsReceipt(block.TransactionConfirmationData) &&
            await IsBeamProofDisputedAsync(con,tx,block))
            await WithdrawUnsettledBeamShareAsync(con,tx,block);
        return inserted;
    }

    public async Task DeleteBlockAsync(IDbConnection con, IDbTransaction tx, Block block)
    {
        const string query = "DELETE FROM blocks WHERE id = @id";
        await con.ExecuteAsync(query, block, tx);
    }

    public async Task<bool> UpdateBlockAsync(IDbConnection con, IDbTransaction tx, Block block)
    {
        var mapped = mapper.Map<Entities.Block>(block);
        var direct = string.Equals(mapped.SettlementMode, BitcoinDirectCoinbaseSettlement.Mode, StringComparison.Ordinal);
        if(direct)
            BitcoinDirectSubmission.ValidatePersistedProjection(block);
        else if(block.Status==BlockStatus.Quarantined)
        {
            // The caller must own the transaction through the guarded update.
            ArgumentNullException.ThrowIfNull(tx);
            await FenceMergedConflictAsync(con,tx,block.PoolId,default);
        }

        const string legacyQuery = @"UPDATE blocks SET blockheight = @blockheight,
            status = @status, type = @type, reward = @reward, effort = @effort,
            minereffort = @minereffort, confirmationprogress = @confirmationprogress,
            transactionconfirmationdata = @transactionconfirmationdata,
            hash = @hash WHERE id = @id";

        const string directQuery = @"WITH direct_update_guard AS MATERIALIZED (
                SELECT set_config('miningcore.direct_settlement_update', 'on', true)
                FROM blocks
                WHERE id = @id
                  AND settlementmode = 'coinbase-direct'
            )
            UPDATE blocks SET blockheight = @blockheight,
            status = @status, type = @type, reward = @reward, effort = @effort,
            minereffort = @minereffort, confirmationprogress = @confirmationprogress,
            transactionconfirmationdata = @transactionconfirmationdata, hash = @hash,
            directsettlementlastchecked = @directsettlementlastchecked,
            directsubmissionstate = @directsubmissionstate,
            directsubmissionattempts = @directsubmissionattempts,
            directsubmissiondefinitivemisses = @directsubmissiondefinitivemisses,
            directsubmissionlastattempt = @directsubmissionlastattempt
            FROM direct_update_guard WHERE id = @id";

        const string auxPowPromotionQuery = @"UPDATE blocks SET blockheight = @blockheight, status = @status, type = @type,
            reward = @reward, effort = @effort, minereffort = @minereffort, confirmationprogress = @confirmationprogress,
            transactionconfirmationdata = @transactionconfirmationdata, hash = @hash
            WHERE id = @id AND NOT EXISTS (
                SELECT 1 FROM blocks
                WHERE poolid = @poolid AND hash = @hash AND type = 'auxpow' AND id <> @id
            )";

        // In-memory state selects the column set so deployments which have not enabled
        // direct SOLO remain compatible with the legacy schema. It does not grant update
        // authority: the direct CTE must match the persisted row, while the row trigger
        // rejects a legacy statement against a persisted direct row. The AFTER STATEMENT
        // trigger then revokes authority before another statement in the transaction.
        var command = direct ? directQuery : mapped.Type == "auxpow" ? auxPowPromotionQuery : legacyQuery;

        return await con.ExecuteAsync(command, mapped, tx) > 0;
    }

    public async Task<Block> GetBlockByIdForUpdateAsync(IDbConnection con, IDbTransaction tx,
        long id)
    {
        const string query = "SELECT * FROM blocks WHERE id = @id FOR UPDATE";

        return (await con.QueryAsync<Entities.Block>(query, new { id }, tx))
            .Select(mapper.Map<Block>)
            .FirstOrDefault();
    }

    public async Task<Block[]> PageBlocksAsync(IDbConnection con, string poolId, BlockStatus[] status,
        int page, int pageSize, CancellationToken ct)
    {
        ValidatePublicPage(page, pageSize);
        var query = $@"SELECT {BlockMetadataColumns} FROM blocks WHERE poolid = @poolid AND status = ANY(@status)
            AND {PublicBlockTypesFilter}
            ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<Entities.Block>(new CommandDefinition(query, new
        {
            poolId,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            offset = (long) page * pageSize,
            pageSize
        }, cancellationToken: ct)))
            .Select(mapper.Map<Block>)
            .ToArray();
    }

    public async Task<(Block[] Rows,uint Total)> PagePublicBlockHistoryAsync(IDbConnection con,IDbTransaction tx,
        string poolId,string miner,BlockStatus[] status,int page,int pageSize,CancellationToken ct)
    {
        ValidatePublicPage(page,pageSize);
        var predicate = " FROM blocks WHERE poolid=@poolId AND status=ANY(@states) AND "+PublicBlockTypesFilter+
            (miner==null ? "" : " AND miner=@miner");
        var query="SELECT count(*)"+predicate+"; SELECT "+BlockMetadataColumns+predicate+
            " ORDER BY created DESC,id DESC OFFSET @offset LIMIT @pageSize";
        using var grid=await con.QueryMultipleAsync(new CommandDefinition(query,new {
            poolId,miner,states=status.Select(s=>s.ToString().ToLowerInvariant()).ToArray(),offset=(long)page*pageSize,pageSize
        },tx,cancellationToken:ct));
        var total=await grid.ReadSingleAsync<uint>();
        return ((await grid.ReadAsync<Entities.Block>()).Select(mapper.Map<Block>).ToArray(),total);
    }

    public async Task<Block[]> PageBlocksAsync(IDbConnection con, BlockStatus[] status, int page, int pageSize, CancellationToken ct)
    {
        ValidatePublicPage(page, pageSize);
        var query = $@"SELECT {BlockMetadataColumns} FROM blocks WHERE status = ANY(@status)
            AND {PublicBlockTypesFilter}
            ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<Entities.Block>(new CommandDefinition(query, new
        {
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            offset = (long) page * pageSize,
            pageSize
        }, cancellationToken: ct)))
            .Select(mapper.Map<Block>)
            .ToArray();
    }

    public async Task<Block[]> PageMinerBlocksAsync(IDbConnection con, string poolId, string address, BlockStatus[] status,
        int page, int pageSize, CancellationToken ct)
    {
        ValidatePublicPage(page, pageSize);
        var query = $@"SELECT {BlockMetadataColumns} FROM blocks WHERE poolid = @poolid AND status = ANY(@status) AND miner = @address
            AND {PublicBlockTypesFilter}
            ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<Entities.Block>(new CommandDefinition(query, new
        {
            poolId,
	    address,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            offset = (long) page * pageSize,
            pageSize
        }, cancellationToken: ct)))
            .Select(mapper.Map<Block>)
            .ToArray();
    }

    public async Task<Block[]> GetPendingBlocksForPoolAsync(IDbConnection con, string poolId)
    {
        var query = $@"SELECT {BlockMetadataColumns},
            CASE WHEN type IS DISTINCT FROM 'bitcoin-coinbase-direct'
                THEN to_jsonb(blocks)->>'ordinaryrewardpolicy' END AS ordinaryrewardpolicy,
            CASE WHEN type IN {MergedRoundTypes}
                THEN (to_jsonb(blocks)->>'mergedsoloentitlement')::boolean END AS mergedsoloentitlement,
            CASE WHEN type IN {MergedRoundTypes}
                THEN (to_jsonb(blocks)->>'winningaccountingid')::uuid END AS winningaccountingid,
            CASE
                WHEN type = 'bitcoin-coinbase-direct'
                  AND settlementmode = 'coinbase-direct'
                  AND directsubmissionstate IN
                      ('prepared', 'submitted-uncertain')
                    THEN directsubmissionblock
                ELSE NULL
            END AS directsubmissionblock
            FROM blocks
            WHERE poolid = @poolid AND status = @status";

        return (await con.QueryAsync<Entities.Block>(query, new { status = BlockStatus.Pending.ToString().ToLower(), poolid = poolId }))
            .Select(mapper.Map<Block>)
            .ToArray();
    }

    public async Task<Block[]> GetBitcoinBlake2bOrphanedBlocksForReconciliationAsync(
        IDbConnection con, string poolId, long minimumBlockHeight,
        long afterId, int pageSize, CancellationToken ct)
    {
        if(minimumBlockHeight < 0 || afterId < 0 || pageSize is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        // Only the typed BLAKE2b manager calls this query. Do not reopen confirmed
        // custodial settlements or include direct/auxiliary candidate records.
        const string query = @"SELECT * FROM blocks
            WHERE poolid = @poolId AND status = 'orphaned'
              AND (type IS NULL OR type = 'block')
              AND blockheight >= @minimumBlockHeight AND id > @afterId
            ORDER BY id ASC LIMIT @pageSize";
        return (await con.QueryAsync<Entities.Block>(new CommandDefinition(query,
                new { poolId, minimumBlockHeight, afterId, pageSize }, cancellationToken: ct)))
            .Select(mapper.Map<Block>).ToArray();
    }

    public async Task<Block[]> GetBitcoinDirectBlocksForReconciliationAsync(
        IDbConnection con, string poolId, long minimumBlockHeight,
        DateTime checkedBefore, int pageSize, CancellationToken ct)
    {
        if(minimumBlockHeight < 0)
            throw new ArgumentOutOfRangeException(nameof(minimumBlockHeight));
        if(pageSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        var query = $@"SELECT {BlockMetadataColumns} FROM blocks
            WHERE poolid = @poolId
              AND status IN ('confirmed', 'orphaned')
              AND type = 'bitcoin-coinbase-direct'
              AND settlementmode = 'coinbase-direct'
              AND blockheight >= @minimumBlockHeight
              AND (directsettlementlastchecked IS NULL OR
                   directsettlementlastchecked < @checkedBefore)
            ORDER BY directsettlementlastchecked ASC NULLS FIRST,
                created ASC, id ASC
            FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<Entities.Block>(new CommandDefinition(query,
            new { poolId, minimumBlockHeight, checkedBefore, pageSize },
            cancellationToken: ct)))
            .Select(mapper.Map<Block>)
            .ToArray();
    }

    public async Task<Block[]> GetBitcoinDirectSubmissionsForReplayAsync(
        IDbConnection con, string poolId, long afterId, int pageSize,
        CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(poolId))
            throw new ArgumentException("Pool id is required", nameof(poolId));
        if(pageSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        if(afterId < 0)
            throw new ArgumentOutOfRangeException(nameof(afterId));

        var query = $@"SELECT {BlockReplayColumns} FROM blocks
            WHERE poolid = @poolId
              AND status = 'pending'
              AND type = 'bitcoin-coinbase-direct'
              AND settlementmode = 'coinbase-direct'
              AND directsubmissionstate IN
                  ('prepared', 'submitted-uncertain')
              AND id > @afterId
            ORDER BY id ASC
            FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<Entities.Block>(new CommandDefinition(
            query, new { poolId, afterId, pageSize }, cancellationToken: ct)))
            .Select(mapper.Map<Block>)
            .ToArray();
    }

    public async Task<bool> TouchBitcoinDirectReconciliationAsync(
        IDbConnection con, IDbTransaction tx, long id, DateTime checkedAt,
        CancellationToken ct = default)
    {
        const string query = @"WITH direct_update_guard AS MATERIALIZED (
                SELECT set_config('miningcore.direct_settlement_update', 'on', true)
                FROM blocks
                WHERE id = @id
                  AND type = 'bitcoin-coinbase-direct'
                  AND settlementmode = 'coinbase-direct'
            )
            UPDATE blocks SET directsettlementlastchecked = @checkedAt
            FROM direct_update_guard
            WHERE id = @id
              AND status IN ('confirmed', 'orphaned')
              AND type = 'bitcoin-coinbase-direct'
              AND settlementmode = 'coinbase-direct'";

        return await con.ExecuteAsync(new CommandDefinition(query,
            new { id, checkedAt }, tx, cancellationToken: ct)) > 0;
    }

    public async Task<Block>
        RecordBitcoinDirectSubmissionAttemptAsync(IDbConnection con,
            IDbTransaction tx, string poolId, string blockHash,
            BitcoinDirectSubmissionOutcome outcome, DateTime attemptedAt,
            int minimumDefinitiveMisses, DateTime rejectBefore,
            CancellationToken ct = default)
    {
        if(string.IsNullOrWhiteSpace(poolId))
            throw new ArgumentException("Pool id is required", nameof(poolId));
        if(string.IsNullOrWhiteSpace(blockHash))
            throw new ArgumentException("Block hash is required", nameof(blockHash));
        if(minimumDefinitiveMisses <= 0)
            throw new ArgumentOutOfRangeException(nameof(minimumDefinitiveMisses));

        var nextState = outcome == BitcoinDirectSubmissionOutcome.ObservedActive
            ? BitcoinDirectSubmission.ObservedActive
            : BitcoinDirectSubmission.SubmittedUncertain;
        var definitiveMiss = outcome ==
            BitcoinDirectSubmissionOutcome.DefinitiveMiss;

        const string query = @"WITH candidate AS MATERIALIZED (
                SELECT id, directsubmissionstate,
                    directsubmissiondefinitivemisses,
                    directsubmissionattempts, created
                FROM blocks
                WHERE poolid = @poolId AND hash = @blockHash
                  AND type = 'bitcoin-coinbase-direct'
                  AND settlementmode = 'coinbase-direct'
                  AND status = 'pending'
                  AND directsubmissionstate IN
                      ('prepared', 'submitted-uncertain')
                FOR UPDATE
            ), direct_update_guard AS MATERIALIZED (
                SELECT set_config(
                    'miningcore.direct_settlement_update', 'on', true)
                FROM candidate
            ), next_values AS MATERIALIZED (
                SELECT candidate.id,
                    candidate.directsubmissionattempts + 1 AS attempts,
                    candidate.directsubmissiondefinitivemisses +
                        CASE WHEN @definitiveMiss THEN 1 ELSE 0 END AS misses,
                    CASE
                        WHEN @definitiveMiss
                          AND candidate.directsubmissiondefinitivemisses + 1 >=
                              @minimumDefinitiveMisses
                          AND candidate.created <= @rejectBefore
                            THEN 'rejected'
                        ELSE @nextState
                    END AS state
                FROM candidate, direct_update_guard
            )
            UPDATE blocks SET
                directsubmissionstate = next_values.state,
                directsubmissionattempts = next_values.attempts,
                directsubmissiondefinitivemisses = next_values.misses,
                directsubmissionlastattempt = @attemptedAt,
                status = CASE WHEN next_values.state = 'rejected'
                    THEN 'orphaned' ELSE blocks.status END,
                confirmationprogress = CASE
                    WHEN next_values.state = 'rejected' THEN 0
                    ELSE blocks.confirmationprogress END,
                reward = CASE WHEN next_values.state = 'rejected' THEN 0
                    ELSE blocks.reward END
            FROM next_values
            WHERE blocks.id = next_values.id
            RETURNING blocks.*";

        var entity = await con.QuerySingleOrDefaultAsync<Entities.Block>(
            new CommandDefinition(query, new
            {
                poolId,
                blockHash,
                nextState,
                definitiveMiss,
                attemptedAt,
                minimumDefinitiveMisses,
                rejectBefore,
            }, tx, cancellationToken: ct));
        return entity == null ? null : mapper.Map<Block>(entity);
    }

    public async Task<Block> GetBlockBeforeAsync(IDbConnection con, string poolId, BlockStatus[] status, DateTime before,
        IDbTransaction tx = null, CancellationToken ct = default, long? maxHeight = null)
    {
        var query = $@"SELECT created,blockheight,type FROM blocks WHERE poolid = @poolid AND status = ANY(@status) AND created < @before
            AND {PublicBlockTypesFilter} {(maxHeight.HasValue ? "AND blockheight<=@maxHeight" : "")}
            ORDER BY created DESC,blockheight DESC FETCH NEXT 1 ROWS ONLY";

        return (await con.QueryAsync<Entities.Block>(new CommandDefinition(query, new
        {
            poolId,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            before, maxHeight
        }, tx, cancellationToken: ct)))
            .Select(mapper.Map<Block>)
            .FirstOrDefault();
    }
    
    public async Task<uint> GetBlockBeforeCountAsync(IDbConnection con, string poolId, BlockStatus[] status, DateTime before)
    {
        var query = $@"SELECT COUNT(*) FROM blocks WHERE poolid = @poolid AND status = ANY(@status) AND created < @before
            AND {PublicBlockTypesFilter}";
        
        return await con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new
        {
            poolId,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            before
        }));
    }

    public Task<uint> GetPoolBlockCountAsync(IDbConnection con, string poolId, CancellationToken ct)
    {
        var query = $@"SELECT COUNT(*) FROM blocks WHERE poolid = @poolId
            AND {PublicBlockTypesFilter}";

        return con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new { poolId }, cancellationToken: ct));
    }

    public Task<uint> GetTotalConfirmedBlocksAsync(IDbConnection con, string poolId, CancellationToken ct)
    {
        var query = $@"SELECT COUNT(*) FROM blocks WHERE poolid = @poolId AND status = 'confirmed'
            AND {PublicBlockTypesFilter}";

        return con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new { poolId }, cancellationToken: ct));
    }

    public Task<uint> GetTotalPendingBlocksAsync(IDbConnection con, string poolId, CancellationToken ct)
    {
        var query = $@"SELECT COUNT(*) FROM blocks WHERE poolid = @poolId AND status = 'pending'
            AND {PublicBlockTypesFilter}";

        return con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new { poolId }, cancellationToken: ct));
    }

    public Task<decimal> GetLastConfirmedBlockRewardAsync(IDbConnection con, string poolId, CancellationToken ct)
    {
        var query = $@"SELECT reward FROM blocks WHERE poolid = @poolId AND status = 'confirmed'
            AND {PublicBlockTypesFilter}
            ORDER BY created DESC LIMIT 1";

        return con.ExecuteScalarAsync<decimal>(new CommandDefinition(query, new { poolId }, cancellationToken: ct));
    }

    public Task<uint> GetMinerBlockCountAsync(IDbConnection con, string poolId, string address, CancellationToken ct)
    {
        var query = $@"SELECT COUNT(*) FROM blocks WHERE poolid = @poolId AND miner = @address
            AND {PublicBlockTypesFilter}";

        return con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new { poolId, address }, cancellationToken: ct));
    }

    public Task<DateTime?> GetLastPoolBlockTimeAsync(IDbConnection con, string poolId, CancellationToken ct)
    {
        var query = $@"SELECT created FROM blocks WHERE poolid = @poolId
            AND {PublicBlockTypesFilter}
            ORDER BY created DESC LIMIT 1";

        return con.ExecuteScalarAsync<DateTime?>(new CommandDefinition(query, new { poolId }, cancellationToken: ct));
    }

    public Task<DateTime?> GetLastMinerBlockTimeAsync(IDbConnection con, string poolId, string address, CancellationToken ct)
    {
        var query = $@"SELECT created FROM blocks WHERE poolid = @poolId AND miner = @address
            AND {PublicBlockTypesFilter}
            ORDER BY created DESC LIMIT 1";
        return con.ExecuteScalarAsync<DateTime?>(new CommandDefinition(query, new { poolId, address }, cancellationToken: ct));
    }

    public async Task<Block> GetBlockByPoolHeightAndTypeAsync(IDbConnection con, string poolId, long height, string type)
    {
        const string query = @"SELECT * FROM blocks WHERE poolid = @poolId AND blockheight = @height AND type = @type";

        return (await con.QueryAsync<Entities.Block>(query, new
        { 
            poolId,
            height,
            type
        }))
            .Select(mapper.Map<Block>)
            .FirstOrDefault();
    }

    public async Task<Block> GetBlockByPoolHashAndTypeAsync(IDbConnection con, string poolId,
        string hash, string type)
    {
        const string query = @"SELECT * FROM blocks WHERE poolid = @poolId AND hash = @hash AND type = @type
            ORDER BY created ASC FETCH NEXT 1 ROWS ONLY";

        return (await con.QueryAsync<Entities.Block>(query, new
        {
            poolId,
            hash,
            type,
        }))
            .Select(mapper.Map<Block>)
            .FirstOrDefault();
    }

    public Task<bool> HasMergedMiningBlockIndexesAsync(IDbConnection con, CancellationToken ct)
    {
        const string query = @"WITH expected(name, key_expressions, predicate) AS (
                VALUES
                    ('idx_blocks_auxpow_pool_hash', ARRAY[
                        'poolid',
                        'hash'
                    ], 'type = ''auxpow''::text'),
                    ('idx_blocks_auxpow_claim', ARRAY[
                        'poolid',
                        'hash',
                        'regexp_replace(transactionconfirmationdata, '':[0-9]+$''::text, ''''::text)'
                    ], 'type = ''auxpow-claim''::text'),
                    ('idx_blocks_merged_parent_pool_hash', ARRAY[
                        'poolid',
                        'hash'
                    ], 'type = any (array[''merged-parent''::text, ''merged-parent-uncertain''::text])'),
                    ('idx_blocks_bitcoin_direct_pool_hash', ARRAY[
                        'poolid',
                        'hash'
                    ], 'type = ''bitcoin-direct''::text')
            ),
            actual AS (
                SELECT lower(index_class.relname) AS name,
                    i.indisunique,
                    i.indisvalid,
                    i.indisready,
                    ARRAY(
                        SELECT lower(regexp_replace(
                            pg_get_indexdef(index_class.oid, key_position, true),
                            '\s+', ' ', 'g'))
                        FROM generate_series(1, i.indnkeyatts) key_position
                        ORDER BY key_position
                    ) AS key_expressions,
                    lower(regexp_replace(
                        pg_get_expr(i.indpred, i.indrelid, true),
                        '\s+', ' ', 'g')) AS predicate
                FROM pg_index i
                JOIN pg_class index_class ON index_class.oid = i.indexrelid
                JOIN pg_class table_class ON table_class.oid = i.indrelid
                JOIN pg_namespace table_namespace ON table_namespace.oid = table_class.relnamespace
                WHERE index_class.relkind = 'i'
                  AND table_class.relkind IN ('r', 'p')
                  -- Resolve the same unqualified relation used by runtime repository SQL.
                  -- This excludes stale same-named indexes in every other schema.
                  AND i.indrelid = to_regclass('blocks')
            )
            SELECT COUNT(*) = 4
            FROM expected e
            JOIN actual a ON a.name = e.name
            WHERE a.indisunique
              AND a.indisvalid
              AND a.indisready
              AND a.key_expressions = e.key_expressions
              AND a.predicate = e.predicate";

        return con.ExecuteScalarAsync<bool>(new CommandDefinition(query,
            cancellationToken: ct));
    }

    private static void ValidatePublicPage(int page, int pageSize)
    {
        if(page < 0)
            throw new ArgumentOutOfRangeException(nameof(page));
        if(pageSize is <= 0 or > MaximumPublicPageSize)
            throw new ArgumentOutOfRangeException(nameof(pageSize),
                $"Public block page size must be between 1 and {MaximumPublicPageSize}");
    }

    public Task<bool> HasBitcoinDirectSoloSchemaAsync(IDbConnection con,
        CancellationToken ct)
    {
        // Trigger metadata alone cannot distinguish the reviewed guards from a
        // same-named no-op function. Compare the normalized bodies as part of
        // this fail-closed financial schema contract; the PostgreSQL integration
        // suite proves that weakened bodies fail preflight and that reapplying
        // the migration restores the contract.
        const string query = @"WITH required_columns(name, data_type) AS (
                VALUES
                    ('settlementmode', 'text'),
                    ('grossrewardsatoshis', 'bigint'),
                    ('directminerrewardsatoshis', 'bigint'),
                    ('directminerscriptpubkey', 'text'),
                    ('directrecipientoutputs', 'jsonb'),
                    ('directsettlementlastchecked', 'timestamp with time zone'),
                    ('directsubmissionstate', 'text'),
                    ('directsubmissionblock', 'text'),
                    ('directsubmissionattempts', 'integer'),
                    ('directsubmissiondefinitivemisses', 'integer'),
                    ('directsubmissionlastattempt', 'timestamp with time zone')
            ), actual_columns AS (
                SELECT lower(a.attname) AS name,
                    format_type(a.atttypid, a.atttypmod) AS data_type
                FROM pg_attribute a
                WHERE a.attrelid = to_regclass('blocks')
                  AND a.attnum > 0 AND NOT a.attisdropped
            ), required_constraint AS (
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_constraint c
                    WHERE c.conrelid = to_regclass('blocks')
                      AND lower(c.conname) =
                          'chk_blocks_bitcoin_direct_settlement'
                      AND c.contype = 'c'
                      AND c.convalidated
                      AND regexp_replace(
                          replace(lower(pg_get_constraintdef(c.oid)),
                              '::text', ''),
                          '[[:space:]()]', '', 'g') =
                          'checknum_nonnullssettlementmode,grossrewardsatoshis,directminerrewardsatoshis,directminerscriptpubkey,directrecipientoutputs,directsubmissionstate,directsubmissionblock,directsubmissionattempts,directsubmissiondefinitivemisses,directsubmissionlastattempt=0anddirectsettlementlastcheckedisnullandtypeisdistinctfrom''bitcoin-coinbase-direct''ornum_nonnullssettlementmode,grossrewardsatoshis,directminerrewardsatoshis,directminerscriptpubkey,directrecipientoutputs=5andsettlementmode=''coinbase-direct''andtype=''bitcoin-coinbase-direct''andgrossrewardsatoshis>0anddirectminerrewardsatoshis>0anddirectminerrewardsatoshis<=grossrewardsatoshisanddirectminerscriptpubkey~''^[0-9a-f]+$''andlengthdirectminerscriptpubkey%2=0andjsonb_typeofdirectrecipientoutputs=''array''anddirectsubmissionstate=''legacy-observed''anddirectsubmissionblockisnullanddirectsubmissionattempts=0anddirectsubmissiondefinitivemisses=0anddirectsubmissionlastattemptisnullordirectsubmissionstate=anyarray[''prepared'',''submitted-uncertain'',''observed-active'',''rejected'',''quarantined'']anddirectsubmissionblock~''^[0-9a-f]+$''andlengthdirectsubmissionblock>=162andlengthdirectsubmissionblock<=8000000andlengthdirectsubmissionblock%2=0anddirectsubmissionattempts>=0anddirectsubmissiondefinitivemisses>=0anddirectsubmissiondefinitivemisses<=directsubmissionattemptsanddirectsubmissionstate=''prepared''anddirectsubmissionattempts=0anddirectsubmissiondefinitivemisses=0anddirectsubmissionlastattemptisnullandstatus=''pending''ordirectsubmissionstate=''quarantined''andstatus=''quarantined''anddirectsubmissionattempts=0anddirectsubmissionlastattemptisnullordirectsubmissionattempts>0anddirectsubmissionlastattemptisnotnullordirectsubmissionstate<>''prepared''anddirectsubmissionstate<>''quarantined''anddirectsubmissionattempts>0anddirectsubmissionlastattemptisnotnullanddirectsubmissionstate<>''submitted-uncertain''orstatus=''pending''anddirectsubmissionstate<>''rejected''orstatus=''orphaned''anddirectsubmissiondefinitivemisses>=3'
                ) AS ready
            ), required_candidate_index AS (
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_index i
                    JOIN pg_class index_class ON index_class.oid = i.indexrelid
                    JOIN pg_am am ON am.oid = index_class.relam
                    WHERE i.indrelid = to_regclass('blocks')
                      AND lower(index_class.relname) =
                          'idx_blocks_bitcoin_coinbase_direct_pool_hash'
                      AND am.amname = 'btree'
                      AND i.indisunique
                      AND i.indisvalid AND i.indisready
                      AND i.indnkeyatts = 2 AND i.indnatts = 2
                      AND ARRAY(
                          SELECT lower(pg_get_indexdef(
                              index_class.oid, position, true))
                          FROM generate_series(1, i.indnkeyatts) position
                          ORDER BY position
                      ) = ARRAY['poolid', 'hash']
                      AND i.indoption = '0 0'::int2vector
                      AND regexp_replace(
                          replace(lower(pg_get_expr(i.indpred, i.indrelid,
                              true)), '::text', ''),
                          '[[:space:]()]', '', 'g') =
                          'type=''bitcoin-coinbase-direct'''
                ) AS ready
            ), required_reconciliation_index AS (
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_index i
                    JOIN pg_class index_class ON index_class.oid = i.indexrelid
                    JOIN pg_am am ON am.oid = index_class.relam
                    WHERE i.indrelid = to_regclass('blocks')
                      AND lower(index_class.relname) =
                          'idx_blocks_bitcoin_direct_reconcile'
                      AND am.amname = 'btree'
                      AND NOT i.indisunique
                      AND i.indisvalid AND i.indisready
                      AND i.indnkeyatts = 5 AND i.indnatts = 5
                      AND ARRAY(
                          SELECT lower(pg_get_indexdef(
                              index_class.oid, position, true))
                          FROM generate_series(1, i.indnkeyatts) position
                          ORDER BY position
                      ) = ARRAY['poolid', 'directsettlementlastchecked',
                          'created', 'id', 'blockheight']
                      AND i.indoption = '0 2 0 0 0'::int2vector
                      AND regexp_replace(
                          replace(lower(pg_get_expr(i.indpred, i.indrelid,
                              true)), '::text', ''),
                          '[[:space:]()]', '', 'g') =
                          'status=anyarray[''confirmed'',''orphaned'']andtype=''bitcoin-coinbase-direct''andsettlementmode=''coinbase-direct'''
                ) AS ready
            ), required_submission_index AS (
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_index i
                    JOIN pg_class index_class ON index_class.oid = i.indexrelid
                    JOIN pg_am am ON am.oid = index_class.relam
                    WHERE i.indrelid = to_regclass('blocks')
                      AND lower(index_class.relname) =
                          'idx_blocks_bitcoin_direct_submission'
                      AND am.amname = 'btree'
                      AND NOT i.indisunique
                      AND i.indisvalid AND i.indisready
                      AND i.indnkeyatts = 2 AND i.indnatts = 2
                      AND ARRAY(
                          SELECT lower(pg_get_indexdef(
                              index_class.oid, position, true))
                          FROM generate_series(1, i.indnkeyatts) position
                          ORDER BY position
                      ) = ARRAY['poolid', 'id']
                      AND i.indoption = '0 0'::int2vector
                      AND regexp_replace(
                          replace(lower(pg_get_expr(i.indpred, i.indrelid,
                              true)), '::text', ''),
                          '[[:space:]()]', '', 'g') =
                          'status=''pending''andtype=''bitcoin-coinbase-direct''andsettlementmode=''coinbase-direct''anddirectsubmissionstate=anyarray[''prepared'',''submitted-uncertain'']'
                ) AS ready
            ), required_update_guard AS (
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_trigger t
                    JOIN pg_proc p ON p.oid = t.tgfoid
                    JOIN pg_language l ON l.oid = p.prolang
                    WHERE t.tgrelid = to_regclass('blocks')
                      AND lower(t.tgname) =
                          'trg_guard_bitcoin_direct_block_update'
                      AND NOT t.tgisinternal
                      AND t.tgenabled = 'O'
                      AND t.tgtype = 19
                      AND lower(p.proname) =
                          'guard_bitcoin_direct_block_update'
                      AND p.pronargs = 0
                      AND p.prorettype = 'trigger'::regtype
                      AND NOT p.prosecdef
                      AND l.lanname = 'plpgsql'
                      AND p.proconfig @> ARRAY['search_path=pg_catalog']
                      AND regexp_replace(lower(p.prosrc),
                          '[[:space:]]', '', 'g') =
                          'beginifold.settlementmode=''coinbase-direct''andcurrent_setting(''miningcore.direct_settlement_update'',true)isdistinctfrom''on''thenraiseexceptionusingerrcode=''55000'',message=''direct-settlementblockupdatesrequireacompatibleminingcorebinary'';endif;returnnew;end;'
                ) AS ready
            ), required_clear_update_guard AS (
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_trigger t
                    JOIN pg_proc p ON p.oid = t.tgfoid
                    JOIN pg_language l ON l.oid = p.prolang
                    WHERE t.tgrelid = to_regclass('blocks')
                      AND lower(t.tgname) =
                          'trg_clear_bitcoin_direct_block_update_guard'
                      AND NOT t.tgisinternal
                      AND t.tgenabled = 'O'
                      AND t.tgtype = 16
                      AND lower(p.proname) =
                          'clear_bitcoin_direct_block_update_guard'
                      AND p.pronargs = 0
                      AND p.prorettype = 'trigger'::regtype
                      AND NOT p.prosecdef
                      AND l.lanname = 'plpgsql'
                      AND p.proconfig @> ARRAY['search_path=pg_catalog']
                      AND regexp_replace(lower(p.prosrc),
                          '[[:space:]]', '', 'g') =
                          'beginperformset_config(''miningcore.direct_settlement_update'',''off'',true);returnnull;end;'
                ) AS ready
            )
            SELECT (SELECT COUNT(*) = 11
                    FROM required_columns r
                    JOIN actual_columns a USING(name)
                    WHERE a.data_type = r.data_type)
               AND (SELECT ready FROM required_constraint)
               AND (SELECT ready FROM required_candidate_index)
               AND (SELECT ready FROM required_reconciliation_index)
               AND (SELECT ready FROM required_submission_index)
               AND (SELECT ready FROM required_update_guard)
               AND (SELECT ready FROM required_clear_update_guard)";

        return con.ExecuteScalarAsync<bool>(new CommandDefinition(query,
            cancellationToken: ct));
    }
    
    public async Task<uint> GetPoolDuplicateBlockCountByPoolHeightNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, BlockStatus[] status)
    {
        const string query = @"SELECT COUNT(id) FROM blocks WHERE poolid = @poolId AND blockheight = @height AND status = ANY(@status)";
        
        return await con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new
        {
            poolId,
            height,
            status = status.Select(x => x.ToString().ToLower()).ToArray()
        }));
    }
    
    public async Task<uint> GetPoolDuplicateBlockBeforeCountByPoolHeightNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, BlockStatus[] status, DateTime before)
    {
        const string query = @"SELECT COUNT(id) FROM blocks WHERE poolid = @poolId AND blockheight = @height AND status = ANY(@status) AND created < @before";
        
        return await con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new
        {
            poolId,
            height,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            before
        }));
    }
    
    public async Task<uint> GetPoolDuplicateBlockAfterCountByPoolHeightNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, BlockStatus[] status, DateTime after)
    {
        const string query = @"SELECT COUNT(id) FROM blocks WHERE poolid = @poolId AND blockheight = @height AND status = ANY(@status) AND created > @after";
        
        return await con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new
        {
            poolId,
            height,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            after
        }));
    }

    public async Task<uint> GetPoolDuplicateBlockBeforeCountByPoolHeightAndHashNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, string hash, BlockStatus[] status, DateTime before)
    {
        const string query = @"SELECT COUNT(id) FROM blocks WHERE poolid = @poolId AND blockheight = @height AND hash = @hash AND status = ANY(@status) AND created < @before";
        
        return await con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new
        {
            poolId,
            height,
            hash,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            before
        }));
    }

    public async Task<uint> GetPoolDuplicateBlockAfterCountByPoolHeightAndHashNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, string hash, BlockStatus[] status, DateTime after)
    {
        const string query = @"SELECT COUNT(id) FROM blocks WHERE poolid = @poolId AND blockheight = @height AND hash = @hash AND status = ANY(@status) AND created > @after";
        
        return await con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new
        {
            poolId,
            height,
            hash,
            status = status.Select(x => x.ToString().ToLower()).ToArray(),
            after
        }));
    }
}
