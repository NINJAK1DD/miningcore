using Miningcore.Rpc;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using AutoMapper;
using Dapper;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using WalletLedger = Miningcore.Persistence.Postgres.Repositories.WalletLedger;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;
using Newtonsoft.Json;
using NLog;
using Polly;
using Polly.CircuitBreaker;
using Contract = Miningcore.Contracts.Contract;
using Share = Miningcore.Blockchain.Share;

namespace Miningcore.Mining;

/// <summary>
/// Asynchronously persist shares produced by all pools for processing by coin-specific payment processor(s)
/// </summary>
public partial class ShareRecorder : StartupGatedBackgroundService, IBlockCandidateRecorder,
    ISharePersistenceQueueMetricsProvider
{
    private const string InvalidQueuedShareIdsKey = "Miningcore.InvalidQueuedShareIds";
    private const string AccountingQuarantinePathKey = "Miningcore.AccountingQuarantinePath";

    // Test-only compatibility constructor. Production DI must provide the fail-stop handler;
    // this sentinel throws if a test unexpectedly reaches the dual-durability-loss path.
    internal ShareRecorder(IConnectionFactory cf,
        IMapper mapper,
        JsonSerializerSettings jsonSerializerSettings,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        ClusterConfig clusterConfig,
        IMessageBus messageBus,
        ICandidatePersistenceFailureHandler candidateFailureHandler = null) :
        this(cf, mapper, jsonSerializerSettings, shareRepo, blockRepo,
            PrepareTestRecoveryState(clusterConfig),
            messageBus, MissingShareRecoveryFailureHandler.Instance,
            MissingMiningFailStopCoordinator.Instance,
            new TestShareRecoveryPathOwnership(
                ShareRecoveryFatalState.ResolveRecoveryFilename(clusterConfig)),
            candidateFailureHandler)
    {
    }

    internal ShareRecorder(IConnectionFactory cf,
        IMapper mapper,
        JsonSerializerSettings jsonSerializerSettings,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        ClusterConfig clusterConfig,
        IMessageBus messageBus,
        IShareRecoveryFailureHandler recoveryFailureHandler,
        IMiningFailStopCoordinator failStopCoordinator,
        ICandidatePersistenceFailureHandler candidateFailureHandler) :
        this(cf, mapper, jsonSerializerSettings, shareRepo, blockRepo,
            PrepareTestRecoveryState(clusterConfig), messageBus,
            recoveryFailureHandler, failStopCoordinator,
            new TestShareRecoveryPathOwnership(
                ShareRecoveryFatalState.ResolveRecoveryFilename(clusterConfig)),
            candidateFailureHandler)
    {
    }

    // Test-only compatibility constructor for fixtures that exercise the real failure handler.
    // Production DI selects the public constructor and supplies its singleton ownership guard.
    internal ShareRecorder(IConnectionFactory cf,
        IMapper mapper,
        JsonSerializerSettings jsonSerializerSettings,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        ClusterConfig clusterConfig,
        IMessageBus messageBus,
        IShareRecoveryFailureHandler recoveryFailureHandler,
        IMiningFailStopCoordinator failStopCoordinator) :
        this(cf, mapper, jsonSerializerSettings, shareRepo, blockRepo,
            PrepareTestRecoveryState(clusterConfig), messageBus,
            recoveryFailureHandler, failStopCoordinator,
            new TestShareRecoveryPathOwnership(
                ShareRecoveryFatalState.ResolveRecoveryFilename(clusterConfig)))
    {
    }

    private static ClusterConfig PrepareTestRecoveryState(ClusterConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        // Tests using the compatibility constructor own temporary recovery files but do not run
        // beneath systemd's STATE_DIRECTORY. Keep their independent anchor beside that temporary
        // fixture rather than writing to the developer profile. Production DI cannot select this
        // constructor because it supplies IShareRecoveryFailureHandler.
        if(string.IsNullOrWhiteSpace(config.ShareRecoveryStateDirectory))
            config.ShareRecoveryStateDirectory = Path.GetDirectoryName(
                ShareRecoveryFatalState.ResolveRecoveryFilename(config));

        return config;
    }

    public ShareRecorder(IConnectionFactory cf,
        IMapper mapper,
        JsonSerializerSettings jsonSerializerSettings,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        ClusterConfig clusterConfig,
        IMessageBus messageBus,
        IShareRecoveryFailureHandler recoveryFailureHandler,
        IMiningFailStopCoordinator failStopCoordinator,
        IShareRecoveryPathOwnership recoveryPathOwnership,
        ICandidatePersistenceFailureHandler candidateFailureHandler = null,
        IMasterClock clock = null)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(mapper);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(jsonSerializerSettings);
        Contract.RequiresNonNull(messageBus);
        ArgumentNullException.ThrowIfNull(recoveryFailureHandler);
        ArgumentNullException.ThrowIfNull(failStopCoordinator);
        ArgumentNullException.ThrowIfNull(recoveryPathOwnership);

        this.cf = Persistence.Postgres.PgConnectionFactory.ForLocalAccounting(cf);
        if(!string.IsNullOrEmpty(clusterConfig.Persistence?.Postgres?.MergedMiningLedger))
            this.cf=Persistence.Postgres.PgConnectionFactory.ForBeamReservation(this.cf);
        beamDatabase=Persistence.Postgres.PgConnectionFactory.ForBeamReservation(this.cf);
        this.mapper = mapper;
        this.jsonSerializerSettings = jsonSerializerSettings;
        this.messageBus = messageBus;
        this.candidateFailureHandler = candidateFailureHandler ??
            NullCandidatePersistenceFailureHandler.Instance;
        this.recoveryFailureHandler = recoveryFailureHandler;
        this.failStopCoordinator = failStopCoordinator;
        this.recoveryPathOwnership = recoveryPathOwnership;
        this.clusterConfig = clusterConfig;
        this.clock = clock ?? new StandardClock();

        this.shareRepo = shareRepo;
        this.blockRepo = blockRepo;

        pools = clusterConfig.Pools.ToDictionary(x => x.Id, x => x);
        mergedRoutes=new(clusterConfig);
        var mergedPairs = ShareRelay.ActiveMergedPairs(clusterConfig).ToArray();
        soloPairs = mergedPairs.Where(x=>!ShareRelay.UsesPooledAccounting(x.Parent,x.Aux))
            .SelectMany(x=>new[]{x.Parent.Id,x.Aux.Id}.Select(id=>(Id:id, Pair:(Parent:x.Parent.Id, Auxiliary:x.Aux.Id))))
            .ToLookup(x=>x.Id,x=>x.Pair,StringComparer.Ordinal);
        foreach(var (parent,aux) in mergedPairs)
        {
            var sides = aux.PaymentProcessing?.PayoutScheme == PayoutScheme.SOLO && parent.PaymentProcessing?.PayoutScheme == PayoutScheme.SOLO ?
                soloMergedSides : pooledMergedSides;
            sides.Add(parent.Id);
            sides.Add(aux.Id);
        }

        BuildFaultHandlingPolicy();
        recoveryFilename = ShareRecoveryFatalState.ResolveRecoveryFilename(clusterConfig);
        recoveryTerminalState = new ShareRecoveryTerminalState(recoveryFilename,
            ShareRecoveryFatalState.ResolveStateDirectory(clusterConfig));
        recoveryImportState = new ShareRecoveryImportState(recoveryFilename,
            ShareRecoveryFatalState.ResolveStateDirectory(clusterConfig));
        RecoveryTerminalStateWrite = recoveryTerminalState.Write;
        RecoveryTerminalStateRemove = recoveryTerminalState.RemoveAfterArchive;
        recoveryWriteState = RecoveryWriteStates.GetOrAdd(recoveryFilename,
            _ => new RecoveryJournalWriteState());
    }

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();
    private readonly IShareRepository shareRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly IConnectionFactory beamDatabase;
    private readonly JsonSerializerSettings jsonSerializerSettings;
    private readonly IMessageBus messageBus;
    private readonly ICandidatePersistenceFailureHandler candidateFailureHandler;
    private readonly IShareRecoveryFailureHandler recoveryFailureHandler;
    private readonly IMiningFailStopCoordinator failStopCoordinator;
    private readonly IShareRecoveryPathOwnership recoveryPathOwnership;
    private readonly ClusterConfig clusterConfig;
    private readonly IMasterClock clock;
    private readonly Dictionary<string, PoolConfig> pools;
    private readonly HashSet<string> pooledMergedSides = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> soloMergedSides = new(StringComparer.OrdinalIgnoreCase);
    private readonly IMapper mapper;

    private IAsyncPolicy faultPolicy;
    private bool hasLoggedPolicyFallbackFailure;
    private string recoveryFilename;
    private const int RetryCount = 3;
    private const string PolicyContextKeyShares = "share";
    private const string PolicyContextKeyDatabaseError = "database-error";
    private const string RecoveryBatchV1StartPrefix =
        "# miningcore-recovery-batch-v1 start ";
    private const string RecoveryBatchV1EndPrefix =
        "# miningcore-recovery-batch-v1 end ";
    private const string RecoveryBatchV2StartPrefix =
        "# miningcore-recovery-batch-v2 start ";
    private const string RecoveryBatchV2EndPrefix =
        "# miningcore-recovery-batch-v2 end ";
    private const string RecoveryJournalMagicV1 =
        "# miningcore-recovery-journal-v1";
    internal const string RecoveryJournalMagic =
        "# miningcore-recovery-journal-v2";
    internal const int MaxOrdinaryRecoveryRecordLineLength =
        1024 * 1024;
    // A Bitcoin direct-submission recovery record can contain the complete maximum-weight
    // serialized block as hexadecimal plus its immutable settlement evidence.
    internal const int MaxRecoveryRecordLineLength = 16 * 1024 * 1024;
    private const string EmptyFrameDigest =
        "0000000000000000000000000000000000000000000000000000000000000000";
    private bool notifiedAdminOnPolicyFallback = false;
    private static readonly ConcurrentDictionary<string, RecoveryJournalWriteState> RecoveryWriteStates =
        new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
    private readonly RecoveryJournalWriteState recoveryWriteState;
    private readonly ShareRelay.MergedRoutes mergedRoutes;
    private readonly ILookup<string,(string Parent,string Auxiliary)> soloPairs;
    private readonly ShareRecoveryTerminalState recoveryTerminalState;
    private readonly ShareRecoveryImportState recoveryImportState;
    internal string RecoveryTerminalStateFilename => recoveryTerminalState.Filename;
    internal string RecoveryImportStateFilename => recoveryImportState.Filename;
    internal Action<long, string> RecoveryTerminalStateWrite { get; set; }
    internal Action RecoveryTerminalStateRemove { get; set; }
    internal Action RecoveryAnchorRemovedCheckpoint { get; set; } = () => { };
    internal Action RecoveryJournalPathValidatedCheckpoint { get; set; } =
        () => { };
    internal Action<ShareRecoveryImportState.ImportPhase>
        RecoveryImportStateWriteCheckpoint
    {
        set => recoveryImportState.WriteCheckpoint = value ?? (_ => { });
    }
    internal Action RecoveryImportStateRemoveCheckpoint
    {
        set => recoveryImportState.RemoveCheckpoint = value ?? (() => { });
    }
    internal Action RecoveryImportStateRemoveDirectorySyncCheckpoint
    {
        set => recoveryImportState.RemoveDirectorySyncCheckpoint =
            value ?? (() => { });
    }
    internal Func<string, IEnumerable<string>> RecoveryAliasEnumerateEntries
        { get; set; } = Directory.EnumerateFileSystemEntries;
    private readonly CancellationTokenSource blockCandidateShutdown = new();
    private int blockCandidateShutdownStarted;
    internal TimeSpan ShutdownDatabaseAttemptTimeout { get; set; } =
        TimeSpan.FromSeconds(5);
    internal TimeSpan ShutdownPersistenceDrainTimeout { get; set; } =
        TimeSpan.FromSeconds(20);
    internal TimeSpan ShutdownRecoveryCompletionTimeout { get; set; } =
        TimeSpan.FromSeconds(15);
    internal int PersistenceQueueCapacity { get; set; } = 65_536;
    internal int EmergencyJournalQueueCapacity { get; set; } = 1_024;
    internal int PersistenceQueueDepth =>
        Volatile.Read(ref persistenceQueueAccounting)?.Depth ?? 0;
    internal int PersistenceQueueHighWatermark =>
        Volatile.Read(ref persistenceQueueAccounting)?.HighWatermark ?? 0;
    internal long PersistenceQueueOverflowCount =>
        Volatile.Read(ref persistenceQueueAccounting)?.OverflowCount ?? 0;
    internal int EmergencyJournalQueueDepth =>
        Volatile.Read(ref emergencyJournalQueueAccounting)?.Depth ?? 0;
    internal int EmergencyJournalQueueHighWatermark =>
        Volatile.Read(ref emergencyJournalQueueAccounting)?.HighWatermark ?? 0;
    internal long EmergencyJournalQueueOverflowCount =>
        Volatile.Read(ref emergencyJournalQueueAccounting)?.OverflowCount ?? 0;
    SharePersistenceQueueMetricsSnapshot
        ISharePersistenceQueueMetricsProvider.GetPersistenceQueueMetrics() =>
        Volatile.Read(ref persistenceQueueAccounting)?.GetSnapshot() ??
        new SharePersistenceQueueMetricsSnapshot(0, 0,
            PersistenceQueueCapacity, 0);
    SharePersistenceQueueMetricsSnapshot
        ISharePersistenceQueueMetricsProvider.GetEmergencyJournalQueueMetrics() =>
        Volatile.Read(ref emergencyJournalQueueAccounting)?.GetSnapshot() ??
        new SharePersistenceQueueMetricsSnapshot(0, 0,
            EmergencyJournalQueueCapacity, 0);
    private BoundedQueueAccounting<QueuedShare> persistenceQueueAccounting;
    private BoundedQueueAccounting<QueuedShare> emergencyJournalQueueAccounting;
    private IDisposable shareSubscription;
    private ChannelWriter<QueuedShare> persistenceQueueWriter;
    private ChannelWriter<QueuedShare> emergencyJournalQueueWriter;
    private readonly CancellationTokenSource persistenceDrainCancellation = new();
    private readonly ConcurrentDictionary<long, QueuedShare> unresolvedShares = new();
    private readonly object deferredFailStopGate = new();
    private readonly List<Task> deferredFailStopHandling = new();
    private readonly HashSet<Task> beamIntake = new();
    private readonly Dictionary<string,int> beamCandidates = new(StringComparer.Ordinal);
    private sealed class BeamOrdinaryLane
    {
        internal readonly Queue<(Share Share, TaskCompletionSource Receipt)> Queue = new();
        internal int Outstanding;
    }
    private readonly Dictionary<string,BeamOrdinaryLane> beamLanes = new(StringComparer.Ordinal);
    private const int BeamCandidateCapacity = 16, BeamOrdinaryCapacity = 1024, BeamBatchSize = 250;
    private int recorderRecoveryOwnershipHeld;
    private long nextQueuedShareId;
    internal SemaphoreSlim RecoveryWriteGate => recoveryWriteState.Gate;
    internal long RecoveryValidationBytesRead =>
        Interlocked.Read(ref recoveryValidationBytesRead);
    private long recoveryValidationBytesRead;
    internal Action<string> RecoveryDirectorySync { get; set; }
    internal Action<string, string> RecoveryArchiveMove { get; set; }
    internal Action RecoveryArchiveMoveCheckpoint { get; set; } = () => { };
    internal Func<Stream, Task> RecoveryJournalFlush { get; set; } =
        FlushRecoveryJournalAsync;

    internal static void ForgetRecoveryWriteStateForTests(string filename)
    {
        RecoveryWriteStates.TryRemove(Path.GetFullPath(filename), out _);
    }
    private static readonly HashSet<string> UncertainBlockTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "auxpow-claim",
        Blockchain.Beam.BeamConstants.UncertainBlockType,
        "parent-uncertain",
        "merged-parent-uncertain",
    };
    // This is intentionally a propagation bound, not an overloaded-database
    // tolerance. After it expires the exact candidate is fsynced to the
    // recovery journal, submitted to the daemon, and the late database attempt
    // is observed in the background. The retryable timeout alone does not
    // schedule a deferred fail-stop. It is deliberately not configurable:
    // operators cannot trade away this propagation boundary while direct
    // settlement is enabled.
    private static readonly TimeSpan DirectSubmissionDatabasePropagationBound =
        TimeSpan.FromSeconds(2);

    internal async Task PersistSharesAsync(IList<Share> shares,
        CancellationToken ct = default)
    {
        var context = new Dictionary<string, object> { { PolicyContextKeyShares, shares } };

        await faultPolicy.ExecuteAsync((ctx, token) =>
                PersistSharesCoreAsync((IList<Share>) ctx[PolicyContextKeyShares], token),
                context, ct);
    }

    public async Task VerifyMergedIntakeAsync(string parent,string auxiliary,bool pps,bool soloPair,CancellationToken ct)
    {
        if(soloPair)
        {
            await cf.RunTx((c,t)=>MergedRouteContract.VerifySoloAsync(c,t,parent,auxiliary,ct),ct:ct);
            return;
        }
        if(clusterConfig.ShareRelay!=null && cf is Persistence.Postgres.PgConnectionFactory {RequiresWalletBinding:true} owner)
            owner.ApprovedRelayOrigin(clusterConfig.Persistence?.Postgres?.MergedMiningLedger);
        var scope=pps ? WalletLedger.Scope.Pps : WalletLedger.Scope.AccountedIntake;
        var route=mergedRoutes.ForParent(parent);
        if(route==null || route.Auxiliary!=auxiliary)
            throw new LedgerVerificationException("No matching pooled route for merged intake");
        await cf.RunTx(async (c,t)=>{
            if(cf is Persistence.Postgres.PgConnectionFactory {RequiresWalletBinding:true} financial)
                await financial.PinWalletLedgerAsync(c,t,ct,scope);
            else await WalletLedger.PinMergedApprovalAsync(c,t,clusterConfig.Persistence?.Postgres?.MergedMiningLedger,scope,ct);
            await route.PinAsync(c,t,ct);
        },ct:ct);
    }

    private Task VerifyMergedLedgerAsync(WalletLedger.Scope scope,CancellationToken ct) =>
        cf is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding: false } ?
            cf.RunTx((c,t) => WalletLedger.PinMergedApprovalAsync(c,t,clusterConfig.Persistence?.Postgres?.MergedMiningLedger,scope,ct), ct:ct) : Task.CompletedTask;

    private static WalletLedger.Scope MergedRecoveryScope(RecoveryJournalOrigins.Obligations obligations) =>
        RecoveryJournalOrigins.WalletScope(obligations.Required==default ? 'i' : obligations.Required);

    private bool RequiresMergedApproval(Share s, bool recovery)
    {
        if(s.RequiresMergedLedger || RecoveryJournalOrigins.IsMerged(s.RecoveryOriginLedger)) return true;
        var configured = !string.IsNullOrEmpty(clusterConfig.Persistence?.Postgres?.MergedMiningLedger);
        var accounted = !s.BlockOnly && !string.IsNullOrEmpty(s.AccountingId);
        if(accounted && (pooledMergedSides.Contains(s.PoolId) ||
            (Guid.TryParse(s.AccountingId,out var id) && id.Version == 8) ||
            s.PairedShare != null || s.AccountingRole is ShareAccountingRole.Parent or ShareAccountingRole.Auxiliary ||
            (recovery && (configured || (s.RecoveryOriginLedger==null &&
                s.AccountingRole==ShareAccountingRole.Single && CouldBeMergedParent(s.PoolId))))))
            return true;
        // Offline recovery intentionally strips pool payment settings. A configured
        // approval still governs legacy PPS block-only outcomes without a winning ID.
        return s.BlockOnly && s.BlockType is ("auxpow" or "auxpow-claim" or "merged-parent" or "merged-parent-uncertain") &&
            (s.WinningAccountingId.HasValue || pooledMergedSides.Contains(s.PoolId) ||
             pools.GetValueOrDefault(s.PoolId)?.PaymentProcessing?.PayoutScheme == PayoutScheme.PPS ||
             (recovery && !(s.SoloMergedOutcome && IsPlainMergedOutcome(s))));
    }

    private bool CouldBeMergedParent(string id)
    {
        var template=pools.GetValueOrDefault(id)?.Template;
        return template==null || (template is BitcoinTemplate &&
            (string.Equals(template.Symbol,"LTC",StringComparison.OrdinalIgnoreCase) ||
             string.Equals(template.Symbol,"DOGE",StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsPlainMergedOutcome(Share s) => s.IsBlockCandidate && s.BlockOnly &&
        s.BlockType is ("auxpow" or "auxpow-claim" or "merged-parent" or "merged-parent-uncertain") &&
        !s.WinningAccountingId.HasValue && s.AccountingId==null && s.PairedShare==null &&
        s.AccountingRole==ShareAccountingRole.None && s.PpsCalculatedAmount==null && !s.RequiresMergedLedger;

    public async Task ReserveMergedCandidatesAsync(Share[] reservations, Share accounting, CancellationToken ct)
    {
        var events=await cf.RunTx(async (con,tx) =>
        {
            ArgumentNullException.ThrowIfNull(accounting);
            var winner = ShareAccounting.ParseCanonicalId(accounting.AccountingId);
            if(accounting.IsBlockCandidate || accounting.BlockOnly || reservations.Any(s=>s.WinningAccountingId!=winner))
                throw new InvalidDataException("Merged candidate and statistical accounting identity differ");
            if(!mergedRoutes.Accepts(accounting) || reservations.Any(row=>!mergedRoutes.For(accounting).Matches(row)))
                throw new InvalidDataException("Merged candidate reservation is outside its commissioned parent and auxiliary route");
            // Same financial transaction: neither a sender crash nor a lost relay frame
            // can expose a round without its original projections and PPS liability.
            var admitted=await PersistSharesBatchAsync(con,tx,[accounting],ct,mergedAdmission:true);
            if(admitted.Accounting.Single().Outcome != ShareAccountingInsertResult.Inserted)
                throw new InvalidDataException("Merged proof accounting already exists; refusing a second submission");
            foreach(var share in reservations)
            {
                var row=mapper.Map<Block>(share);
                row.Status=BlockStatus.Pending;
                if(!await blockRepo.LockWinningShareAsync(con,tx,row) || !await blockRepo.InsertAsync(con,tx,row,ct))
                    throw new InvalidDataException("Merged candidate reservation was not inserted; refusing submission");
            }
            return admitted.Accounting;
        },ct:ct,classifyCommitOutcome:true);
        try { PublishAccountingTelemetry(events); }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ShareRecorder.MergedAdmissionTelemetry", failure: ex);
        }
    }

    // The pending row is the write-ahead record. A lost commit acknowledgement
    // must stop submission, not cause a second insert or a blind daemon retry.
    public async Task<Block> ReserveZanoCandidateAsync(Share share, CancellationToken ct)
    {
        var pool = clusterConfig.Pools.Single(p => p.Enabled && p.Id == share.PoolId);
        if(pool.Template is not ZanoCoinTemplate || !share.IsBlockCandidate || share.BlockRecordEmitted ||
            string.IsNullOrWhiteSpace(share.Miner) || !Payments.OrdinaryRewardPolicy.MatchesLiveCandidate(pool, share) ||
            share.OrdinaryRewardPolicy != Payments.OrdinaryRewardPolicy.Capture(pool))
            throw new InvalidDataException("Invalid Zano candidate or original reward terms");

        var row = mapper.Map<Block>(share);
        row.Status = BlockStatus.Pending;
        if(!Blockchain.Zano.ZanoJobManager.TryReadProof(row, out _))
            throw new InvalidDataException("Invalid Zano candidate evidence");

        try
        {
            await cf.RunTx(async (con, tx) =>
            {
                await PinIntakeAsync(con, tx, ct);
                if(!await blockRepo.InsertAsync(con, tx, row, ct))
                    throw new InvalidDataException("Zano candidate already recorded; refusing resubmission");
            }, ct: ct, classifyCommitOutcome: true, resourceCleanupTimeout: TimeSpan.FromSeconds(2));
        }
        catch(TransactionCommittedCleanupException cleanup)
        {
            // Only cleanup failed. RunTx received the commit acknowledgement.
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ShareRecorder.ZanoCommittedCleanup", failure: cleanup);
        }
        return row;
    }

    public Task PersistBlockCandidateAsync(Share share)
    {
        ArgumentNullException.ThrowIfNull(share);

        if(!share.BlockOnly || !share.IsBlockCandidate)
            throw new ArgumentException(
                "Synchronous block persistence requires a block-only candidate", nameof(share));

        // Shutdown may stop awaiting an in-flight insert and journal this candidate while the
        // original PostgreSQL operation later commits. Only candidate types whose stable identity
        // is backed by a matching unique index and conflict clause are safe on that path.
        BlockOnlyCandidatePersistenceRules.EnsureDeclared(share);

        return PersistBlockCandidateDurablyAsync(new[] { share });
    }

    public async Task<DirectBlockSubmissionPreparation>
        PersistDirectBlockSubmissionAsync(Share share)
    {
        ArgumentNullException.ThrowIfNull(share);
        if(!share.BlockOnly || !share.IsBlockCandidate ||
           !string.Equals(share.BlockType,
               BitcoinDirectCoinbaseSettlement.BlockType,
               StringComparison.Ordinal))
            throw new ArgumentException(
                "Direct submission persistence requires a direct block-only candidate",
                nameof(share));

        BlockOnlyCandidatePersistenceRules.EnsureDeclared(share);
        BitcoinDirectSubmission.ValidatePreparedShare(share);

        Exception databaseError = null;
        Exception journalError = null;
        var failStopReason =
            DirectBlockSubmissionFailStopReason.UnexpectedDatabaseFailure;
        var databaseAttempt = PersistSharesCoreAsync(new[] { share });

        try
        {
            await databaseAttempt.WaitAsync(
                DirectSubmissionDatabasePropagationBound);
            return new DirectBlockSubmissionPreparation();
        }
        catch(Exception ex) when(ex is not TransactionCommittedCleanupException and
            not TransactionCommitOutcomeUncertainException)
        {
            databaseError = ex;
            if(!databaseAttempt.IsCompleted)
                _ = ObserveLateCandidateDatabaseAttemptAsync(databaseAttempt);
        }
        catch(TransactionCommittedCleanupException cleanupError)
        {
            databaseError = cleanupError;
            failStopReason =
                DirectBlockSubmissionFailStopReason.CommittedCleanupFailure;
        }
        catch(TransactionCommitOutcomeUncertainException commitError)
        {
            databaseError = commitError;
            failStopReason =
                DirectBlockSubmissionFailStopReason.CommitOutcomeUncertain;
        }

        try
        {
            // The exact serialized block is now fsync-backed before submitblock. This fallback
            // intentionally avoids the ordinary 2/4/8-second retry ladder on Bitcoin's
            // propagation-critical path. A late database commit remains idempotent.
            await WriteRecoveryJournalAsync(new[] { share });
            NotifyAdminOnPolicyFallbackSafely();
        }
        catch(Exception journalFailure)
        {
            journalError = journalFailure;
            if(failStopReason ==
               DirectBlockSubmissionFailStopReason.CommittedCleanupFailure)
            {
                // PostgreSQL is known to have committed the authoritative outbox.
                // Preserve propagation priority and report the secondary journal
                // failure after submitblock.
                return new DirectBlockSubmissionPreparation(databaseError,
                    failStopReason, journalError);
            }

            await candidateFailureHandler.StopClusterAsync(new[] { share },
                databaseError, journalFailure, false);
            RethrowCandidatePersistenceFailure(databaseError, journalFailure);
        }

        var deferredError = failStopReason is
            DirectBlockSubmissionFailStopReason.CommittedCleanupFailure or
            DirectBlockSubmissionFailStopReason.CommitOutcomeUncertain
            ? databaseError
            : IsRetryablePersistenceException(databaseError)
                ? null
                : databaseError;
        return new DirectBlockSubmissionPreparation(deferredError,
            failStopReason, journalError);
    }

    public async Task CompleteDirectBlockSubmissionPreparationAsync(
        Share share, DirectBlockSubmissionPreparation preparation)
    {
        ArgumentNullException.ThrowIfNull(share);
        if(preparation?.DeferredFailStopError == null)
            return;

        // Submission was allowed to run because the exact block was durable in
        // PostgreSQL, the recovery journal, or both. Execute the database-health
        // fail-stop only after the propagation attempt.
        switch(preparation.DeferredFailStopReason)
        {
            case DirectBlockSubmissionFailStopReason.CommittedCleanupFailure:
                await recoveryFailureHandler
                    .StopClusterAfterReplaySafeCommittedCleanupAsync(
                        new[] { share }, recoveryFilename,
                        preparation.DeferredFailStopError,
                        preparation.JournalError);
                break;

            case DirectBlockSubmissionFailStopReason.CommitOutcomeUncertain:
                await recoveryFailureHandler
                    .StopClusterForReplaySafeUncertainCommitAsync(
                        new[] { share }, recoveryFilename,
                        preparation.DeferredFailStopError);
                break;

            case DirectBlockSubmissionFailStopReason.UnexpectedDatabaseFailure:
                await candidateFailureHandler.StopClusterAsync(new[] { share },
                    preparation.DeferredFailStopError,
                    preparation.JournalError, true);
                break;

            case DirectBlockSubmissionFailStopReason.None:
            default:
                await candidateFailureHandler.StopClusterAsync(new[] { share },
                    preparation.DeferredFailStopError,
                    preparation.JournalError, true);
                throw new InvalidOperationException(
                    $"Unsupported deferred direct-submission fail-stop reason " +
                    $"'{preparation.DeferredFailStopReason}'",
                    preparation.DeferredFailStopError);
        }

        RethrowCandidatePersistenceFailure(
            preparation.DeferredFailStopError, preparation.JournalError);
    }

    public async Task<Block> RecordDirectBlockSubmissionAttemptAsync(
        Share share, BitcoinDirectSubmissionOutcome outcome,
        DateTime attemptedAt)
    {
        ArgumentNullException.ThrowIfNull(share);
        var updated = await cf.RunTx(async (con, tx) =>
        {
            await PinIntakeAsync(con, tx, default);
            var row = await blockRepo.RecordBitcoinDirectSubmissionAttemptAsync(con, tx,
                share.PoolId, share.BlockHash, outcome, attemptedAt,
                BitcoinDirectSubmission.MinimumDefinitiveMisses,
                attemptedAt - BitcoinDirectSubmission.UncertainLifetime);

            // The daemon call runs outside the transaction. If a repair replaced
            // the reservation meanwhile, roll back the attempt and never notify
            // a finder based solely on a matching pool id and block hash.
            if(row != null && (BitcoinCashDirect.IsCashFinder(share.Miner) ||
                BitcoinCashDirect.IsCashFinder(row.Miner)))
            {
                if(row.Miner != share.Miner || row.DirectSubmissionBlock != share.DirectSubmissionBlock ||
                    row.BlockHeight != checked((ulong) share.BlockHeight))
                    throw new InvalidDataException("BCH direct reservation changed during submission");
                BitcoinDirectSubmission.ValidatePersistedBlock(row);
            }

            return row;
        });

        if(updated != null && string.Equals(updated.DirectSubmissionState,
               BitcoinDirectSubmission.ObservedActive,
               StringComparison.Ordinal))
            NotifyPersistedBlocks(new[] { (share.PoolId, updated) });

        return updated;
    }

    public async Task<bool> CommitCashReplayAsync(Block block, int originalAttempts, CancellationToken ct)
    {
        var saved = await cf.RunTx(async (con, tx) =>
        {
            await PinIntakeAsync(con, tx, ct);
            var current = await blockRepo.GetBlockByIdForUpdateAsync(con, tx, block.Id);
            if(current?.Status != BlockStatus.Pending ||
               !BitcoinDirectSubmission.RequiresReplay(current.DirectSubmissionState) ||
               current.DirectSubmissionAttempts != originalAttempts ||
               !Payments.PayoutManager.SameDirectEvidence(current, block) ||
               !Payments.PayoutManager.CanApplyDirectSubmissionClassification(current, block))
                return false;
            return await blockRepo.UpdateBlockAsync(con, tx, block);
        }, ct: ct);
        if(saved && block.NotifyBlockFoundOnUpdate)
            NotifyPersistedBlocks(new[] { (block.PoolId, block) });
        return saved;
    }

    public Task<Block[]> GetDirectBlockSubmissionsForReplayAsync(string poolId,
        long afterId, int pageSize, CancellationToken ct) => cf.RunTx(async (con, tx) =>
    {
        await PinIntakeAsync(con, tx, ct);
        return await blockRepo.GetBitcoinDirectSubmissionsForReplayAsync(con, poolId, afterId, pageSize, ct);
    }, ct: ct);

    private Task PinIntakeAsync(IDbConnection con, IDbTransaction tx, CancellationToken ct) =>
        cf is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding: true } financial
            ? financial.PinWalletLedgerAsync(con, tx, ct, WalletLedger.Scope.Intake) : Task.CompletedTask;

    public Task<Block> QuarantineDirectBlockSubmissionAsync(string poolId, long blockId,
        CancellationToken ct) => cf.RunTx(async (con, tx) =>
    {
        ct.ThrowIfCancellationRequested();
        await PinIntakeAsync(con, tx, ct);
        var block = await blockRepo.GetBlockByIdForUpdateAsync(con, tx,
            blockId);

        if(block == null || block.PoolId != poolId ||
           !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block) ||
           !BitcoinDirectSubmission.RequiresReplay(
               block.DirectSubmissionState))
            return block;

        // Replay validated an earlier snapshot. A repair can commit before this lock.
        try
        {
            BitcoinDirectSubmission.ValidatePersistedBlock(block);
            if(pools.TryGetValue(poolId, out var owner) && owner.Coin == "bitcoin-cash")
                BitcoinCashDirect.VerifyBinding(owner, block);
            return block;
        }
        catch(InvalidDataException)
        {
            // Only quarantine evidence still malformed while holding the row lock.
        }

        block.Status = BlockStatus.Quarantined;
        block.DirectSubmissionState = BitcoinDirectSubmission.Quarantined;
        block.DirectSettlementLastChecked = clock.Now;

        if(!await blockRepo.UpdateBlockAsync(con, tx, block))
            throw new InvalidOperationException(
                $"Unable to persist quarantine for direct-SOLO block " +
                $"{block.BlockHeight} [{block.Hash}]");

        return block;
    });

    public void BeginShutdown()
    {
        if(Interlocked.Exchange(ref blockCandidateShutdownStarted, 1) == 0)
            blockCandidateShutdown.Cancel();
    }

    private bool IsBlockCandidateShutdown =>
        Volatile.Read(ref blockCandidateShutdownStarted) != 0;

    private async Task PersistBlockCandidateDurablyAsync(IList<Share> shares)
    {
        Exception lastError = null;
        var unexpectedDatabaseFailure = false;

        for(var attempt = 0; attempt <= RetryCount; attempt++)
        {
            var databaseAttempt = PersistSharesCoreAsync(shares);

            try
            {
                await AwaitCandidateDatabaseAttemptAsync(databaseAttempt);
                return;
            }
            catch(TransactionCommittedCleanupException cleanupError)
            {
                await recoveryFailureHandler.StopClusterAfterCommittedCleanupAsync(
                    shares.ToArray(), recoveryFilename, cleanupError);
                throw;
            }
            catch(TransactionCommitOutcomeUncertainException commitError)
            {
                await recoveryFailureHandler.StopClusterForUncertainCommitAsync(
                    shares.ToArray(), recoveryFilename, commitError);
                throw;
            }
            catch(Exception ex) when(IsRetryablePersistenceException(ex))
            {
                lastError = ex;

                if(ex is TimeoutException && IsBlockCandidateShutdown &&
                    !databaseAttempt.IsCompleted)
                    _ = ObserveLateCandidateDatabaseAttemptAsync(databaseAttempt);
            }
            catch(Exception ex)
            {
                // A candidate is financially significant regardless of the exception type.
                // Preserve it in the journal even when the database failure falls outside the
                // normal retry policy, then stop the cluster because the pipeline is unhealthy.
                lastError = ex;
                unexpectedDatabaseFailure = true;
                break;
            }

            // Once shutdown starts, do not spend another fourteen seconds in retry delays.
            // The current database attempt was already given its bounded grace period; move
            // directly to the forced recovery-journal flush.
            if(IsBlockCandidateShutdown || attempt == RetryCount)
                break;

            var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
            OnPolicyRetry(lastError, delay, attempt + 1, null);

            try
            {
                await Task.Delay(delay, blockCandidateShutdown.Token);
            }
            catch(OperationCanceledException) when(IsBlockCandidateShutdown)
            {
                break;
            }
        }

        Exception journalError = null;

        try
        {
            await WriteRecoveryJournalAsync(shares);
            NotifyAdminOnPolicyFallbackSafely();
        }
        catch(Exception ex)
        {
            journalError = ex;

            if(!hasLoggedPolicyFallbackFailure)
            {
                logger.Fatal("Fatal error during candidate recovery fallback. Block candidate durability is at risk; preserve evidence and investigate before restarting.");
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Fatal, "ShareRecorder.PersistBlockCandidateDurablyAsync", failure: ex);
                hasLoggedPolicyFallbackFailure = true;
            }
        }

        if(journalError != null)
        {
            await candidateFailureHandler.StopClusterAsync(shares.ToArray(), lastError,
                journalError, false);

            RethrowCandidatePersistenceFailure(lastError, journalError);
        }

        if(unexpectedDatabaseFailure)
        {
            await candidateFailureHandler.StopClusterAsync(shares.ToArray(), lastError,
                null, true);

            RethrowCandidatePersistenceFailure(lastError, null);
        }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void RethrowCandidatePersistenceFailure(Exception databaseError,
        Exception journalError)
    {
        var primary = databaseError ?? journalError ??
            new IOException("Unknown block-candidate persistence failure");

        if(databaseError != null && journalError != null)
            databaseError.Data["RecoveryJournalException"] = journalError;

        ExceptionDispatchInfo.Capture(primary).Throw();
        throw new InvalidOperationException("Unreachable candidate-persistence path");
    }

    private async Task AwaitCandidateDatabaseAttemptAsync(Task databaseAttempt)
    {
        if(!IsBlockCandidateShutdown)
        {
            try
            {
                await databaseAttempt.WaitAsync(blockCandidateShutdown.Token);
                return;
            }
            catch(OperationCanceledException) when(IsBlockCandidateShutdown)
            {
                // Shutdown owns a separate bounded database grace period below. Cancelling this
                // wait does not cancel the database command or its transaction.
            }
        }

        await databaseAttempt.WaitAsync(ShutdownDatabaseAttemptTimeout);
    }

    private static bool IsRetryablePersistenceException(Exception ex) =>
        ex is DbException or SocketException or TimeoutException or BrokenCircuitException;

    private static async Task ObserveLateCandidateDatabaseAttemptAsync(Task databaseAttempt)
    {
        try
        {
            await databaseAttempt;
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "ShareRecorder.ObserveLateCandidateDatabaseAttemptAsync", failure: ex);
        }
    }

    internal Task PersistSharesCoreAsync(IList<Share> shares) =>
        PersistSharesCoreAsync(shares, CancellationToken.None);

    private async Task PersistSharesCoreAsync(IList<Share> shares,
        CancellationToken ct)
    {
        Task<ShareBatchPersistenceResult> Attempt() => cf.RunTx((con, tx) =>
            PersistSharesBatchAsync(con, tx, shares, ct), ct: ct,
            classifyCommitOutcome: true);
        ShareBatchPersistenceResult persistence;
        try { persistence = await Attempt(); }
        catch(LedgerNamespaceChangedException ex) when(!ct.IsCancellationRequested &&
            !ex.Data.Contains(ConnectionFactoryExtensions.RollbackExceptionDataKey) &&
            !ex.Data.Contains(ConnectionFactoryExtensions.CleanupExceptionDataKey))
        {
            // Only a pre-commit namespace revision, after a known rollback. The
            // new transaction verifies the original relation identities again.
            persistence = await Attempt();
        }

        NotifyPersistedBlocks(persistence.Blocks);
        PublishAccountingTelemetry(persistence.Accounting);
    }

    private async Task<ShareBatchPersistenceResult> PersistSharesBatchAsync(
        IDbConnection con, IDbTransaction tx, IList<Share> shares,
        CancellationToken ct = default,
        bool allowMissingPpsConfiguration = false, IReadOnlySet<string> recoveryFences = null,bool mergedAdmission=false,
        bool anchoredRefusedRelay=false)
    {
        var blocks = new List<(string PoolId, Block Block)>();
        var accounting = new List<ShareAccountingTelemetryEvent>();

        // Block-only candidates are sent through the share message pipeline so they can reuse
        // normal block persistence and notifications without creating a duplicate standalone
        // share row or distorting hashrate, effort, and share statistics.
        var ordinary = new List<Persistence.Model.Share>();
        var accounted = new List<ShareAccountingBatch>();
        var recordedBeam = new HashSet<Share>();
        Task<bool> Insert(Block block) => recoveryFences?.Contains(block.PoolId) == true
            ? blockRepo.InsertFencedRecoveryBlockAsync(con,tx,block,ct) : blockRepo.InsertAsync(con,tx,block,ct);

        // Verify the destination before any write, including the early Beam receipt
        // and block-only paths. A destination failure is not malformed miner evidence.
        if(!allowMissingPpsConfiguration && shares.Any(DisputedLiveRoute))
            throw new InvalidDataException("Share does not match the commissioned merged relay route");
        if(cf is Persistence.Postgres.PgConnectionFactory financial)
        {
            var scope = shares.Any(ShareAccounting.HasPpsLiability) ? WalletLedger.Scope.Pps :
                shares.Any(s => !s.BlockOnly && !string.IsNullOrEmpty(s.AccountingId)) ? WalletLedger.Scope.AccountedIntake :
                WalletLedger.Scope.Intake;
            if(financial.RequiresWalletBinding)
            {
                await financial.PinWalletLedgerAsync(con, tx, ct, scope);
                if(clusterConfig.ShareRelay!=null && (mergedAdmission || shares.Any(s=>RequiresMergedApproval(s,false))))
                    financial.ApprovedRelayOrigin(clusterConfig.Persistence?.Postgres?.MergedMiningLedger);
            }
            foreach(var origin in shares.Where(s=>s.IsRelayed && s.RelayLedger!=null).Select(s=>s.RelayLedger).Distinct())
                await WalletLedger.PinMergedApprovalAsync(con,tx,origin,scope,ct);
            if(!financial.RequiresWalletBinding && (mergedAdmission || shares.Any(s => RequiresMergedApproval(s, allowMissingPpsConfiguration))))
                await WalletLedger.PinMergedApprovalAsync(con,tx,clusterConfig.Persistence?.Postgres?.MergedMiningLedger,scope,ct);
        }

        var routesToPin=new HashSet<MergedRouteContract>();
        foreach(var pair in shares.Select(s=>s.PoolId).Distinct().SelectMany(id=>soloPairs[id])
            .Distinct().OrderBy(p=>p.Parent,StringComparer.Ordinal))
            await MergedRouteContract.VerifySoloAsync(con,tx,pair.Parent,pair.Auxiliary,ct);
        foreach(var share in shares)
        {
            // Offline import deliberately strips live pair settings. The recorded
            // SOLO outcome still belongs to this pool, never to a later commission.
            if(allowMissingPpsConfiguration && share.SoloMergedOutcome && IsPlainMergedOutcome(share))
                await MergedRouteContract.VerifySoloAsync(con,tx,share.PoolId,share.PoolId,ct);
            var route=share.RouteContract ?? (allowMissingPpsConfiguration ? null : mergedRoutes.For(share));
            if(route==null && allowMissingPpsConfiguration && (share.RefusedRelayReceipt || anchoredRefusedRelay))
                route=await MergedRouteContract.HistoricalAsync(con,tx,share,ct);
            if(route==null) continue;
            if(!route.Matches(share) || (!allowMissingPpsConfiguration && route!=mergedRoutes.For(share)))
                throw new LedgerVerificationException("Merged receipt does not match the authorized payout route");
            routesToPin.Add(route);
        }
        foreach(var route in routesToPin.OrderBy(r=>r.Parent,StringComparer.Ordinal))
            await route.PinAsync(con,tx,ct);

        foreach(var envelope in shares.Where(x => !x.BlockOnly))
        {
            var projections = ShareAccounting.ValidateAndFlatten(envelope, pools);
            if(envelope.IsBlockCandidate && !envelope.BlockRecordEmitted &&
                pools.TryGetValue(envelope.PoolId, out var owner) && owner.Template is BeamCoinTemplate &&
                Stratum.ProofHex.IsExact(envelope.BlockHash, Blockchain.Beam.BeamConstants.SolutionSize + Blockchain.Beam.BeamConstants.NonceSize) &&
                envelope.TransactionConfirmationData == envelope.BlockHeight.ToString(CultureInfo.InvariantCulture))
            {
                var candidate = mapper.Map<Block>(envelope);
                candidate.Status = BlockStatus.Pending;
                candidate.Type = Blockchain.Beam.BeamConstants.UncertainBlockType;
                candidate.TransactionConfirmationData = Blockchain.Beam.BeamDeferredCredit.Accepted(envelope.BlockHash,envelope.Difficulty);
                recordedBeam.Add(envelope);
                if(!await Insert(candidate)) continue;
                if(!string.IsNullOrEmpty(envelope.AccountingId))
                    throw new InvalidDataException("A Beam proof receipt cannot carry a second accounting identity");
                var postWeight=!await blockRepo.IsBeamProofDisputedAsync(con,tx,candidate);
                await blockRepo.RecordBeamOrdinaryCreditAsync(con,tx,candidate,envelope.Difficulty,postWeight);
                if(!postWeight) continue;
                var weight = mapper.Map<Persistence.Model.Share>(projections.Single()) with {
                    BeamProof = Blockchain.Beam.BeamDeferredCredit.ProofKey(candidate.BlockHeight,candidate.Hash) };
                await shareRepo.BatchInsertAsync(con,tx,new[]{weight},ct);
                continue;
            }
            if(string.IsNullOrEmpty(envelope.AccountingId))
            {
                ordinary.AddRange(projections.Select(
                    mapper.Map<Persistence.Model.Share>));
                continue;
            }

            var mapped = projections.Select(ShareAccounting.ToPersistenceShare)
                .ToArray();
            var credits = projections
                .Select(x => ShareAccounting.CreatePpsCredit(pools[x.PoolId], x,
                    allowMissingPpsConfiguration))
                .Where(x => x != null)
                .ToArray();
            var accountingId = ShareAccounting.ParseCanonicalId(
                envelope.AccountingId);
            accounted.Add(new ShareAccountingBatch
            {
                AccountingId = accountingId,
                PayloadHash = ShareAccounting.ComputePayloadHash(accountingId,
                    mapped, credits),
                Shares = mapped,
                PpsCredits = credits,
                Created = envelope.Created,
                NewReceiptNotBefore = clock.Now.AddDays(-(
                    clusterConfig.PaymentProcessing?
                        .ShareAccountingRetentionDays ?? 30)),
            });
        }

        if(ordinary.Count > 0)
            await shareRepo.BatchInsertAsync(con, tx, ordinary, ct);

        var outcomes = accounted.Count switch
        {
            0 => Array.Empty<ShareAccountingInsertResult>(),
            1 => new[]
            {
                await shareRepo.InsertAccountingBatchAsync(con, tx,
                    accounted[0], ct),
            },
            _ => await shareRepo.InsertAccountingBatchesAsync(con, tx,
                accounted, ct),
        };

        for(var index = 0; index < accounted.Count; index++)
        {
            var batch = accounted[index];
            var outcome = outcomes[index];
            accounting.Add(new ShareAccountingTelemetryEvent(
                batch.AccountingId,
                outcome,
                batch.Shares.Select(x => new ShareAccountingProjectionTelemetry(
                    x.PoolId, (ShareAccountingRole) x.AccountingRole.Value))
                    .ToArray(),
                batch.PpsCredits.Select(x => new ShareAccountingPpsTelemetry(
                    x.PoolId, x.CalculatedAmount, x.ArithmeticVersion)).ToArray()));
        }

        // Insert blocks
        foreach(var share in shares)
        {
            if(!share.IsBlockCandidate || share.BlockRecordEmitted || recordedBeam.Contains(share))
                continue;

            var blockEntity = mapper.Map<Block>(share);
            blockEntity.Status = BlockStatus.Pending;
            blockEntity.MergedSoloEntitlement=IsPlainMergedOutcome(share) &&
                (allowMissingPpsConfiguration ? share.SoloMergedOutcome : soloPairs.Contains(share.PoolId));
            bool inserted;
            try
            {
                inserted = await Insert(blockEntity);
            }
            catch(InvalidDataException) when(blockEntity.Type == BitcoinDirectCoinbaseSettlement.BlockType)
            {
                logger.Error("Direct coinbase evidence invalid or conflicting; preserve the journal and reconcile the original block before retrying");
                throw;
            }

            if(!inserted)
                continue;

            if((IsUncertainBlockType(blockEntity.Type) && blockEntity.Status != BlockStatus.Quarantined) ||
               BitcoinDirectSubmission.RequiresReplay(
                   blockEntity.DirectSubmissionState))
                continue;

            blocks.Add((share.PoolId, blockEntity));
        }

        return new ShareBatchPersistenceResult(blocks, accounting);
    }

    private void PublishAccountingTelemetry(
        IReadOnlyList<ShareAccountingTelemetryEvent> events)
    {
        foreach(var evt in events)
        {
            messageBus.SendMessage(evt);

            var pools = string.Join(",", evt.Projections
                .Select(x => x.PoolId)
                .OrderBy(x => x, StringComparer.Ordinal));
            if(evt.Outcome == ShareAccountingInsertResult.AlreadyCommitted)
                logger.Info(() =>
                    $"Suppressed replay of share-accounting group {evt.AccountingId:N} for pools {pools}");
            else
                logger.Debug(() =>
                    $"Committed share-accounting group {evt.AccountingId:N} for pools {pools}");
        }
    }

    private sealed record ShareBatchPersistenceResult(
        List<(string PoolId, Block Block)> Blocks,
        List<ShareAccountingTelemetryEvent> Accounting);

    private void NotifyPersistedBlocks(
        IEnumerable<(string PoolId, Block Block)> insertedBlocks)
    {
        foreach(var (poolId, block) in insertedBlocks)
        {
            try
            {
                if(block.IsMergedReward && block.Status == BlockStatus.Quarantined)
                {
                    messageBus.SendMessage(new AdminNotification("Merged reward evidence conflicts",
                        $"Pool {poolId}, row {block.Id}, height {block.BlockHeight}: accepted and orphan/rejection evidence disagree. Keep the financial hold and reconcile chain proof and intervening allocations.",
                        AdminNotificationImportance.FinancialOrSecurity,poolId));
                    continue;
                }
                if(pools.TryGetValue(poolId, out var poolConfig) &&
                    poolConfig.Template != null)
                    messageBus.NotifyBlockFound(poolId, block, poolConfig.Template);
                else if(poolConfig != null)
                    logger.Warn(() =>
                        $"Block-found notification skipped for pool {poolId} because its coin template is unavailable");
                else
                    logger.Warn(()=> $"Block found for unknown pool {poolId}");
            }

            catch(Exception ex)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ShareRecorder.NotifyPersistedBlocks", failure: ex);
            }
        }
    }

    internal static bool IsUncertainBlockType(string type)
    {
        return !string.IsNullOrEmpty(type) && UncertainBlockTypes.Contains(type);
    }

    private static void OnPolicyRetry(Exception ex, TimeSpan timeSpan, int retry, object context)
    {
        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "ShareRecorder.OnPolicyRetry", failure: ex);
    }

    private Task OnPolicyFallbackAsync(Exception ex, Context context)
    {
        context[PolicyContextKeyDatabaseError] = ex;
        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "ShareRecorder.OnPolicyFallbackAsync", failure: ex);
        return Task.CompletedTask;
    }

    private static Task OnBrokenCircuitFallbackAsync(Exception ex,
        Context context)
    {
        context[PolicyContextKeyDatabaseError] = ex;
        return Task.CompletedTask;
    }

    private async Task OnExecutePolicyFallbackAsync(Context context, CancellationToken ct)
    {
        var shares = (IList<Share>) context[PolicyContextKeyShares];
        var databaseError = context.TryGetValue(
            PolicyContextKeyDatabaseError, out var value)
            ? value as Exception
            : null;

        await ExecuteRecoveryFallbackAsync(shares, databaseError);
    }

    private async Task ExecuteRecoveryFallbackAsync(IList<Share> shares,
        Exception databaseError)
    {
        ArgumentNullException.ThrowIfNull(shares);
        foreach(var share in shares)
            ValidateLiveJournalEvidence(share);

        try
        {
            await WriteRecoveryJournalAsync(shares);
            NotifyAdminOnPolicyFallbackSafely();
        }

        catch(Exception ex)
        {
            await recoveryFailureHandler.StopClusterAsync(shares.ToArray(),
                recoveryFilename, databaseError, ex);

            var causes = databaseError != null
                ? new[] { databaseError, ex }
                : new[] { ex };
            var failure = new IOException(
                "Unable to durably persist shares to PostgreSQL or the recovery journal",
                new AggregateException(causes));

            throw failure;
        }
    }

    private bool DisputedLiveRoute(Share s) =>
        (s.IsRelayed && s.RelayLedger!=null || pooledMergedSides.Contains(s.PairedShare?.PoolId) || pooledMergedSides.Contains(s.PoolId) &&
         (s.AccountingId!=null || s.BlockType is "merged-parent" or "merged-parent-uncertain" or "auxpow" or "auxpow-claim")) &&
        !mergedRoutes.Accepts(s);

    internal static bool IsRelayShard(string path)
    {
        var name=Path.GetFileName(path);
        return name.Length>=71 && name[^71..^64].Equals(".relay-",StringComparison.OrdinalIgnoreCase) &&
            Stratum.ProofHex.IsExact(name[^64..],64);
    }

    internal static string RelayEndpointId(string endpoint) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
    internal static string RelayInbox(string localPath,string endpoint) =>
        Path.GetFullPath(localPath)+".relay-inbox-"+RelayEndpointId(endpoint);

    internal static string RefusedRelayJournalPath(string localPath,string endpoint,string origin,bool disputed=false) =>
        Stratum.ProofHex.IsExact(origin,64) ? Path.Combine(RelayInbox(localPath,endpoint),
            (disputed?"route-held":"receipts")+".relay-"+origin.ToLowerInvariant()) :
        throw new InvalidDataException("Invalid relay journal origin");

    private readonly SemaphoreSlim refusedWriteGate=new(1,1);
    // At most one tail per occupied slot. Restart cold-validates each occupied slot once.
    private readonly Dictionary<string,Dictionary<string,RecoveryJournalWriteState>> refusedTails=new(StringComparer.Ordinal);
    internal bool RelayPaused(string endpoint) => File.Exists(Path.Combine(RelayInbox(recoveryFilename,endpoint),"admission.paused"));

    internal async Task<(bool Stored,int Slots,long Bytes)> PreserveRefusedRelayAsync(ShareRelayEndpointConfig endpoint,IList<Share> batch)
    {
        var first=batch[0];
        var path=RefusedRelayJournalPath(recoveryFilename,endpoint.Url,first.RelayLedger,first.RelayRouteDisputed);
        foreach(var share in batch)
        {
            if(!share.IsRelayed || share.RelayLedger!=first.RelayLedger || share.RelayRouteDisputed!=first.RelayRouteDisputed ||
                share.RecoveryOriginLedger!="merged:"+share.RelayLedger)
                throw new InvalidDataException("Refused relay receipt lacks its original ledger stamp");
            share.RefusedRelayReceipt=true;
        }
        return await AppendRefusalAsync(endpoint, batch, path);
    }

    internal static string RewardConflictPath(string filename, string endpoint) =>
        Path.Combine(RelayInbox(filename, endpoint), "reward-held.relay-" + RelayEndpointId(endpoint));

    // One ready batch (at most 16 frames), not an importable journal. Keep the
    // complete batch across a crash between local fsync and remote confirmation.
    internal void StageRelayDisputes(IEnumerable<Share> receipts)
    {
        var path = ShareRecoveryFatalState.PendingRelayPath(recoveryFilename);
        using var file = RecoveryJournalPathSafety.OpenRegularFileNoFollow(path, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, FileOptions.WriteThrough, "Pending relay evidence");
        file.Write(BuildRecoveryJournalPayload(receipts, true, 1, EmptyFrameDigest).Bytes);
        file.Flush(true);
        ShareRecoveryFatalState.SyncDirectoryWhereSupported(Path.GetDirectoryName(path)!);
    }

    internal void CompleteRelayDisputes()
    {
        var path = ShareRecoveryFatalState.PendingRelayPath(recoveryFilename);
        File.Delete(path);
        ShareRecoveryFatalState.SyncDirectoryWhereSupported(Path.GetDirectoryName(path)!);
    }

    internal Task HoldRewardAsync(Share first, string origin, CancellationToken ct) =>
        cf.RunTx(async (con, tx) =>
        {
            await con.ExecuteAsync(new CommandDefinition(
                "SET LOCAL lock_timeout='3s'; SET LOCAL statement_timeout='5s'", transaction:tx, cancellationToken:ct));
            if(cf is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding: true } financial)
                await financial.PinWalletLedgerAsync(con, tx, ct, WalletLedger.Scope.Intake);
            await BlockRepository.HoldRelayRewardAsync(con, tx, first, origin, ct);
        }, ct:ct, classifyCommitOutcome:true, resourceCleanupTimeout:TimeSpan.FromSeconds(2));

    internal Task FailRefusalsAsync(IReadOnlyCollection<Share> outstanding, string url, Share first, Exception holds, Exception storage) =>
        recoveryFailureHandler.StopClusterAsync(outstanding, first.RelayLedger == null
            ? RewardConflictPath(recoveryFilename, url)
            : RefusedRelayJournalPath(recoveryFilename, url, first.RelayLedger, first.RelayRouteDisputed), holds, storage);

    internal async Task PreserveRewardConflictAsync(ShareRelayEndpointConfig endpoint, IList<Share> batch)
    {
        var path = RewardConflictPath(recoveryFilename, endpoint.Url);
        var origin = RelayEndpointId(endpoint.Url);
        if(!ShareRelaySecurity.HasKey(endpoint.SharedEncryptionKey) ||
            batch.Any(s => !s.IsRelayed || !s.RefusedRelayReceipt || !s.RelayRouteDisputed ||
                !s.IsBlockCandidate || s.RelayLedger != null || s.RecoveryOriginLedger != null ||
                s.RecoveryRelayEndpoint != origin))
            throw new InvalidDataException("Invalid ordinary relay quarantine envelope");

        if(!(await AppendRefusalAsync(endpoint, batch, path)).Stored)
            throw new LedgerVerificationException("Relay reward dispute inbox full: stop all writers and reconcile the inbox and ledger");
    }

    private async Task<(bool Stored,int Slots,long Bytes)> AppendRefusalAsync(ShareRelayEndpointConfig endpoint,
        IList<Share> batch, string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        await refusedWriteGate.WaitAsync();
        try
        {
            if(!Directory.Exists(dir))
            {
                if(OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
                else Directory.CreateDirectory(dir,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                ShareRecoveryFatalState.SyncDirectoryWhereSupported(Path.GetDirectoryName(dir)!);
            }
            if(File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Refused relay inbox must be a physical directory");
            using var ownership=new ShareRecoveryPathOwnership(path);
            // Count durable slots (including retired archives), not attacker-controlled keys in a process-wide cache.
            int slots=0;
            long bytes=0;
            foreach(var file in new DirectoryInfo(dir).EnumerateFiles())
            {
                if(file.Name.EndsWith(".owner.lock",StringComparison.Ordinal)) slots++;
                bytes=checked(bytes+file.Length);
            }
            var needed=BuildRecoveryJournalPayload(batch,true,long.MaxValue,EmptyFrameDigest).Bytes.Length;
            if(RelayPaused(endpoint.Url) || !File.Exists(ownership.OwnershipFilename) && slots>=endpoint.RecoveryMaxOrigins ||
                bytes+needed>(long)endpoint.RecoveryMaxMiB*1024*1024)
            {
                var marker=Path.Combine(dir,"admission.paused");
                if(!File.Exists(marker))
                {
                    using var paused=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
                    paused.Flush(true);
                    ShareRecoveryFatalState.SyncDirectoryWhereSupported(dir);
                }
                return (false,slots,bytes);
            }
            var stateDir=ShareRecoveryFatalState.ResolveStateDirectory(clusterConfig);
            var terminal=new ShareRecoveryTerminalState(path,stateDir);
            if(!refusedTails.TryGetValue(endpoint.Url,out var cache)) refusedTails[endpoint.Url]=cache=new(StringComparer.Ordinal);
            if(!cache.TryGetValue(path,out var hot))
            {
                if(cache.Count>=endpoint.RecoveryMaxOrigins) cache.Remove(cache.Keys.First());
                cache[path]=hot=new RecoveryJournalWriteState();
            }
            await AppendJournalBatchAsync(batch,path,ownership,new ShareRecoveryImportState(path,stateDir),terminal,
                hot,terminal.Write,acquire:true);
            return (true,slots,bytes);
        }
        finally { refusedWriteGate.Release(); }
    }

    internal async Task WriteRecoveryJournalAsync(IList<Share> shares)
    {
        // Register the exact recovery evidence before acknowledging a local
        // spool to a remote financial writer. Keep the payload in PostgreSQL
        // as well: a crash between this commit and fsync must be recoverable.
        Exception fenceError = null;
        var financial = shares.Where(IsBeamEnvelope).OrderBy(s => s.PoolId,StringComparer.Ordinal).ToArray();
        if(financial.Length != 0)
        {
            try
            {
                await beamDatabase.RunTx(async (con,tx) =>
                {
                    // Reserve the entire key set before the first receipt, in the same
                    // PostgreSQL advisory-key order used by concurrent recovery.
                    if(financial[0].PoolId != financial[^1].PoolId) // already ordered by pool ID
                    {
                        var poolIds = financial.Select(s=>s.PoolId).Distinct(StringComparer.Ordinal).ToArray();
                        await blockRepo.LockRecoveryIntakeAsync(con,tx,poolIds,true);
                    }
                    foreach(var s in financial)
                    {
                        if(s.RecoveryOriginLedger==null && !s.BeamJournalOutcome.HasValue && con is Npgsql.NpgsqlConnection)
                            s.RecoveryOriginLedger=await CaptureBeamOriginAsync(con,tx);
                        var record = JsonConvert.SerializeObject(s,jsonSerializerSettings);
                        ValidateRecoveryRecordLength(s,record,"Beam recovery inbox");
                        await FenceRecordAsync(con,tx,s,record,RecordDigest(record));
                    }
                });
            }
            catch(Exception ex) { fenceError = ex; }
        }
        await AppendJournalBatchAsync(shares);
        if(fenceError != null)
            throw new IOException("Beam recovery file retained but its database hold was not confirmed; stop and reconcile before resuming payments",fenceError);
    }

    private bool IsBeamEnvelope(Share share) => share.BeamOriginReceipt ||
        (share.PoolId != null && pools.TryGetValue(share.PoolId,out var owner) && owner.Template is BeamCoinTemplate);

    private static string RecordDigest(string line) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)));

    private static bool ValidBeamOutcomeMarker(Share s) => s.BlockOnly
        ? s.BlockType == Blockchain.Beam.BeamConstants.UncertainBlockType &&
          s.TransactionConfirmationData == Blockchain.Beam.BeamDeferredCredit.Encode(s.Difficulty)
        : s.TransactionConfirmationData == s.BlockHeight.ToString(CultureInfo.InvariantCulture);

    private Block BeamOutcomeClaim(Share s)
    {
        var claim=mapper.Map<Block>(s);
        if(!s.BlockOnly)
        {
            claim.TransactionConfirmationData=Blockchain.Beam.BeamDeferredCredit.Accepted(s.BlockHash,s.Difficulty);
            claim.BeamReceiptWeight=s.Difficulty;
        }
        return claim;
    }

    private Task FenceRecordAsync(IDbConnection con,IDbTransaction tx,Share s,string record,string receipt)
    {
        var claim = s.IsBlockCandidate && Stratum.ProofHex.IsExact(s.BlockHash,
            Blockchain.Beam.BeamConstants.SolutionSize + Blockchain.Beam.BeamConstants.NonceSize) ? mapper.Map<Block>(s) : null;
        if(claim != null && !s.BlockOnly)
            claim.TransactionConfirmationData = Blockchain.Beam.BeamDeferredCredit.Accepted(s.BlockHash,s.Difficulty);
        return blockRepo.FenceBeamJournalAsync(con,tx,s.PoolId,receipt,record,claim);
    }

    private void AdmitBeamOrigin(Share share)
    {
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BeamOrdinaryLane startLane = null;
        lock(deferredFailStopGate)
        {
            beamLanes.TryGetValue(share.PoolId,out var lane);
            var candidates = beamCandidates.GetValueOrDefault(share.PoolId);
            if(IsBlockCandidateShutdown || (share.IsBlockCandidate ? candidates >= BeamCandidateCapacity :
                lane?.Outstanding >= BeamOrdinaryCapacity))
            {
                // Refuse only this producer. Throwing out of an Rx observer
                // could terminate the recorder subscription for other pools.
                share.ReleaseUnadmittedBeamProof?.Invoke();
                share.SetPersistenceAdmission(Task.FromException(new Blockchain.Beam.BeamAdmissionRefusedException()));
                return;
            }
            beamIntake.Add(completion.Task);
            share.SetPersistenceAdmission(completion.Task);
            if(share.IsBlockCandidate) beamCandidates[share.PoolId] = candidates+1;
            else
            {
                if(lane == null) beamLanes.Add(share.PoolId,startLane=lane=new());
                lane.Queue.Enqueue((share,completion));
                lane.Outstanding++;
            }
        }
        if(!share.IsBlockCandidate)
        {
            if(startLane != null) _ = DrainBeamLaneAsync(share.PoolId,startLane);
            return;
        }
        if(share.IsBlockCandidate)
            share.RecordBeamOutcome = async accepted =>
            {
                var claim = BeamOutcomeClaim(share);
                var digest = RecordDigest(JsonConvert.SerializeObject(share,jsonSerializerSettings));
                bool changed;
                try
                {
                    if(!accepted.HasValue)
                    {
                        await beamDatabase.RunTx(async (c,t) => {
                            await VerifyBeamOriginAsync(c,t,share);
                            await blockRepo.RecordUnknownBeamOutcomeAsync(c,t,claim,digest);
                        },
                            classifyCommitOutcome:true);
                        return;
                    }
                    changed = await beamDatabase.RunTx(async (c,t) => {
                        await VerifyBeamOriginAsync(c,t,share);
                        return await blockRepo.RecordBeamOutcomeAsync(c,t,claim,digest,accepted.Value);
                    },classifyCommitOutcome:true);
                }
                catch(Exception ex) when(IsRetryablePersistenceException(ex) || ex is LedgerVerificationException ||
                    ex is Persistence.Postgres.PayoutEndpointMismatchException ||
                    ex is TransactionCommitOutcomeUncertainException or TransactionCommittedCleanupException)
                {
                    // An indeterminate reply has no definitive local result. Its
                    // existing inbox hold can be reconciled after the origin stops.
                    if(!accepted.HasValue) return;
                    var result = share.SnapshotForBeamReceipt();
                    result.BeamJournalOutcome = accepted;
                    await AppendJournalBatchAsync(new[]{result});
                    NotifyAdminOnPolicyFallbackSafely();
                    return;
                }
                if(changed && accepted == true && !share.BlockOnly)
                {
                    claim.Type=null;
                    NotifyPersistedBlocks(new[]{(share.PoolId,claim)});
                }
            };
        _ = PersistBeamOriginAsync(share,completion);
    }

    private async Task DrainBeamLaneAsync(string poolId, BeamOrdinaryLane lane)
    {
        await Task.Yield();
        while(true)
        {
            (Share Share, TaskCompletionSource Receipt)[] batch;
            lock(deferredFailStopGate)
            {
                if(lane.Queue.Count == 0) { beamLanes.Remove(poolId); return; }
                batch = new (Share, TaskCompletionSource)[Math.Min(lane.Queue.Count,BeamBatchSize)];
                for(var i=0;i<batch.Length;i++) batch[i]=lane.Queue.Dequeue();
            }
            try
            {
                var rows=batch.Select(x=>x.Share).ToArray();
                await RunBeamAdmissionAsync(() => beamDatabase.RunTx(async (c,t) =>
                {
                    if(rows.Any(s=>s.BeamIntakeOrigin!=null))
                    {
                        var current=await CaptureBeamOriginAsync(c,t);
                        foreach(var s in rows) RequireBeamIntakeOrigin(s.BeamIntakeOrigin,current);
                    }
                    // Lock only affected windows; never queue these rows behind an entire payout scan.
                    foreach(var g in rows.GroupBy(s=>s.BlockHeight).OrderBy(g=>g.Key))
                        await blockRepo.FenceBeamShareBatchAsync(c,t,new Block {PoolId=poolId,
                            BlockHeight=checked((ulong)g.Key),Created=g.Min(s=>s.Created)});
                    await PersistSharesBatchAsync(c,t,rows);
                },classifyCommitOutcome:true));
                foreach(var item in batch) item.Receipt.TrySetResult();
            }
            catch(Exception ex)
            {
                foreach(var item in batch)
                {
                    if(ex is Blockchain.Beam.BeamAdmissionRefusedException) item.Share.ReleaseUnadmittedBeamProof?.Invoke();
                    item.Receipt.TrySetException(ex);
                }
            }
            finally
            {
                lock(deferredFailStopGate)
                {
                    lane.Outstanding-=batch.Length;
                    foreach(var item in batch) beamIntake.Remove(item.Receipt.Task);
                }
            }
        }
    }

    private Task<string> CaptureBeamOriginAsync(IDbConnection con,IDbTransaction tx) =>
        CaptureBeamOriginAsync(beamDatabase,shareRepo,con,tx,default);

    internal static async Task<string> CaptureBeamOriginAsync(IConnectionFactory database,IShareRepository shares,
        IDbConnection con,IDbTransaction tx,CancellationToken ct)
    {
        try
        {
            await BlockRepository.CheckVisibleBeamStorageAsync(con,tx);
            var root=await shares.GetRecoveryLedgerAsync(con,true,ct);
            if(database is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding:true } financial)
                await financial.PinWalletLedgerAsync(con,tx,ct,WalletLedger.Scope.Intake);
            await shares.PinRecoveryLedgerAsync(con,tx,ct,root);
            return RecoveryJournalOrigins.Stamp(root,'b',await WalletLedger.BeamReservationRelationsAsync(con,tx,offline:false));
        }
        catch(InvalidDataException ex)
        {
            throw new LedgerVerificationException("Cannot verify the Beam intake ledger",ex);
        }
    }

    internal static void RequireBeamIntakeOrigin(string approved,string actual)
    {
        if(approved!=null && approved!=actual)
            throw new BeamIntakeLedgerChangedException();
    }

    private async Task VerifyBeamOriginAsync(IDbConnection con,IDbTransaction tx,Share share)
    {
        if(share.RecoveryOriginLedger!=null)
        {
            try
            {
                if(await CaptureBeamOriginAsync(con,tx)==share.RecoveryOriginLedger) return;
            }
            catch(InvalidDataException) { /* A missing manifest is not authority to redirect a receipt. */ }
            throw new LedgerVerificationException("Beam reservation belongs to a different recovery ledger");
        }
    }

    private async Task PersistBeamOriginAsync(Share share,TaskCompletionSource completion)
    {
        try
        {
            string receipt=null;
            // Until this independent commit, no sender or recovery journal
            // may acknowledge admission of a new source-side candidate.
            await RunBeamAdmissionAsync(() => beamDatabase.RunTx(async(c,t) => {
                if(c is Npgsql.NpgsqlConnection)
                    share.RecoveryOriginLedger=await CaptureBeamOriginAsync(c,t);
                RequireBeamIntakeOrigin(share.BeamIntakeOrigin,share.RecoveryOriginLedger);
                var record=JsonConvert.SerializeObject(share,jsonSerializerSettings);
                ValidateRecoveryRecordLength(share,record,"Beam submission inbox");
                receipt=RecordDigest(record);
                await FenceRecordAsync(c,t,share,record,receipt);
                await blockRepo.SetBeamOutcomePendingAsync(c,t,share.PoolId,receipt,true);
            },classifyCommitOutcome:true));
            try
            {
                var result=await beamDatabase.RunTx(async (c,t) =>
                {
                    await VerifyBeamOriginAsync(c,t,share);
                    var persisted=await PersistSharesBatchAsync(c,t,new[]{share});
                    if(!share.BlockOnly)
                        await blockRepo.MarkBeamCreditMaterializedAsync(c,t,BeamOutcomeClaim(share),receipt);
                    return persisted;
                },classifyCommitOutcome:true);
                NotifyPersistedBlocks(result.Blocks);
            }
            catch(Exception ex) when(IsRetryablePersistenceException(ex) || ex is LedgerVerificationException)
            {
                // The payout writer already sees the reservation even if the
                // database has since gone offline. Wait for fsync before send.
                await AppendJournalBatchAsync(new[]{share});
                NotifyAdminOnPolicyFallbackSafely();
            }
            completion.TrySetResult();
        }
        catch(Blockchain.Beam.BeamAdmissionRefusedException ex)
        {
            // The socket preparation deadline may already have expired. Release only this
            // request's reservation, never a later retry or an outcome-uncertain commit.
            share.ReleaseUnadmittedBeamProof?.Invoke();
            completion.TrySetException(ex);
        }
        catch(Exception ex) { completion.TrySetException(ex); }
        finally
        {
            lock(deferredFailStopGate)
            {
                if(--beamCandidates[share.PoolId]==0) beamCandidates.Remove(share.PoolId);
                beamIntake.Remove(completion.Task);
            }
        }
    }

    private static async Task RunBeamAdmissionAsync(Func<Task> commit)
    {
        try { await commit(); }
        catch(Exception ex) when(ex is not (TransactionCommitOutcomeUncertainException or TransactionCommittedCleanupException)
            && (IsRetryablePersistenceException(ex) || ex is LedgerVerificationException))
        {
            throw new Blockchain.Beam.BeamAdmissionRefusedException(ex is BeamIntakeLedgerChangedException);
        }
    }

    private Task AppendJournalBatchAsync(IList<Share> shares) =>
        AppendJournalBatchAsync(shares,recoveryFilename,recoveryPathOwnership,recoveryImportState,recoveryTerminalState,
            recoveryWriteState,RecoveryTerminalStateWrite,false);

    private async Task AppendJournalBatchAsync(IList<Share> shares,string recoveryFilename,IShareRecoveryPathOwnership recoveryPathOwnership,
        ShareRecoveryImportState recoveryImportState,ShareRecoveryTerminalState recoveryTerminalState,RecoveryJournalWriteState recoveryWriteState,
        Action<long,string> writeTerminal,bool acquire)
    {
        await recoveryWriteState.Gate.WaitAsync(CancellationToken.None);

        try
        {
            if(acquire) recoveryPathOwnership.Acquire();
            if(!recoveryPathOwnership.IsHeld)
                throw new InvalidOperationException(
                    $"Recovery journal ownership is not held for {recoveryFilename}");

            recoveryPathOwnership.EnsureJournalPathIsExclusive();
            RecoveryJournalPathValidatedCheckpoint();
            recoveryImportState.EnsureNoOutstandingImport();
            FileStream stream;

            try
            {
                // The no-follow writer handle is itself validated as a single-name regular file.
                // This closes the inspection/open substitution window as well as retaining the
                // exclusive active-file boundary.
                stream = recoveryPathOwnership.OpenRecoveryEntry(recoveryFilename,
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                    FileOptions.Asynchronous | FileOptions.WriteThrough,
                    "Recovery journal");
            }
            catch(FileNotFoundException)
            {
                if(recoveryWriteState.IsTrusted)
                    throw new InvalidDataException(
                        $"Recovery journal {recoveryFilename} disappeared after its append tail was validated. " +
                        "Preserve the surrounding storage for reconciliation; refusing to create a replacement.");

                recoveryTerminalState.EnsureJournalMayBeMissing();
                await CreateRecoveryJournalAsync(shares,recoveryFilename,recoveryPathOwnership,recoveryWriteState,writeTerminal);
                return;
            }

            await using(stream)
            {
                var identity = RecoveryJournalFileIdentity.Read(stream);
                RecoveryJournalTail tail;

                if(!recoveryWriteState.IsTrusted)
                {
                    EnsureRecoveryJournalNewlineBoundary(stream, recoveryFilename);
                    tail = ValidateRecoveryJournalDetailed(stream, recoveryFilename);
                    recoveryTerminalState.EnsureConsistent(tail.Sequence,
                        tail.FrameDigest, tail.IsChainedFormat);
                    Interlocked.Add(ref recoveryValidationBytesRead, stream.Length);
                    recoveryWriteState.Trust(identity, stream.Length, tail);
                }
                else
                {
                    recoveryWriteState.Verify(identity, stream.Length,
                        recoveryFilename);
                    EnsureRecoveryJournalNewlineBoundary(stream, recoveryFilename);
                    tail = recoveryWriteState.Tail;
                    if(acquire) recoveryTerminalState.EnsureConsistent(tail.Sequence,tail.FrameDigest,true);
                }

                var payload = BuildRecoveryJournalPayload(shares,
                    stream.Length == 0, tail.Sequence + 1,
                    tail.FrameDigest);
                var originalLength = stream.Length;
                await AppendRecoveryJournalAsync(stream, payload.Bytes,
                    RecoveryJournalFlush);

                try
                {
                    writeTerminal(payload.Sequence,
                        payload.FrameDigest);
                }
                catch(Exception anchorError)
                {
                    try
                    {
                        stream.SetLength(originalLength);
                        stream.Position = originalLength;
                        await RecoveryJournalFlush(stream);
                    }
                    catch(Exception rollbackError)
                    {
                        throw new IOException(
                            "Recovery-journal terminal-anchor commit failed and the appended frame could not be rolled back",
                            new AggregateException(anchorError, rollbackError));
                    }

                    ExceptionDispatchInfo.Capture(anchorError).Throw();
                }

                // A Linux identity may include metadata populated by the completed append.
                // Refresh it only after the frame is force-flushed and therefore trusted.
                recoveryWriteState.Advance(RecoveryJournalFileIdentity.Read(stream),
                    stream.Length,
                    new RecoveryJournalTail(payload.Sequence,
                        payload.FrameDigest, true));
            }
        }
        finally
        {
            try { if(acquire && recoveryPathOwnership.IsHeld) recoveryPathOwnership.Release(); }
            finally { recoveryWriteState.Gate.Release(); }
        }
    }

    private async Task CreateRecoveryJournalAsync(IList<Share> shares,string recoveryFilename,IShareRecoveryPathOwnership recoveryPathOwnership,
        RecoveryJournalWriteState recoveryWriteState,Action<long,string> writeTerminal)
    {
        var directory = Path.GetDirectoryName(recoveryFilename)!;
        var temporary = Path.Combine(directory,
            $".{Path.GetFileName(recoveryFilename)}.{Guid.NewGuid():N}.tmp");

        try
        {
            recoveryPathOwnership.EnsureJournalPathIsExclusive();
            await using(var stream = recoveryPathOwnership.OpenRecoveryEntry(
                temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None,
                FileOptions.Asynchronous | FileOptions.WriteThrough,
                "Recovery journal temporary"))
            {
                var payload = BuildRecoveryJournalPayload(shares, true,
                    1, EmptyFrameDigest);
                await AppendRecoveryJournalAsync(stream, payload.Bytes,
                    RecoveryJournalFlush);
            }

            // A force-flushed file is not a durable first creation until its directory entry is
            // atomically published and the containing directory is synchronised on Linux.
            recoveryPathOwnership.EnsureJournalPathIsExclusive();
            MoveRecoveryEntry(recoveryPathOwnership, temporary, recoveryFilename);
            SyncRecoveryDirectory(recoveryPathOwnership, directory);
            recoveryPathOwnership.EnsureJournalPathIsExclusive();

            await using var active = recoveryPathOwnership.OpenRecoveryEntry(
                recoveryFilename, FileMode.Open, FileAccess.ReadWrite,
                FileShare.None, FileOptions.WriteThrough, "Recovery journal");
            var identity = RecoveryJournalFileIdentity.Read(active);
            var tail = ValidateRecoveryJournalDetailed(active, recoveryFilename);
            writeTerminal(tail.Sequence, tail.FrameDigest);
            Interlocked.Add(ref recoveryValidationBytesRead, active.Length);
            recoveryWriteState.Trust(identity, active.Length, tail);
        }
        finally
        {
            try
            {
                recoveryPathOwnership.DeleteRecoveryEntry(temporary);
            }
            catch
            {
                // Preserve the original create, rename, or directory-sync exception. A stray
                // temporary file is not treated as the active recovery journal.
            }
        }
    }

    internal static void EnsureRecoveryJournalAppendBoundary(Stream stream,
        string filename)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if(!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException(
                "Recovery journal stream must be readable and seekable", nameof(stream));

        EnsureRecoveryJournalNewlineBoundary(stream, filename);
        ValidateRecoveryJournal(stream, filename);
    }

    internal static bool ValidateRecoveryJournal(Stream stream, string filename)
    {
        return ValidateRecoveryJournalDetailed(stream, filename).IsChainedFormat;
    }

    private static void EnsureRecoveryJournalNewlineBoundary(Stream stream,
        string filename)
    {
        if(stream.Length == 0)
            return;

        stream.Position = stream.Length - 1;

        if(stream.ReadByte() != '\n')
            throw new InvalidDataException(
                $"Recovery journal {filename} does not end at a newline boundary. " +
                "Preserve it for reconciliation; refusing to append to possibly truncated data.");
    }

    internal static RecoveryJournalTail ValidateRecoveryJournalDetailed(Stream stream,
        string filename)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if(!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException(
                "Recovery journal stream must be readable and seekable", nameof(stream));

        if(stream.Length == 0)
            return new RecoveryJournalTail(0, EmptyFrameDigest, true);

        stream.Position = 0;
        using var reader = new StreamReader(stream,
            new UTF8Encoding(false, true), leaveOpen: true);
        using var lines = new BoundedLineReader(reader,
            MaxRecoveryRecordLineLength, $"Recovery journal {filename}",
            " Preserve it for reconciliation.");

        try
        {
            var firstLine = lines.ReadLine();

            if(firstLine == null)
                throw new InvalidDataException(
                    $"Recovery journal {filename} contains no complete record or header");

            if(string.Equals(firstLine, RecoveryJournalMagic,
                   StringComparison.Ordinal))
            {
                ValidateRecoveryHeader(lines, filename, null);
                return ValidateRecoveryV2Frames(lines, filename,
                    lines.ReadLine(), EmptyFrameDigest, requireBatch: true);
            }

            using var legacyHash = IncrementalHash.CreateHash(
                HashAlgorithmName.SHA256);
            var isV1Journal = string.Equals(firstLine,
                RecoveryJournalMagicV1, StringComparison.Ordinal);

            if(isV1Journal)
            {
                AppendNormalizedLine(legacyHash, firstLine);
                ValidateRecoveryHeader(lines, filename, legacyHash);
                firstLine = lines.ReadLine();
            }

            return ValidateLegacyAndChainedFrames(lines, filename,
                firstLine, legacyHash, allowUnframedPrefix: !isV1Journal,
                requireV1Batch: isV1Journal);
        }
        catch(DecoderFallbackException ex)
        {
            throw new InvalidDataException(
                $"Recovery journal {filename} contains invalid UTF-8", ex);
        }
    }

    private static void ValidateRecoveryHeader(BoundedLineReader lines,
        string filename, IncrementalHash legacyHash)
    {
        var expectedHeader = new[]
        {
            "# The existence of this file means shares could not be committed to the database.",
            "# You should stop the pool cluster and run the following command:",
            "# miningcore -c <path-to-config> -rs <path-to-this-file>",
            string.Empty,
        };

        foreach(var expectedLine in expectedHeader)
        {
            var actualLine = lines.ReadLine();

            if(!string.Equals(actualLine, expectedLine,
                   StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Recovery journal {filename} contains an incomplete or unexpected " +
                    "versioned header. Preserve it for reconciliation.");

            if(legacyHash != null)
                AppendNormalizedLine(legacyHash, actualLine);
        }
    }

    private static RecoveryJournalTail ValidateLegacyAndChainedFrames(
        BoundedLineReader lines, string filename, string firstLine,
        IncrementalHash legacyHash, bool allowUnframedPrefix,
        bool requireV1Batch)
    {
        var sawV1Batch = false;
        var line = firstLine;

        while(line != null)
        {
            if(line.StartsWith(RecoveryBatchV2StartPrefix,
                   StringComparison.Ordinal))
            {
                var legacyDigest = Convert.ToHexString(
                    legacyHash.GetHashAndReset());
                return ValidateRecoveryV2Frames(lines, filename, line,
                    legacyDigest, requireBatch: true);
            }

            AppendNormalizedLine(legacyHash, line);

            if(line.StartsWith(RecoveryBatchV1StartPrefix,
                   StringComparison.Ordinal))
            {
                sawV1Batch = true;
                ValidateRecoveryV1Frame(lines, filename, line, legacyHash);
            }
            else if(IsRecoveryFrameMarker(line) ||
                    !allowUnframedPrefix || sawV1Batch)
            {
                throw new InvalidDataException(
                    $"Recovery journal {filename} contains unexpected content outside a " +
                    "framed batch. Preserve it for reconciliation.");
            }

            line = lines.ReadLine();
        }

        if(requireV1Batch && !sawV1Batch)
            throw new InvalidDataException(
                $"Recovery journal {filename} identifies the versioned v1 format but " +
                "contains no complete framed batch. Preserve it for reconciliation.");

        return new RecoveryJournalTail(0,
            Convert.ToHexString(legacyHash.GetHashAndReset()), false);
    }

    private static void ValidateRecoveryV1Frame(BoundedLineReader lines,
        string filename, string startLine, IncrementalHash legacyHash)
    {
        var startMetadata = ParseRecoveryV1Metadata(startLine,
            RecoveryBatchV1StartPrefix, filename);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var count = 0;

        while(true)
        {
            var line = lines.ReadLine();

            if(line == null)
                throw new InvalidDataException(
                    $"Recovery journal {filename} contains an incomplete framed batch (v1). " +
                    "Preserve it for reconciliation.");

            AppendNormalizedLine(legacyHash, line);

            if(line.StartsWith(RecoveryBatchV1StartPrefix,
                   StringComparison.Ordinal) ||
               line.StartsWith(RecoveryBatchV2StartPrefix,
                   StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Recovery journal {filename} contains a nested framed batch. " +
                    "Preserve it for reconciliation.");

            if(line.StartsWith(RecoveryBatchV1EndPrefix,
                   StringComparison.Ordinal))
            {
                var endMetadata = ParseRecoveryV1Metadata(line,
                    RecoveryBatchV1EndPrefix, filename);
                var actualHash = Convert.ToHexString(hash.GetHashAndReset());

                if(startMetadata != endMetadata || count != startMetadata.Count ||
                   !string.Equals(actualHash, startMetadata.Hash,
                       StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"Recovery journal {filename} has a v1 frame whose record count " +
                        "or hash does not match its durable metadata. Preserve it for reconciliation.");

                return;
            }

            ValidateRecoveryRecordLine(line, filename);
            AppendNormalizedLine(hash, line);
            count++;
        }
    }

    private static RecoveryJournalTail ValidateRecoveryV2Frames(
        BoundedLineReader lines, string filename, string firstLine,
        string expectedPrevious, bool requireBatch)
    {
        var expectedSequence = 1L;
        var sawBatch = false;
        var line = firstLine;

        while(line != null)
        {
            if(!line.StartsWith(RecoveryBatchV2StartPrefix,
                   StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Recovery journal {filename} contains unexpected content outside a " +
                    "chained frame. Preserve it for reconciliation.");

            sawBatch = true;
            var startMetadata = ParseRecoveryV2Metadata(line,
                RecoveryBatchV2StartPrefix, filename);

            if(startMetadata.Sequence != expectedSequence ||
               !string.Equals(startMetadata.Previous, expectedPrevious,
                   StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Recovery journal {filename} contains a missing, duplicate, or reordered " +
                    $"chained frame at sequence {startMetadata.Sequence}. Preserve it for reconciliation.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var count = 0;

            while(true)
            {
                line = lines.ReadLine();

                if(line == null)
                    throw new InvalidDataException(
                        $"Recovery journal {filename} contains an incomplete chained frame. " +
                        "Preserve it for reconciliation.");

                if(line.StartsWith(RecoveryBatchV1StartPrefix,
                       StringComparison.Ordinal) ||
                   line.StartsWith(RecoveryBatchV2StartPrefix,
                       StringComparison.Ordinal))
                    throw new InvalidDataException(
                        $"Recovery journal {filename} contains a nested framed batch. " +
                        "Preserve it for reconciliation.");

                if(line.StartsWith(RecoveryBatchV2EndPrefix,
                       StringComparison.Ordinal))
                {
                    var endMetadata = ParseRecoveryV2Metadata(line,
                        RecoveryBatchV2EndPrefix, filename);
                    var actualHash = Convert.ToHexString(hash.GetHashAndReset());
                    var actualFrame = ComputeRecoveryFrameDigest(
                        startMetadata.Sequence, startMetadata.Previous,
                        startMetadata.Count, startMetadata.RecordHash);

                    if(startMetadata != endMetadata || count != startMetadata.Count ||
                       !string.Equals(actualHash, startMetadata.RecordHash,
                           StringComparison.OrdinalIgnoreCase) ||
                       !string.Equals(actualFrame, startMetadata.FrameDigest,
                           StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"Recovery journal {filename} has a framed batch whose record " +
                            "count, content hash, or chain digest does not match its durable metadata. Preserve it " +
                            "for reconciliation.");

                    expectedPrevious = startMetadata.FrameDigest;
                    expectedSequence++;
                    line = lines.ReadLine();
                    break;
                }

                ValidateRecoveryRecordLine(line, filename);
                AppendNormalizedLine(hash, line);
                count++;
            }
        }

        if(requireBatch && !sawBatch)
            throw new InvalidDataException(
                $"Recovery journal {filename} identifies the versioned format but contains " +
                "no complete framed batch. Preserve it for reconciliation.");

        return new RecoveryJournalTail(expectedSequence - 1,
            expectedPrevious, true);
    }

    private static bool IsRecoveryFrameMarker(string line) =>
        line?.StartsWith(RecoveryBatchV1StartPrefix, StringComparison.Ordinal) == true ||
        line?.StartsWith(RecoveryBatchV1EndPrefix, StringComparison.Ordinal) == true ||
        line?.StartsWith(RecoveryBatchV2StartPrefix, StringComparison.Ordinal) == true ||
        line?.StartsWith(RecoveryBatchV2EndPrefix, StringComparison.Ordinal) == true;

    private static (int Count, string Hash) ParseRecoveryV1Metadata(string line,
        string prefix, string filename)
    {
        var parts = line[prefix.Length..].Split(' ',
            StringSplitOptions.RemoveEmptyEntries);

        if(parts.Length != 2 ||
            !parts[0].StartsWith("count=", StringComparison.Ordinal) ||
            !int.TryParse(parts[0][6..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var count) || count < 0 ||
            !parts[1].StartsWith("sha256=", StringComparison.Ordinal) ||
            parts[1].Length != 71 ||
            !parts[1][7..].All(Uri.IsHexDigit))
            throw new InvalidDataException(
                $"Recovery journal {filename} contains malformed batch metadata");

        var hash = parts[1][7..];
        var canonical = $"{prefix}count={count} sha256={hash}";

        if(!string.Equals(line, canonical, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"Recovery journal {filename} contains non-canonical batch metadata");

        return (count, hash);
    }

    private static RecoveryFrameMetadata ParseRecoveryV2Metadata(string line,
        string prefix, string filename)
    {
        var parts = line[prefix.Length..].Split(' ',
            StringSplitOptions.RemoveEmptyEntries);

        if(parts.Length != 5 ||
           !parts[0].StartsWith("sequence=", StringComparison.Ordinal) ||
           !long.TryParse(parts[0][9..], NumberStyles.None,
               CultureInfo.InvariantCulture, out var sequence) || sequence <= 0 ||
           !parts[1].StartsWith("previous=", StringComparison.Ordinal) ||
           !IsSha256(parts[1][9..]) ||
           !parts[2].StartsWith("count=", StringComparison.Ordinal) ||
           !int.TryParse(parts[2][6..], NumberStyles.None,
               CultureInfo.InvariantCulture, out var count) || count < 0 ||
           !parts[3].StartsWith("sha256=", StringComparison.Ordinal) ||
           !IsSha256(parts[3][7..]) ||
           !parts[4].StartsWith("frame=", StringComparison.Ordinal) ||
           !IsSha256(parts[4][6..]))
            throw new InvalidDataException(
                $"Recovery journal {filename} contains malformed chained-frame metadata");

        var metadata = new RecoveryFrameMetadata(sequence, parts[1][9..], count,
            parts[3][7..], parts[4][6..]);
        var canonical = prefix + FormatRecoveryV2Metadata(metadata);

        if(!string.Equals(line, canonical, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"Recovery journal {filename} contains non-canonical chained-frame metadata");

        return metadata;
    }

    private static bool IsSha256(string value) =>
        value?.Length == 64 && value.All(Uri.IsHexDigit);

    private static void ValidateRecoveryRecordLine(string line, string filename)
    {
        if(string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            throw new InvalidDataException(
                $"Recovery journal {filename} contains unexpected content inside a " +
                "framed batch. Preserve it for reconciliation.");
    }

    private static void AppendNormalizedLine(IncrementalHash hash, string line)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(line));
        hash.AppendData(new byte[] { (byte) '\n' });
    }

    private static string ComputeRecoveryFrameDigest(long sequence,
        string previous, int count, string recordHash)
    {
        var canonical = $"Miningcore recovery frame v2\nsequence={sequence}\n" +
            $"previous={previous}\ncount={count}\nsha256={recordHash}\n";
        return Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(canonical)));
    }

    private static string FormatRecoveryV2Metadata(RecoveryFrameMetadata metadata) =>
        $"sequence={metadata.Sequence} previous={metadata.Previous} " +
        $"count={metadata.Count} sha256={metadata.RecordHash} " +
        $"frame={metadata.FrameDigest}";

    private RecoveryJournalPayload BuildRecoveryJournalPayload(
        IEnumerable<Share> shares, bool includeHeader, long sequence,
        string previous)
    {
        var shareRecords = shares
            .Select(share =>
            {
                if(!share.RefusedRelayReceipt && share.RouteContract==null && mergedRoutes.For(share) is {} expected)
                {
                    share=share.SnapshotForBeamReceipt();
                    share.RouteContract=expected;
                }
                if(DisputedLiveRoute(share))
                {
                    share=share.SnapshotForBeamReceipt();
                    share.RelayRouteDisputed=true;
                }
                if(IsPlainMergedOutcome(share) && soloMergedSides.Contains(share.PoolId) && !pooledMergedSides.Contains(share.PoolId))
                {
                    share=share.SnapshotForBeamReceipt();
                    share.SoloMergedOutcome=true;
                }
                if(share.IsRelayed && share.RelayLedger!=null)
                {
                    share=share.SnapshotForBeamReceipt();
                    share.RecoveryOriginLedger="merged:"+share.RelayLedger;
                }
                else if(cf is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding: true } financial && !IsBeamEnvelope(share))
                {
                    share = share.SnapshotForBeamReceipt();
                    share.RecoveryOriginLedger = financial.JournalOrigin==null && soloPairs.Contains(share.PoolId)
                        ? "unverified" : financial.JournalStamp(RecoveryJournalOrigins.FinancialScope(share));
                }
                else if(cf is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding:false } && RequiresMergedApproval(share,false))
                {
                    share = share.SnapshotForBeamReceipt();
                    share.RequiresMergedLedger = true;
                    var approved=clusterConfig.Persistence?.Postgres?.MergedMiningLedger;
                    share.RecoveryOriginLedger=Stratum.ProofHex.IsExact(approved,64) ? "merged:"+approved : "unverified";
                }
                var record = JsonConvert.SerializeObject(share,
                    jsonSerializerSettings);
                ValidateRecoveryRecordLength(share, record,
                    "Recovery journal record");
                return record;
            })
            .ToArray();
        var records = shareRecords.Length > 0
            ? string.Join("\n", shareRecords) + "\n"
            : string.Empty;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(records)));
        var frameDigest = ComputeRecoveryFrameDigest(sequence, previous,
            shareRecords.Length, hash);
        var metadata = FormatRecoveryV2Metadata(new RecoveryFrameMetadata(
            sequence, previous, shareRecords.Length, hash, frameDigest));
        using var writer = new StringWriter(CultureInfo.InvariantCulture)
        {
            NewLine = "\n",
        };

        if(includeHeader)
        {
            // Format identity is the first durable content. Any first append torn after this
            // line is rejected instead of being mistaken for a valid legacy journal.
            writer.WriteLine(RecoveryJournalMagic);
            WriteRecoveryFileheader(writer);
        }

        writer.WriteLine(RecoveryBatchV2StartPrefix + metadata);
        writer.Write(records);
        writer.WriteLine(RecoveryBatchV2EndPrefix + metadata);

        return new RecoveryJournalPayload(
            new UTF8Encoding(false).GetBytes(writer.ToString()),
            sequence, frameDigest);
    }

    internal static async Task AppendRecoveryJournalAsync(Stream stream,
        ReadOnlyMemory<byte> payload)
    {
        await AppendRecoveryJournalAsync(stream, payload,
            FlushRecoveryJournalAsync);
    }

    internal static async Task AppendRecoveryJournalAsync(Stream stream,
        ReadOnlyMemory<byte> payload, Func<Stream, Task> flush)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(flush);

        if(!stream.CanWrite || !stream.CanSeek)
            throw new ArgumentException(
                "Recovery journal stream must be writable and seekable", nameof(stream));

        var originalLength = stream.Length;
        stream.Position = originalLength;

        try
        {
            await stream.WriteAsync(payload, CancellationToken.None);
            await flush(stream);
        }
        catch(Exception writeError)
        {
            try
            {
                stream.SetLength(originalLength);
                stream.Position = originalLength;
                await flush(stream);
            }
            catch(Exception rollbackError)
            {
                throw new IOException(
                    "Recovery journal append failed and its partial write could not be rolled back",
                    new AggregateException(writeError, rollbackError));
            }

            ExceptionDispatchInfo.Capture(writeError).Throw();
        }
    }

    private static async Task FlushRecoveryJournalAsync(Stream stream)
    {
        await stream.FlushAsync(CancellationToken.None);

        if(stream is FileStream fileStream)
            fileStream.Flush(true);
        else
            stream.Flush();
    }

    private readonly record struct RecoveryFrameMetadata(long Sequence,
        string Previous, int Count, string RecordHash, string FrameDigest);

    private readonly record struct RecoveryJournalPayload(byte[] Bytes,
        long Sequence, string FrameDigest);

    internal readonly record struct RecoveryJournalTail(long Sequence,
        string FrameDigest, bool IsChainedFormat);

    private sealed class RecoveryJournalWriteState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool IsTrusted { get; private set; }
        public RecoveryJournalTail Tail { get; private set; }

        private RecoveryJournalFileIdentity identity;
        private long length;

        public void Trust(RecoveryJournalFileIdentity fileIdentity,
            long fileLength, RecoveryJournalTail tail)
        {
            identity = fileIdentity;
            length = fileLength;
            Tail = tail;
            IsTrusted = true;
        }

        public void Verify(RecoveryJournalFileIdentity fileIdentity,
            long fileLength, string filename)
        {
            if(identity != fileIdentity || length != fileLength)
                throw new InvalidDataException(
                    $"Recovery journal {filename} changed outside Miningcore after its " +
                    "append tail was validated. Preserve it for reconciliation; refusing to append.");
        }

        public void Advance(RecoveryJournalFileIdentity fileIdentity,
            long fileLength, RecoveryJournalTail tail)
        {
            Trust(fileIdentity, fileLength, tail);
        }
    }

    private static void WriteRecoveryFileheader(TextWriter writer)
    {
        writer.WriteLine("# The existence of this file means shares could not be committed to the database.");
        writer.WriteLine("# You should stop the pool cluster and run the following command:");
        writer.WriteLine("# miningcore -c <path-to-config> -rs <path-to-this-file>\n");
    }

    private sealed class MissingShareRecoveryFailureHandler :
        IShareRecoveryFailureHandler
    {
        public static readonly MissingShareRecoveryFailureHandler Instance = new();

        public Task StopClusterAsync(IReadOnlyCollection<Share> shares,
            string recoveryFilename, Exception databaseError, Exception journalError) =>
            throw new InvalidOperationException(
                "A required share-recovery failure handler was not supplied");

        public Task StopClusterAfterJournalAsync(
            IReadOnlyCollection<Share> shares, string recoveryFilename,
            Exception pipelineError) =>
            throw new InvalidOperationException(
                "A required share-recovery failure handler was not supplied");

        public Task StopClusterAfterJournalAsync(
            IReadOnlyCollection<Share> recoverableShares, string recoveryFilename,
            IReadOnlyCollection<Share> quarantinedShares,
            string quarantineFilename, Exception pipelineError) =>
            throw new InvalidOperationException(
                "A required share-recovery failure handler was not supplied");

        public Task StopClusterAfterCommittedCleanupAsync(
            IReadOnlyCollection<Share> shares, string recoveryFilename,
            Exception cleanupError) =>
            throw new InvalidOperationException(
                "A required share-recovery failure handler was not supplied");

        public Task StopClusterForUncertainCommitAsync(
            IReadOnlyCollection<Share> shares, string recoveryFilename,
            Exception commitError) =>
            throw new InvalidOperationException(
                "A required share-recovery failure handler was not supplied");

        public Task StopClusterAfterReplaySafeCommittedCleanupAsync(
            IReadOnlyCollection<Share> shares, string recoveryFilename,
            Exception cleanupError, Exception journalError) =>
            throw new InvalidOperationException(
                "A required share-recovery failure handler was not supplied");

        public Task StopClusterForReplaySafeUncertainCommitAsync(
            IReadOnlyCollection<Share> shares, string recoveryFilename,
            Exception commitError) =>
            throw new InvalidOperationException(
                "A required share-recovery failure handler was not supplied");
    }

    private sealed class MissingMiningFailStopCoordinator :
        IMiningFailStopCoordinator
    {
        public static readonly MissingMiningFailStopCoordinator Instance = new();
        public bool IsFailStopRequested => false;
        public CancellationToken Token => CancellationToken.None;
        public IMiningSubmissionAcceptance AcquireSubmissionAcceptance() =>
            throw new InvalidOperationException(
                "The test-only ShareRecorder constructor has no mining admission coordinator");
        public bool BeginFailStop(int exitCode) => false;
    }

    private sealed class TestShareRecoveryPathOwnership :
        IShareRecoveryPathOwnership
    {
        public TestShareRecoveryPathOwnership(string recoveryFilename)
        {
            inner = new ShareRecoveryPathOwnership(recoveryFilename);
        }

        private readonly ShareRecoveryPathOwnership inner;
        public string RecoveryFilename => inner.RecoveryFilename;
        public string OwnershipFilename => inner.OwnershipFilename;
        // Direct journal unit tests use compatibility constructors without a hosted-service
        // lifecycle. Production paths and explicit ownership tests inject the real owner.
        public bool IsHeld => true;
        public void Acquire() => inner.Acquire();
        public void EnsureJournalPathIsExclusive()
        {
            if(inner.IsHeld)
                inner.EnsureJournalPathIsExclusive();
            else
                RecoveryJournalPathSafety.EnsureSinglePhysicalNameIfExists(
                    RecoveryFilename);
        }
        public FileStream OpenRecoveryEntry(string filename, FileMode mode,
            FileAccess access, FileShare share, FileOptions options,
            string description)
        {
            if(inner.IsHeld)
                return inner.OpenRecoveryEntry(filename, mode, access, share,
                    options, description);
            return RecoveryJournalPathSafety.OpenRegularFileNoFollow(filename,
                mode, access, share, options, description);
        }
        public FileStream TryOpenRecoveryEntry(string filename,
            FileAccess access, FileShare share, FileOptions options,
            string description)
        {
            if(inner.IsHeld)
                return inner.TryOpenRecoveryEntry(filename, access, share,
                    options, description);
            try
            {
                return RecoveryJournalPathSafety.OpenRegularFileNoFollow(filename,
                    FileMode.Open, access, share, options, description);
            }
            catch(FileNotFoundException)
            {
                return null;
            }
        }
        public void MoveRecoveryEntry(string sourceFilename,
            string destinationFilename)
        {
            if(inner.IsHeld)
            {
                inner.MoveRecoveryEntry(sourceFilename, destinationFilename);
                return;
            }
            File.Move(sourceFilename, destinationFilename, false);
        }
        public void DeleteRecoveryEntry(string filename)
        {
            if(inner.IsHeld)
            {
                inner.DeleteRecoveryEntry(filename);
                return;
            }
            File.Delete(filename);
        }
        public void SyncRecoveryDirectory()
        {
            if(inner.IsHeld)
            {
                inner.SyncRecoveryDirectory();
                return;
            }
            ShareRecoveryFatalState.SyncDirectoryWhereSupported(
                Path.GetDirectoryName(RecoveryFilename)!);
        }
        public void Release() => inner.Release();
        public void Dispose() => inner.Dispose();
    }

    private void MoveRecoveryEntry(IShareRecoveryPathOwnership ownership,
        string source, string destination)
    {
        if(RecoveryArchiveMove != null)
            RecoveryArchiveMove(source, destination);
        else
            ownership.MoveRecoveryEntry(source, destination);
    }

    private void SyncRecoveryDirectory(IShareRecoveryPathOwnership ownership,
        string directory)
    {
        if(RecoveryDirectorySync != null)
            RecoveryDirectorySync(directory);
        else
            ownership.SyncRecoveryDirectory();
    }

    public async Task<string> RecoverSharesAsync(string filename, bool reconcileLostBeamReplies = false, string rebind = null)
    {
        filename = Path.GetFullPath(filename);
        logger.Info(() => $"Recovering shares using {filename} ...");
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var configuredSource = string.Equals(filename, recoveryFilename,
            comparison);
        var relayShard=IsRelayShard(filename);
        if(!configuredSource && relayShard)
            throw new InvalidDataException("For an origin-specific relay journal, select its exact path as shareRecoveryFile in the offline recovery profile so its terminal anchor is verified");
        var operationOwnership = configuredSource
            ? recoveryPathOwnership
            : new ShareRecoveryPathOwnership(filename);
        operationOwnership.Acquire();

        try
        {
            if(!configuredSource && RecoveryPathsReferToSameFile(filename,
                   recoveryFilename))
                throw new InvalidDataException(
                    $"Recovery source {filename} is a filesystem alias of the configured active " +
                    $"journal {recoveryFilename}. Recover the exact configured path so its terminal " +
                    "anchor, import marker and retirement operation cannot be bypassed.");
            var importState = configuredSource
                ? recoveryImportState
                : new ShareRecoveryImportState(filename,
                    ShareRecoveryFatalState.ResolveStateDirectory(clusterConfig));

            var existingMarker = importState.TryRead();
            // A new split-sender journal carries a source fingerprint but no
            // pending marker. Ordinary refusal on B must leave it importable on A.
            var inspectNewMerged = existingMarker==null && rebind!=null;
            if(rebind != null && !inspectNewMerged)
                return await RebindRecoveryLedgerAsync(filename,configuredSource,operationOwnership,importState,existingMarker,rebind);
            string importLedger = null;
            if(existingMarker != null)
            {
                if(existingMarker.Ledger == null)
                    throw new InvalidDataException("Recovery marker does not identify its original ledger; preserve the journal and marker");
                importLedger = await cf.Run(async con => {
                    if(existingMarker.Origins != await RecoveryJournalOrigins.DestinationAsync(shareRepo,con,null,existingMarker.Origins))
                        throw new InvalidDataException("Recovery origin binding differs; preserve the evidence and inspect the original ledger before rebind");
                    return await shareRepo.GetRecoveryLedgerAsync(con,
                        existingMarker.Ledger.StartsWith("beam:",StringComparison.Ordinal),CancellationToken.None,existingMarker.Ledger.Length==64);
                });
                if(existingMarker.Ledger != importLedger)
                    throw new InvalidDataException("Recovery marker does not identify this ledger; preserve the journal and marker and verify the original destination");
            }
            if(existingMarker != null && existingMarker.Phase !=
               ShareRecoveryImportState.ImportPhase.Pending)
            {
                var resumedArchive = await RetireImportedRecoveryFileAsync(filename,
                    existingMarker, configuredSource, importState,
                    operationOwnership);
                logger.Info(() => $"Completed durable retirement of previously imported " +
                    $"recovery source {filename} as {resumedArchive}");
                return resumedArchive;
            }

            var pendingImportAlreadyCommitted = false;
            if(existingMarker?.Phase ==
               ShareRecoveryImportState.ImportPhase.Pending)
            {
                // A process can die after PostgreSQL commits but before the pending marker is
                // advanced. Read-only manifest proof lets validation authenticate that state
                // without requiring historical pool IDs that may have since left the config.
                // The transaction below still performs its own atomic registration check, so a
                // removed or changed manifest can never turn this hint into an unvalidated import.
                using var manifestConnection = await cf.OpenConnectionAsync();
                pendingImportAlreadyCommitted =
                    await shareRepo.HasMatchingRecoveryImportAsync(
                        manifestConnection, existingMarker.FileHash,
                        Path.GetFileName(filename), existingMarker.RecordCount,
                        CancellationToken.None, importLedger);
                if(existingMarker.RequireManifest && !pendingImportAlreadyCommitted)
                    throw new InvalidDataException("Reconciled recovery manifest disappeared; refusing replay");
            }

            List<(string PoolId, Block Block)> insertedBlocks = new();
            int validatedCount;
            string fileHash;
            ShareRecoveryImportState.ImportMarker marker;
            RecoveryJournalTail? configuredTail = null;
            var insertedNewContent = false;

            // Hold one read-only handle across validation, reservation lookup and import. FileShare.Read permits diagnostics
            // and backups, but prevents the recovery source from being changed between validation
            // and import.
            await using(var stream = operationOwnership.OpenRecoveryEntry(filename,
                FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.Asynchronous | FileOptions.SequentialScan,
                "Recovery import source"))
            {
                operationOwnership.EnsureJournalPathIsExclusive();
                // Enforce every count/hash frame before opening the database transaction. The
                // same read-only handle remains locked for both semantic passes, preventing the
                // source from changing after its byte-level integrity was established.
                EnsureRecoveryJournalAppendBoundary(stream, filename);
                if(configuredSource)
                {
                    stream.Seek(0, SeekOrigin.Begin);
                    var tail = ValidateRecoveryJournalDetailed(stream, filename);
                    if(relayShard && !tail.IsChainedFormat)
                        throw new InvalidDataException("Refused relay journals require a chained terminal anchor");
                    recoveryTerminalState.EnsureConsistent(tail.Sequence,
                        tail.FrameDigest, tail.IsChainedFormat);
                    configuredTail = tail;
                }
                stream.Seek(0, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, new UTF8Encoding(false));

                // Pass one validates every record before a database transaction is opened.
                var validationHash = new RecoveryContentHasher(jsonSerializerSettings);
                var requiresBlockIdempotencyIndexes = false;
                var requiresBitcoinDirectSoloSchema = false;
                var recoveryFences = new HashSet<string>(StringComparer.Ordinal);
                var journalPools = new HashSet<string>(StringComparer.Ordinal);
                var matchedReservation = false;
                var journalOrigins = new RecoveryJournalOrigins();
                var obligations = new RecoveryJournalOrigins.Obligations();
                var mergedApprovalRequired = false;
                var rewardChecks = new Payments.RewardRecovery(pools.Values, message => logger.Error(message));
                validatedCount = await ProcessRecoveryRecordsAsync(reader, shares =>
                {
                    if(shares.Any(s=>s.RefusedRelayReceipt) && (!relayShard || !configuredSource || configuredTail?.IsChainedFormat!=true))
                        throw new InvalidDataException("Refused relay receipts require their original configured shard and terminal anchor");
                    validationHash.Append(shares);
                    foreach(var s in shares)
                    {
                        // The recovery profile does not start live payment services.
                        // A database fingerprint proves where, not who earned the win.
                        if(!pendingImportAlreadyCommitted && IsPlainMergedOutcome(s) && !s.SoloMergedOutcome && s.RouteContract == null)
                        {
                            const string instruction = "Unmarked legacy merged outcome has no original payout entitlement. Preserve the journal and import and drain it on the previous release before cutover; do not infer SOLO from the current configuration.";
                            logger.Error(instruction);
                            throw new InvalidDataException(instruction);
                        }
                        if(!pendingImportAlreadyCommitted)
                            rewardChecks.Check(s,pools[s.PoolId]);
                        journalPools.Add(s.PoolId);
                        journalOrigins.Add(s.RecoveryOriginLedger);
                        obligations.Observe(s);
                        mergedApprovalRequired |= RequiresMergedApproval(s,true);
                    }
                    foreach(var s in shares.Where(s => IsBeamEnvelope(s) || s.BeamJournalOutcome.HasValue ||
                        s.BlockType == Blockchain.Beam.BeamConstants.UncertainBlockType))
                        recoveryFences.Add(s.PoolId);
                    requiresBlockIdempotencyIndexes |= shares.Any(
                        BlockOnlyCandidatePersistenceRules.RequiresIdempotencyIndexes);
                    requiresBitcoinDirectSoloSchema |= shares.Any(
                        BlockOnlyCandidatePersistenceRules
                            .RequiresBitcoinDirectSoloSchema);
                    return Task.CompletedTask;
                }, !pendingImportAlreadyCommitted);
                fileHash = validationHash.GetHash();
                if(inspectNewMerged && !journalOrigins.HasMergedSource)
                    throw new InvalidDataException("A scoped import marker is required; preserve the evidence");
                if(mergedApprovalRequired)
                    await VerifyMergedLedgerAsync(MergedRecoveryScope(obligations),CancellationToken.None);
                operationOwnership.EnsureJournalPathIsExclusive();

                var reservedArchiveFilename = existingMarker?.ArchiveFilename ??
                    BuildRecoveryArchiveFilename(filename);

                // Do not touch the database for a malformed new journal, or retain an
                // unbounded digest list. Probe exact records on the same locked file.
                if(recoveryFences.Count==0 || pendingImportAlreadyCommitted)
                {
                    using var probe=await cf.OpenConnectionAsync();
                    if(await blockRepo.HasBeamJournalAsync(probe,null) &&
                        await blockRepo.HasBeamReservationsForPoolsAsync(probe,journalPools.ToArray()))
                    {
                        reader.DiscardBufferedData();
                        stream.Seek(0,SeekOrigin.Begin);
                        await ProcessRecoveryRecordsAsync(reader,async batch=>{
                            if(!matchedReservation)
                                matchedReservation=(await blockRepo.FindBeamReservationsAsync(probe,null,
                                    batch.Select(s=>s.PoolId).Distinct().ToArray(),batch.Select(s=>s.ImportedRecordDigest).ToArray())).Count!=0;
                        },false);
                    }
                }
                var needsBeam = recoveryFences.Count!=0 || matchedReservation;
                obligations.Beam = needsBeam || importLedger?.StartsWith("beam:",StringComparison.Ordinal)==true;
                var requiredOrigins = existingMarker?.Origins ?? journalOrigins.Binding;
                if(needsBeam && importLedger?.StartsWith("shares:",StringComparison.Ordinal)==true)
                    throw new InvalidDataException("Beam obligations differ from the pending recovery scope; preserve the journal and reconcile the reservation");
                if(pendingImportAlreadyCommitted)
                {
                    // Reconcile under the same intake fence as fresh imports even if
                    // the preliminary connection observed an empty inbox. Never replay.
                    marker = importState.Begin(fileHash, validatedCount,
                        reservedArchiveFilename, configuredTail?.Sequence,
                        configuredTail?.FrameDigest,
                        configuredSource && configuredTail?.IsChainedFormat == true, importLedger,existingMarker.Origins);
                }
                else
                {
                    // Recovery deliberately strips live merged-mining settings, so the validated
                    // evidence—not deployment configuration—decides whether these indexes are
                    // required. Check before publishing the pending marker or opening the import
                    // transaction, while the locked handle still pins the validated journal.
                    if(!pendingImportAlreadyCommitted && requiresBlockIdempotencyIndexes)
                    {
                        var schemaReady = await cf.Run(con =>
                            blockRepo.HasMergedMiningBlockIndexesAsync(con,
                                CancellationToken.None));
                        if(!schemaReady)
                            throw new PoolStartupException(
                                BlockOnlyCandidatePersistenceRules.MissingIndexesMessage);

                        operationOwnership.EnsureJournalPathIsExclusive();
                    }

                    if(!pendingImportAlreadyCommitted && requiresBitcoinDirectSoloSchema)
                    {
                        var schemaReady = await cf.Run(con =>
                            blockRepo.HasBitcoinDirectSoloSchemaAsync(con,
                                CancellationToken.None));
                        if(!schemaReady)
                            throw new PoolStartupException(
                                "Bitcoin direct-SOLO recovery records require the complete " +
                                "add_bitcoin_direct_solo.sql schema contract. Apply that " +
                                "candidate-version migration before importing the recovery " +
                                "journal; the journal has not been imported.");

                        operationOwnership.EnsureJournalPathIsExclusive();
                    }

                    var (destination,observedOrigins) = await cf.Run(async con => {
                        if(existingMarker==null)
                            requiredOrigins=await journalOrigins.BindForImportAsync(shareRepo,con,obligations);
                        return (
                        await shareRepo.GetRecoveryLedgerAsync(con,needsBeam || importLedger?.StartsWith("beam:",StringComparison.Ordinal)==true,
                            CancellationToken.None,importLedger?.Length==64),
                        await RecoveryJournalOrigins.DestinationAsync(shareRepo,con,null,requiredOrigins));
                    });
                    if(existingMarker != null && destination != importLedger)
                        throw new InvalidDataException("Recovery destination changed; preserve source and marker");
                    if(observedOrigins != requiredOrigins)
                    {
                        if(existingMarker==null && journalOrigins.HasMergedSource && !inspectNewMerged)
                        {
                            const string wrongSource="Journal belongs to a different merged payout ledger. Restore the original profile or verify lineage before explicit --rebind-recovery-ledger inspect; source retained";
                            logger.Warn(wrongSource);
                            throw new InvalidDataException(wrongSource);
                        }
                        if(existingMarker == null)
                        {
                            marker=importState.Begin(fileHash,validatedCount,reservedArchiveFilename,configuredTail?.Sequence,
                                configuredTail?.FrameDigest,configuredSource && configuredTail?.IsChainedFormat==true,
                                (needsBeam ? journalOrigins.FirstBeamLedger : journalOrigins.FirstLedger) ?? destination,requiredOrigins,preview:inspectNewMerged);
                            if(inspectNewMerged)
                                return await RebindRecoveryLedgerAsync(filename,configuredSource,operationOwnership,importState,marker,rebind,fresh:true);
                        }
                        const string mismatch = "Recovery destination differs from the recorder's payout ledger; retain the journal and marker, restore the original destination or explicitly reconcile before import";
                        logger.Warn(mismatch);
                        throw new InvalidDataException(mismatch);
                    }
                    if(inspectNewMerged) throw new InvalidDataException("Already bound to this live ledger; use ordinary -rs");
                    importLedger = destination;
                    // Publish an independent pending marker before the database transaction.
                    // A crash after commit can then be identified through its manifest without
                    // allowing normal mining to append to the already-imported source.
                    marker = importState.Begin(fileHash, validatedCount,
                        reservedArchiveFilename, configuredTail?.Sequence,
                        configuredTail?.FrameDigest,
                        configuredSource && configuredTail?.IsChainedFormat == true, importLedger,
                        existingMarker == null ? requiredOrigins : existingMarker.Origins);
                }

                reader.DiscardBufferedData();
                stream.Seek(0, SeekOrigin.Begin);

                if(marker.Phase == ShareRecoveryImportState.ImportPhase.Pending)
                {
                    // Pass two imports every batch through one transaction. A retained pending
                    // marker plus an existing manifest means a previous attempt committed before
                    // it could advance the marker; retire the source without inserting it again.
                    operationOwnership.EnsureJournalPathIsExclusive();
                    var importResult = await cf.RunTx(async (con, tx) =>
                    {
                        var registered = false;
                        await shareRepo.LockRetirementRoutesAsync(con,tx);
                        if(mergedApprovalRequired && cf is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding:false })
                            await WalletLedger.PinMergedApprovalAsync(con,tx,clusterConfig.Persistence?.Postgres?.MergedMiningLedger,
                                MergedRecoveryScope(obligations),default);
                        await RecoveryJournalOrigins.RequireCoverageAsync(shareRepo,con,tx,requiredOrigins,obligations);
                        // Bind the ordinary liabilities on the very connection that takes the
                        // Beam fence and registers the manifest. Relation locks survive to commit.
                        if(requiredOrigins != await RecoveryJournalOrigins.DestinationAsync(shareRepo,con,tx,requiredOrigins))
                            throw new InvalidDataException("Recorder origin changed before import; preserve the journal and marker");
                        if(pendingImportAlreadyCommitted)
                        {
                            await shareRepo.PinRecoveryLedgerAsync(con,tx,CancellationToken.None,marker.Ledger);
                            if(!await shareRepo.HasMatchingRecoveryImportAsync(con,fileHash,Path.GetFileName(filename),
                                validatedCount,CancellationToken.None,marker.Ledger))
                                throw new InvalidDataException("Previously committed recovery manifest disappeared; keep the journal and reconcile");
                        }
                        else
                            registered = await shareRepo.TryRegisterRecoveryImportAsync(con,tx,fileHash,
                                Path.GetFileName(filename),validatedCount,CancellationToken.None,marker.Ledger);

                        // Pool templates are optional for importing ordinary statistics.
                        // Match reservations by the exact input digest, not by runtime coin metadata.
                        var beamScope = needsBeam || marker.Ledger.StartsWith("beam:",StringComparison.Ordinal);
                        await blockRepo.LockRecoveryIntakeAsync(con,tx,journalPools.ToArray(),beamScope);
                        var hasInbox = await blockRepo.HasBeamJournalAsync(con,tx);
                        if(beamScope && !hasInbox)
                            throw new InvalidDataException("Previously visible Beam inbox disappeared; preserve the manifest and journal");
                        if(registered)
                            foreach(var id in recoveryFences.Order(StringComparer.Ordinal))
                                await blockRepo.BeginBeamRecoveryAsync(con,tx,id);
                        // Only a proven manifest may skip the exact scan. This negative
                        // snapshot is taken after visibility checks, with intake locked through commit.
                        if(!registered && (!hasInbox || (pendingImportAlreadyCommitted &&
                            !await blockRepo.HasBeamReservationsForPoolsAsync(con,journalPools.ToArray(),tx))))
                            return (Blocks: new List<(string PoolId, Block Block)>(),
                                Accounting: new List<ShareAccountingTelemetryEvent>(),
                                Inserted: false);
                        var manifestVerified = registered || pendingImportAlreadyCommitted;

                        var result = new List<(string PoolId, Block Block)>();
                        var accounting = new List<ShareAccountingTelemetryEvent>();
                        var importHash = new RecoveryContentHasher(jsonSerializerSettings);
                        var importedCount = await ProcessRecoveryRecordsAsync(reader,
                            async shares =>
                            {
                                importHash.Append(shares);
                                if(registered)
                                {
                                    var persisted = await PersistSharesBatchAsync(con, tx,
                                        shares.Where(s => !s.BeamJournalOutcome.HasValue).ToArray(), allowMissingPpsConfiguration: true,
                                        recoveryFences: recoveryFences, anchoredRefusedRelay: relayShard && configuredSource && configuredTail?.IsChainedFormat==true);
                                    result.AddRange(persisted.Blocks);
                                    accounting.AddRange(persisted.Accounting);
                                    foreach(var outcome in shares.Where(s=>s.BeamJournalOutcome.HasValue))
                                    {
                                        var original=outcome.SnapshotForBeamReceipt();
                                        original.BeamJournalOutcome=null;
                                        var digest=RecordDigest(JsonConvert.SerializeObject(original,jsonSerializerSettings));
                                        var claim=BeamOutcomeClaim(original);
                                        if(await blockRepo.RecordBeamOutcomeAsync(con,tx,claim,digest,outcome.BeamJournalOutcome.Value)
                                            && outcome.BeamJournalOutcome.Value && !original.BlockOnly)
                                        {
                                            claim.Type=null;
                                            result.Add((claim.PoolId,claim));
                                        }
                                    }
                                }
                                // An already-imported manifest must not replay weights.
                                // It can discharge a new hold for the identical file.
                                if(hasInbox)
                                {
                                    var reservations = await blockRepo.FindBeamReservationsAsync(con,tx,
                                        shares.Select(s => s.PoolId).Distinct().ToArray(),shares.Select(s => s.ImportedRecordDigest).ToArray());
                                    if(reservations.Count != 0 && marker.Ledger.StartsWith("shares:",StringComparison.Ordinal))
                                        throw new InvalidDataException("Beam reservation appeared during ordinary recovery; roll back and retain the journal");
                                    if(reservations.Count != 0 && !manifestVerified)
                                    {
                                        manifestVerified = await shareRepo.HasMatchingRecoveryImportAsync(con,fileHash,
                                            Path.GetFileName(filename),validatedCount,CancellationToken.None,marker.Ledger);
                                        if(!manifestVerified)
                                            throw new InvalidDataException("Beam recovery manifest differs from the original source; keep the inbox hold and reconcile");
                                    }
                                    foreach(var s in shares.Where(s => reservations.Contains(s.ImportedRecordDigest)))
                                    {
                                        if(pendingImportAlreadyCommitted && s.IsBlockCandidate && !IsBeamEnvelope(s))
                                            throw new InvalidDataException("A reserved candidate requires its original Beam pool attribution; preserve the manifest, journal and inbox");
                                        if(s.IsBlockCandidate && IsBeamEnvelope(s) &&
                                            await blockRepo.ReadBeamOutcomeAsync(con,tx,s.PoolId,s.ImportedRecordDigest) is {} accepted)
                                        {
                                            var claim = BeamOutcomeClaim(s);
                                            if(await blockRepo.RecordBeamOutcomeAsync(con,tx,claim,s.ImportedRecordDigest,accepted) && accepted && !s.BlockOnly)
                                            {
                                                claim.Type=null;
                                                result.Add((s.PoolId,claim));
                                            }
                                        }
                                        if(reconcileLostBeamReplies && s.IsBlockCandidate && IsBeamEnvelope(s) &&
                                            Stratum.ProofHex.IsExact(s.BlockHash,Blockchain.Beam.BeamConstants.SolutionSize + Blockchain.Beam.BeamConstants.NonceSize) &&
                                            ValidBeamOutcomeMarker(s))
                                        {
                                            var claim=BeamOutcomeClaim(s);
                                            await blockRepo.ReleaseMaterializedBeamReservationAsync(con,tx,claim,s.ImportedRecordDigest);
                                        }
                                        if(s.IsBlockCandidate && !s.BlockOnly && IsBeamEnvelope(s) &&
                                            !await blockRepo.CanClearBeamCreditAsync(con,tx,BeamOutcomeClaim(s),s.ImportedRecordDigest))
                                            throw new InvalidDataException("Cannot prove ordinary Beam credit for this reservation; retain the journal and reconcile the block, share and claim");
                                        await blockRepo.ClearBeamJournalAsync(con,tx,s.PoolId,s.ImportedRecordDigest);
                                    }
                                }
                            }, requireConfiguredPool: !pendingImportAlreadyCommitted);
                        var importedHash = importHash.GetHash();

                        if(importedCount != validatedCount ||
                           !string.Equals(importedHash, fileHash,
                               StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException(
                                "Recovery source changed between validation and import");

                        foreach(var id in recoveryFences)
                            if(await blockRepo.HasBeamOutcomeConflictAsync(con,tx,id))
                            {
                                result.RemoveAll(x=>x.PoolId==id);
                                logger.Error("Beam recovery found conflicting node outcomes; keep settlement on hold and reconcile the original receipts");
                            }

                        return (Blocks: result, Accounting: accounting,
                            Inserted: registered);
                    });
                    insertedBlocks = importResult.Blocks;
                    insertedNewContent = importResult.Inserted;
                    PublishAccountingTelemetry(importResult.Accounting);

                    // This write occurs only after RunTx commits. If the process dies between the
                    // commit and this update, the pending marker remains and the manifest makes
                    // the next recovery attempt classify the source as already committed.
                    marker = importState.MarkCommitted(marker);
                }
            }

            var archiveFilename = await RetireImportedRecoveryFileAsync(filename, marker,
                configuredSource, importState, operationOwnership);
            NotifyPersistedBlocks(insertedBlocks);
            logger.Info(() => insertedNewContent
                ? $"Successfully imported {validatedCount} shares and durably archived the " +
                  $"source as {archiveFilename}"
                : $"Recovery content [{fileHash}] was already committed; durably archived " +
                  $"the retained source as {archiveFilename} without replay");
            return archiveFilename;
        }

        catch(FileNotFoundException)
        {
            logger.Error(() => $"Recovery file {filename} was not found");
            throw;
        }
        finally
        {
            operationOwnership.Release();
            if(!ReferenceEquals(operationOwnership, recoveryPathOwnership))
                operationOwnership.Dispose();
        }
    }

    internal sealed class RecoveryContentHasher
    {
        public RecoveryContentHasher(JsonSerializerSettings serializerSettings)
        {
            this.serializerSettings = serializerSettings;
        }

        private const int AccumulatorCount = 4;
        private const int DigestSize = 32;
        private static readonly byte[] ManifestDomain =
            Encoding.ASCII.GetBytes("Miningcore recovery multiset v2");
        private readonly JsonSerializerSettings serializerSettings;
        private readonly byte[][] accumulatorSums = Enumerable.Range(0, AccumulatorCount)
            .Select(_ => new byte[DigestSize])
            .ToArray();

        internal ulong RecordCount { get; private set; }
        internal int AccumulatorStorageBytes => AccumulatorCount * DigestSize;

        public void Append(IEnumerable<Share> shares)
        {
            foreach(var share in shares)
            {
                var json = JsonConvert.SerializeObject(share, Formatting.None,
                    serializerSettings);
                AppendNormalizedRecord(Encoding.UTF8.GetBytes(json));
            }
        }

        internal void AppendNormalizedRecord(ReadOnlySpan<byte> record)
        {
            Span<byte> recordDigest = stackalloc byte[DigestSize];
            SHA256.HashData(record, recordDigest);

            Span<byte> domainInput = stackalloc byte[DigestSize + 1];
            recordDigest.CopyTo(domainInput[1..]);
            Span<byte> domainDigest = stackalloc byte[DigestSize];

            // Four independently domain-separated 256-bit additive accumulators form a
            // commutative multiset identity. Addition is modulo 2^256, so memory remains
            // constant while record order is ignored. The final cardinality prevents a
            // different duplicate count from sharing an otherwise equal accumulator state.
            for(var domain = 0; domain < AccumulatorCount; domain++)
            {
                domainInput[0] = (byte) domain;
                SHA256.HashData(domainInput, domainDigest);
                AddModulo256(accumulatorSums[domain], domainDigest);
            }

            RecordCount = checked(RecordCount + 1);
        }

        public string GetHash()
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(ManifestDomain);

            Span<byte> count = stackalloc byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64BigEndian(count, RecordCount);
            hash.AppendData(count);

            foreach(var accumulator in accumulatorSums)
                hash.AppendData(accumulator);

            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private static void AddModulo256(Span<byte> accumulator,
            ReadOnlySpan<byte> value)
        {
            var carry = 0;
            for(var i = DigestSize - 1; i >= 0; i--)
            {
                var sum = accumulator[i] + value[i] + carry;
                accumulator[i] = (byte) sum;
                carry = sum >> 8;
            }
        }
    }

    private static string BuildRecoveryArchiveFilename(string filename)
    {
        return $"{filename}.imported-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-" +
            Guid.NewGuid().ToString("N");
    }

    private bool RecoveryPathsReferToSameFile(string first,
        string second)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        first = Path.GetFullPath(first);
        second = Path.GetFullPath(second);

        if(string.Equals(first, second, comparison))
            return true;

        // Identity uncertainty must not downgrade a possible alias into an independent reviewed
        // source with different path-scoped state. Exact enumeration distinguishes proven absence
        // from access/I/O uncertainty, and no-follow handles prevent symlink substitution.
        using var firstStream = RecoveryStateFile.TryOpenExactEntry(first,
            RecoveryAliasEnumerateEntries);
        using var secondStream = RecoveryStateFile.TryOpenExactEntry(second,
            RecoveryAliasEnumerateEntries);

        if(firstStream == null || secondStream == null)
            return false;

        return RecoveryJournalFileIdentity.Read(firstStream) ==
            RecoveryJournalFileIdentity.Read(secondStream);
    }

    private async Task<RecoveryJournalTail> ValidateCommittedRecoveryFileAsync(FileStream stream,
        string filename, ShareRecoveryImportState.ImportMarker marker,
        bool configuredSource, bool requireAnchor, Action<Share> validatedRecord=null)
    {
        EnsureRecoveryJournalAppendBoundary(stream, filename);
        stream.Seek(0, SeekOrigin.Begin);
        var tail = ValidateRecoveryJournalDetailed(stream, filename);

        if(configuredSource)
        {
            if(marker.TerminalSequence.HasValue)
                ShareRecoveryImportState.EnsureTerminalStateMatches(marker,
                    tail.Sequence, tail.FrameDigest, tail.IsChainedFormat);

            recoveryTerminalState.EnsureConsistent(tail.Sequence,
                tail.FrameDigest, requireAnchor && tail.IsChainedFormat);
        }

        stream.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, new UTF8Encoding(false),
            true, 1024, leaveOpen: true);
        var contentHash = new RecoveryContentHasher(jsonSerializerSettings);
        // The marker and PostgreSQL manifest already prove this content was committed. Retirement
        // must revalidate the exact record count and canonical content hash, but it must not depend
        // on the current pool allowlist: an operator may have removed a historical pool after the
        // commit and before this crash-resume cleanup completed.
        var recordCount = await ProcessRecoveryRecordsAsync(reader, shares =>
        {
            contentHash.Append(shares);
            if(validatedRecord!=null)
                foreach(var share in shares) validatedRecord(share);
            return Task.CompletedTask;
        }, false);
        var fileHash = contentHash.GetHash();

        if(recordCount != marker.RecordCount ||
           !string.Equals(fileHash, marker.FileHash,
               StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Committed recovery source {filename} no longer matches its import marker. " +
                $"Expected {marker.RecordCount} records " +
                $"[{marker.FileHash}], found {recordCount} [{fileHash}]. Preserve all evidence " +
                "and reconcile the source before retirement.");

        return tail;
    }

    private async Task<string> RetireImportedRecoveryFileAsync(string filename,
        ShareRecoveryImportState.ImportMarker marker, bool configuredSource,
        ShareRecoveryImportState importState,
        IShareRecoveryPathOwnership operationOwnership)
    {
        ArgumentNullException.ThrowIfNull(marker);
        if(marker.Phase == ShareRecoveryImportState.ImportPhase.Pending)
            throw new InvalidDataException(
                $"Recovery source {filename} cannot be retired before its database import is committed");

        operationOwnership.EnsureJournalPathIsExclusive();

        using var manifestConnection = await cf.OpenConnectionAsync();
        // Keep the approved physical relations pinned until the last filesystem
        // transition, not just while querying the manifest.
        using var retirementTx = manifestConnection.BeginTransaction(IsolationLevel.ReadCommitted);
        await shareRepo.LockRetirementRoutesAsync(manifestConnection,retirementTx);
        if(marker.Origins != await RecoveryJournalOrigins.DestinationAsync(shareRepo,manifestConnection,retirementTx,marker.Origins))
            throw new InvalidDataException("Financial tables changed before journal retirement; preserve the source and marker");
        await shareRepo.PinRecoveryLedgerAsync(manifestConnection,retirementTx,default,marker.Ledger);
        await shareRepo.LockRecoveryManifestAsync(manifestConnection,retirementTx,marker.FileHash,Path.GetFileName(filename),marker.RecordCount);
        var manifestExists = await shareRepo.HasMatchingRecoveryImportAsync(
            manifestConnection, marker.FileHash, Path.GetFileName(filename),
            marker.RecordCount, CancellationToken.None, marker.Ledger);
        if(!manifestExists)
            throw new InvalidDataException(
                $"PostgreSQL cannot prove the committed recovery import for {filename} " +
                $"[{marker.FileHash}] with {marker.RecordCount} records. Preserve the source " +
                $"and marker {importState.Filename}; refusing destructive retirement.");

        using var source = operationOwnership.TryOpenRecoveryEntry(filename,
            FileAccess.Read, FileShare.Read | FileShare.Delete,
            FileOptions.SequentialScan, "Committed recovery source");
        using var archive = operationOwnership.TryOpenRecoveryEntry(
            marker.ArchiveFilename, FileAccess.Read,
            FileShare.Read | FileShare.Delete, FileOptions.SequentialScan,
            "Committed recovery archive");
        var sourceExists = source != null;
        var archiveExists = archive != null;
        CheckDurableArchive(marker,archiveExists);

        if(sourceExists == archiveExists)
            throw new IOException(sourceExists
                ? $"Both recovery source {filename} and archive target " +
                  $"{marker.ArchiveFilename} exist"
                : $"Neither committed recovery source {filename} nor its recorded archive " +
                  $"{marker.ArchiveFilename} exists");

        var retainedFilename = sourceExists ? filename : marker.ArchiveFilename;
        var retained = source ?? archive;
        var validatedIdentity = RecoveryJournalFileIdentity.ReadStable(retained);
        var anchorMustRemain = marker.Phase <
            ShareRecoveryImportState.ImportPhase.AnchorRetirementAuthorised;
        var obligations=new RecoveryJournalOrigins.Obligations {Beam=marker.Ledger.StartsWith("beam:",StringComparison.Ordinal)};
        var mergedApprovalRequired=false;
        var validatedTail = await ValidateCommittedRecoveryFileAsync(retained,
            retainedFilename, marker, configuredSource, anchorMustRemain,
            s=>{ obligations.Observe(s); mergedApprovalRequired |= RequiresMergedApproval(s,true); });
        // A manifest proves the import transaction committed, not that a later
        // repair/restore preserved every direct-coinbase candidate. Keep the
        // journal if its immutable finder or transaction evidence vanished.
        retained.Seek(0, SeekOrigin.Begin);
        using(var evidenceReader = new StreamReader(retained, new UTF8Encoding(false),
                  true, 1024, leaveOpen: true))
            await ProcessRecoveryRecordsAsync(evidenceReader, async shares =>
            {
                foreach(var share in shares.Where(s => s.BlockType ==
                            BitcoinDirectCoinbaseSettlement.BlockType))
                {
                    if(!await CommittedDirectEvidenceMatchesAsync(manifestConnection,
                           retirementTx, share))
                        throw new InvalidDataException("Committed direct BCH block evidence differs from its recovery source; preserve the journal and reconcile the block row");
                }
            }, requireConfiguredPool: false);
        if(mergedApprovalRequired && cf is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding:false })
            await WalletLedger.PinMergedApprovalAsync(manifestConnection,retirementTx,clusterConfig.Persistence?.Postgres?.MergedMiningLedger,
                MergedRecoveryScope(obligations),default);
        await RecoveryJournalOrigins.RequireCoverageAsync(shareRepo,manifestConnection,retirementTx,marker.Origins,obligations);

        if(!marker.TerminalSequence.HasValue)
            marker = importState.RecordTerminalState(marker,
                validatedTail.Sequence, validatedTail.FrameDigest,
                configuredSource && validatedTail.IsChainedFormat);

        if(sourceExists)
        {
            RecoveryArchiveMoveCheckpoint();
            await LedgerNamespaceGuard.VerifyAsync(manifestConnection,retirementTx,default);
            importState.EnsureCurrent(marker);
            operationOwnership.EnsureJournalPathIsExclusive();
            MoveRecoveryEntry(operationOwnership, filename,
                marker.ArchiveFilename);
            using var archived = operationOwnership.TryOpenRecoveryEntry(
                marker.ArchiveFilename, FileAccess.Read,
                FileShare.Read | FileShare.Delete, FileOptions.SequentialScan,
                "Committed recovery archive");
            if(archived == null)
                throw new IOException(
                    $"Recovery archive {marker.ArchiveFilename} disappeared after rename");
            var archivedIdentity = RecoveryJournalFileIdentity.ReadStable(archived);

            if(archivedIdentity != validatedIdentity)
                throw new InvalidDataException(
                    $"Recovery source {filename} was replaced while it was being retired. " +
                    $"The committed marker remains at {importState.Filename}; preserve the " +
                    "archive and surrounding storage for reconciliation.");

            operationOwnership.EnsureJournalPathIsExclusive();
        }

        // Re-read the still-open, non-writable file object after the rename. This catches a
        // same-inode modification between the initial check and retirement as well as a pathname
        // replacement (which is independently caught by the identity comparison above).
        await ValidateCommittedRecoveryFileAsync(retained,
            marker.ArchiveFilename, marker, configuredSource,
            anchorMustRemain);

        if(marker.Phase == ShareRecoveryImportState.ImportPhase.Committed)
        {
            // Persist the source rename before authorising retirement of its independent anchor.
            // If this sync fails, the committed marker remains and recovery repeats validation.
            SyncRecoveryDirectory(operationOwnership,
                Path.GetDirectoryName(filename)!);
            marker = importState.MarkArchiveDurable(marker);
        }

        if(marker.Phase == ShareRecoveryImportState.ImportPhase.ArchiveDurable)
            marker = importState.AuthoriseAnchorRetirement(marker);

        if(marker.Phase ==
           ShareRecoveryImportState.ImportPhase.AnchorRetirementAuthorised)
        {
            // The durable authorisation makes an already-absent anchor an idempotent completed
            // step on resume. Revalidate the archived content and recorded tail before removal.
            await ValidateCommittedRecoveryFileAsync(retained,
                marker.ArchiveFilename, marker, configuredSource, false);
            operationOwnership.EnsureJournalPathIsExclusive();
            importState.EnsureCurrent(marker);

            if(configuredSource && marker.TerminalAnchorRequired)
                RecoveryTerminalStateRemove();

            RecoveryAnchorRemovedCheckpoint();
            marker = importState.MarkAnchorRetired(marker);
        }

        // The anchor-retired marker is the last object removed. Its own directory sync makes
        // the completed retirement durable and prevents a stale marker from being resurrected.
        if(marker.Phase == ShareRecoveryImportState.ImportPhase.AnchorRetired)
        {
            await LedgerNamespaceGuard.VerifyAsync(manifestConnection,retirementTx,default);
            importState.EnsureCurrent(marker);
            importState.RemoveAfterRetirement();
        }
        return marker.ArchiveFilename;
    }

    internal static async Task<bool> CommittedDirectEvidenceMatchesAsync(
        IDbConnection connection, IDbTransaction tx, Share share)
    {
        // JSONB is normalized by PostgreSQL; textual comparison would reject
        // an intact import. Hold the row lock until journal retirement ends.
        const string match = @"SELECT 1 FROM blocks
            WHERE poolid = @PoolId AND hash = @BlockHash AND type = @BlockType
              AND blockheight = @BlockHeight AND settlementmode = @SettlementMode
              AND miner IS NOT DISTINCT FROM @Miner
              AND transactionconfirmationdata IS NOT DISTINCT FROM @TransactionConfirmationData
              AND grossrewardsatoshis = @GrossRewardSatoshis
              AND directminerrewardsatoshis = @DirectMinerRewardSatoshis
              AND directminerscriptpubkey = @DirectMinerScriptPubKey
              AND directrecipientoutputs = CAST(@DirectRecipientOutputs AS jsonb)
              AND directsubmissionblock IS NOT DISTINCT FROM @DirectSubmissionBlock
            FOR UPDATE";
        return await connection.QuerySingleOrDefaultAsync<int>(match,share,tx) == 1;
    }

    private async Task<int> ProcessRecoveryRecordsAsync(StreamReader reader,
        Func<IList<Share>, Task> processBatch,
        bool requireConfiguredPool = true)
    {
        const int bufferSize = 100;
        var shares = new List<Share>(bufferSize);
        var recordCount = 0;
        var lineNumber = 0;
        using var lines = new BoundedLineReader(reader,
            MaxRecoveryRecordLineLength,
            "Recovery journal recovery import source",
            " Preserve it for reconciliation.");

        while(true)
        {
            var line = lines.ReadLine();

            if(line == null)
                break;

            lineNumber++;

            if(string.IsNullOrWhiteSpace(line))
                continue;

            line = line.Trim();

            if(line.StartsWith("#"))
                continue;

            Share share;

            try
            {
                share = JsonConvert.DeserializeObject<Share>(line,
                    jsonSerializerSettings);
            }

            catch(JsonException ex)
            {
                throw new InvalidDataException(
                    $"Unable to parse recovery record at line {lineNumber}", ex);
            }

            if(share == null)
                throw new InvalidDataException(
                    $"Recovery record at line {lineNumber} is null");

            if(share.RelayRouteDisputed)
                throw new InvalidDataException("Disputed merged relay route requires independent reconciliation; refusing financial import");

            ValidateRecoveryRecordLength(share, line,
                $"Recovery record at line {lineNumber}");

            if(requireConfiguredPool &&
               (share.PoolId == null || !pools.ContainsKey(share.PoolId)))
            {
                var poolId = JsonConvert.SerializeObject(share.PoolId);
                throw new InvalidDataException(
                    $"Recovery record at line {lineNumber} references unconfigured pool ID {poolId}. " +
                    "Add the exact historical pool ID to the recovery configuration and review " +
                    "the journal before retrying; no recovery records were imported.");
            }

            if(requireConfiguredPool)
            {
                if(share.BeamJournalOutcome.HasValue && (pools[share.PoolId].Template is not BeamCoinTemplate ||
                   !share.IsBlockCandidate || !string.IsNullOrEmpty(share.AccountingId) ||
                   !Stratum.ProofHex.IsExact(share.BlockHash,Blockchain.Beam.BeamConstants.SolutionSize + Blockchain.Beam.BeamConstants.NonceSize) ||
                   !ValidBeamOutcomeMarker(share)))
                    throw new InvalidDataException("Invalid Beam recovery outcome: retain the journal for reconciliation");
                if(share.IsBlockCandidate && string.IsNullOrEmpty(share.BlockHash) &&
                    Stratum.ProofHex.IsExact(share.TransactionConfirmationData,64) &&
                    pools[share.PoolId].Template is null or BeamCoinTemplate)
                    throw new InvalidDataException("Cannot safely import an unbound legacy candidate digest without proof attribution; preserve the journal and reconcile with the original pool template and wallet");
                if(pools[share.PoolId].Template is not BeamCoinTemplate && share.IsBlockCandidate &&
                    (share.BlockType == Blockchain.Beam.BeamConstants.UncertainBlockType ||
                     (Stratum.ProofHex.IsExact(share.BlockHash, Blockchain.Beam.BeamConstants.SolutionSize + Blockchain.Beam.BeamConstants.NonceSize) &&
                      share.TransactionConfirmationData == share.BlockHeight.ToString(CultureInfo.InvariantCulture))))
                    throw new InvalidDataException("A Beam candidate requires the original Beam pool template for receipt-safe recovery; no records imported");
                try
                {
                    if(share.BlockType == BitcoinDirectCoinbaseSettlement.BlockType ||
                        share.SettlementMode == BitcoinDirectCoinbaseSettlement.Mode)
                        BitcoinCashDirect.VerifyJournalBinding(pools[share.PoolId], share.Miner);
                    ShareAccounting.ValidateReplayHorizon(share,
                        clock.Now, clusterConfig.PaymentProcessing?
                            .ShareAccountingRetentionDays ?? 30);
                    ShareAccounting.ValidateAndFlatten(share, pools);
                }
                catch(Exception ex) when(ex is InvalidDataException or
                    ArgumentException)
                {
                    if(share.BlockType == BitcoinDirectCoinbaseSettlement.BlockType ||
                        share.SettlementMode == BitcoinDirectCoinbaseSettlement.Mode)
                        logger.Error("Direct coinbase recovery refused; verify the original chain, finder and block evidence");
                    throw new InvalidDataException(
                        $"Recovery record at line {lineNumber} has invalid or incomplete share-accounting evidence; preserve the journal and correct the deployment before retrying",
                        ex);
                }
            }

            share.ImportedRecordDigest = RecordDigest(line);
            shares.Add(share);

            if(shares.Count < bufferSize)
                continue;

            await processBatch(shares);
            recordCount += shares.Count;
            shares.Clear();
        }

        if(shares.Count > 0)
        {
            await processBatch(shares);
            recordCount += shares.Count;
        }

        return recordCount;
    }

    private static void ValidateRecoveryRecordLength(Share share,
        string record, string description)
    {
        ArgumentNullException.ThrowIfNull(share);
        ArgumentNullException.ThrowIfNull(record);

        var maximum = string.Equals(share.BlockType,
                BitcoinDirectCoinbaseSettlement.BlockType,
                StringComparison.Ordinal) &&
            string.Equals(share.SettlementMode,
                BitcoinDirectCoinbaseSettlement.Mode,
                StringComparison.Ordinal)
            ? MaxRecoveryRecordLineLength
            : MaxOrdinaryRecoveryRecordLineLength;

        if(record.Length > maximum)
            throw new InvalidDataException(
                $"{description} exceeds the {maximum}-character limit for its record type");
    }

    private void NotifyAdminOnPolicyFallback()
    {
        if(clusterConfig.Notifications?.Admin?.Enabled == true &&
           !notifiedAdminOnPolicyFallback)
        {
            notifiedAdminOnPolicyFallback = true;

            messageBus.SendMessage(new AdminNotification("Share Recorder Policy Fallback",
                $"The Share Recorder's Policy Fallback has been engaged. Check share recovery file {recoveryFilename}.",
                AdminNotificationImportance.FinancialOrSecurity));
        }
    }

    private void NotifyAdminOnPolicyFallbackSafely()
    {
        try
        {
            NotifyAdminOnPolicyFallback();
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ShareRecorder.NotifyAdminOnPolicyFallbackSafely", failure: ex);
        }
    }

    private void BuildFaultHandlingPolicy()
    {
        // retry with increasing delay (1s, 2s, 4s etc)
        var retry = Policy
            .Handle<DbException>()
            .Or<SocketException>()
            .Or<TimeoutException>()
            .WaitAndRetryAsync(RetryCount, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)),
                OnPolicyRetry);

        // after retries failed several times, break the circuit and fall through to
        // fallback action for one minute, not attempting further retries during that period
        var breaker = Policy
            .Handle<DbException>()
            .Or<SocketException>()
            .Or<TimeoutException>()
            .CircuitBreakerAsync(2, TimeSpan.FromMinutes(1));

        var fallback = Policy
            .Handle<DbException>()
            .Or<SocketException>()
            .Or<TimeoutException>()
            .FallbackAsync(OnExecutePolicyFallbackAsync, OnPolicyFallbackAsync);

        var fallbackOnBrokenCircuit = Policy
            .Handle<BrokenCircuitException>()
            .FallbackAsync(OnExecutePolicyFallbackAsync,
                OnBrokenCircuitFallbackAsync);

        faultPolicy = Policy.WrapAsync(
            fallbackOnBrokenCircuit,
            Policy.WrapAsync(fallback, breaker, retry));
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        try
        {
            await StopCoreAsync(ct);
        }
        catch
        {
            // Unit fixtures run several intentional process-fatal paths inside one test host.
            // Production ownership is deliberately retained until process exit on these paths;
            // the compatibility constructors release only their test-scoped lock for cleanup.
            if(recoveryPathOwnership is TestShareRecoveryPathOwnership)
                ReleaseRecorderRecoveryOwnership();
            throw;
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        var retainOwnershipUntilProcessExit = false;
        try
        {
            BeginShutdown();
            Interlocked.Exchange(ref shareSubscription, null)?.Dispose();
            Volatile.Read(ref persistenceQueueWriter)?.TryComplete();
            Volatile.Read(ref emergencyJournalQueueWriter)?.TryComplete();

            // The caller token can end the database-drain phase early, but it must not cancel the
            // reserved recovery/evidence phase. Transaction recovery and deferred fatal handling
            // share one later deadline instead of each receiving a fresh 15-second allowance.
            using var recoveryCompletion = new CancellationTokenSource();
            var recoveryDeadlineStarted = false;
            using var databaseDrain = CancellationTokenSource.CreateLinkedTokenSource(ct);
            databaseDrain.CancelAfter(ShutdownPersistenceDrainTimeout);

            try
            {
                if(ExecuteTask != null)
                    await ExecuteTask.WaitAsync(databaseDrain.Token);
            }
            catch(OperationCanceledException) when(databaseDrain.IsCancellationRequested)
            {
                // Reserve the remainder of the host/systemd shutdown window for accounting
                // recovery. The queue worker catches this cancellation and force-flushes its
                // complete unresolved registry to the journal before StopAsync may finish.
                persistenceDrainCancellation.Cancel();
                recoveryCompletion.CancelAfter(ShutdownRecoveryCompletionTimeout);
                recoveryDeadlineStarted = true;

                if(ExecuteTask != null)
                {
                    try
                    {
                        await ExecuteTask.WaitAsync(recoveryCompletion.Token);
                    }
                    catch(OperationCanceledException ex) when(
                        recoveryCompletion.IsCancellationRequested)
                    {
                        // WaitAsync cancelled only this wait. The persistence worker may still
                        // unwind into shutdown journalling or fatal-evidence publication, so keep
                        // its native recovery owner before awaiting any further failure handling.
                        retainOwnershipUntilProcessExit = true;
                        var unresolved = failStopCoordinator.BeginFailStopAndCapture(
                            ProcessExitCodes.UnreconciledShareDurabilityLoss,
                            () => SnapshotUnresolvedShares());
                        await recoveryFailureHandler.StopClusterForUncertainCommitAsync(
                            unresolved, recoveryFilename, new TimeoutException(
                                "The share-persistence transaction did not stop within the bounded " +
                                "post-cancellation recovery window; its database outcome is uncertain",
                                ex));
                        throw new TimeoutException(
                            "The share-persistence transaction exceeded the shared shutdown deadline",
                            ex);
                    }
                }
            }

            if(!recoveryDeadlineStarted)
                recoveryCompletion.CancelAfter(ShutdownRecoveryCompletionTimeout);

            await base.StopAsync(recoveryCompletion.Token);

            Task deferredHandling = null;
            lock(deferredFailStopGate)
            {
                if(deferredFailStopHandling.Count > 0 || beamIntake.Count > 0)
                    deferredHandling = Task.WhenAll(deferredFailStopHandling.Concat(beamIntake).ToArray());
            }

            try
            {
                if(deferredHandling != null)
                    await deferredHandling.WaitAsync(recoveryCompletion.Token);
            }
            catch(OperationCanceledException ex) when(
                recoveryCompletion.IsCancellationRequested)
            {
                // The evidence task may still be mutating the retained recovery directory.
                // Releasing ownership here would permit a replacement process to race it, so
                // retain the native lock explicitly until this failed process exits.
                retainOwnershipUntilProcessExit = true;
                logger.Fatal("Deferred share-recovery evidence did not finish within the shared shutdown deadline; retaining recovery ownership until process exit.");
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Fatal, "ShareRecorder.StopCoreAsync", failure: ex);
                throw new TimeoutException(
                    "Deferred share-recovery evidence exceeded the shared shutdown deadline", ex);
            }
            catch(Exception ex)
            {
                // A faulted task is complete and no longer mutating the directory. Log the evidence
                // failure, release the recorder-owned lease in finally, and preserve the stop failure.
                logger.Fatal("Deferred share-recovery evidence failed during shutdown; preserve the recovery directory for operator investigation.");
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Fatal, "ShareRecorder.StopCoreAsync", failure: ex);
                throw;
            }
        }
        finally
        {
            var persistenceWorkerComplete = ExecuteTask == null || ExecuteTask.IsCompleted;
            bool deferredRecoveryComplete;
            lock(deferredFailStopGate)
                deferredRecoveryComplete = deferredFailStopHandling.Concat(beamIntake).All(x => x.IsCompleted);

            // A cancelled wait does not cancel its underlying worker. Release a recorder-scoped
            // native owner only after every task capable of mutating recovery evidence is proven
            // complete; otherwise the failed process retains ownership until it exits.
            if(!retainOwnershipUntilProcessExit && persistenceWorkerComplete &&
               deferredRecoveryComplete)
                ReleaseRecorderRecoveryOwnership();
        }
    }

    protected override Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            AcquireRecorderRecoveryOwnership();
            logger.Info(() => $"Online; recovery journal {recoveryFilename}");
            var queue = Channel.CreateBounded<QueuedShare>(new BoundedChannelOptions(
                PersistenceQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
            var emergencyQueue = Channel.CreateBounded<QueuedShare>(
                new BoundedChannelOptions(EmergencyJournalQueueCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false,
                });
            var primaryAccounting = new BoundedQueueAccounting<QueuedShare>(
                PersistenceQueueCapacity);
            var emergencyAccounting = new BoundedQueueAccounting<QueuedShare>(
                EmergencyJournalQueueCapacity);
            Volatile.Write(ref persistenceQueueAccounting, primaryAccounting);
            Volatile.Write(ref emergencyJournalQueueAccounting,
                emergencyAccounting);
            var processing = ObservePersistenceQueuesAsync(
                RunPersistenceQueuesAsync(queue, emergencyQueue,
                    primaryAccounting, emergencyAccounting));

            SignalStartupReady();
            return processing;
        }

        catch(Exception ex)
        {
            SignalStartupFailure(ex);
            return Task.FromException(ex);
        }
    }

    private static async Task ObservePersistenceQueuesAsync(Task processing)
    {
        try
        {
            await processing;
            logger.Info(() => "Offline");
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Fatal, "ShareRecorder.ObservePersistenceQueuesAsync", failure: ex);
            logger.Fatal("Share persistence queues terminated due to error; mining is stopping. Preserve PostgreSQL and recovery evidence.");
            throw;
        }
    }

    private async Task RunPersistenceQueuesAsync(Channel<QueuedShare> queue,
        Channel<QueuedShare> emergencyQueue,
        BoundedQueueAccounting<QueuedShare> primaryAccounting,
        BoundedQueueAccounting<QueuedShare> emergencyAccounting)
    {
        var subscription = messageBus.Listen<Share>()
            .Where(x => x != null)
            .Subscribe(share => EnqueueShare(queue, emergencyQueue,
                    primaryAccounting, emergencyAccounting, share),
                ex =>
                {
                    queue.Writer.TryComplete(ex);
                    emergencyQueue.Writer.TryComplete(ex);
                },
                () =>
                {
                    queue.Writer.TryComplete();
                    emergencyQueue.Writer.TryComplete();
                });
        Volatile.Write(ref persistenceQueueWriter, queue.Writer);
        Volatile.Write(ref emergencyJournalQueueWriter,
            emergencyQueue.Writer);
        Interlocked.Exchange(ref shareSubscription, subscription)?.Dispose();

        try
        {
            var emergencyProcessing = ProcessEmergencyJournalQueueAsync(
                emergencyQueue.Reader, emergencyAccounting);

            try
            {
                await ProcessPersistenceQueueAsync(queue.Reader,
                    primaryAccounting, persistenceDrainCancellation.Token);
            }
            catch(OperationCanceledException) when(
                persistenceDrainCancellation.IsCancellationRequested)
            {
                // Establish the emergency writer's final durable outcome before snapshotting the
                // shared unresolved registry. This prevents a shutdown fallback from journalling
                // an item that the emergency writer has just committed independently.
                await emergencyProcessing;
                await JournalUnresolvedSharesOnShutdownAsync();
                return;
            }
            catch(TransactionCommitOutcomeUncertainException commitError)
            {
                QuiesceQueueIntake(subscription, queue, emergencyQueue,
                    commitError);
                await emergencyProcessing;
                try
                {
                    await recoveryFailureHandler.StopClusterForUncertainCommitAsync(
                        SnapshotUnresolvedShares(), recoveryFilename, commitError);
                }
                finally
                {
                    // Pending PPS responses must fault too, including shares not
                    // in the transaction whose commit response was lost.
                    foreach(var item in unresolvedShares.Values)
                        item.JournalCompletion?.TrySetException(commitError);
                }
                throw;
            }
            catch(Exception pipelineError)
            {
                QuiesceQueueIntake(subscription, queue, emergencyQueue,
                    pipelineError);
                await emergencyProcessing;
                await JournalUnresolvedSharesAfterPipelineFailureAsync(
                    pipelineError);
                throw;
            }

            await emergencyProcessing;
        }
        finally
        {
            Interlocked.CompareExchange(ref shareSubscription, null,
                subscription)?.Dispose();
            Volatile.Write(ref persistenceQueueWriter, null);
            Volatile.Write(ref emergencyJournalQueueWriter, null);
        }
    }

    private void QuiesceQueueIntake(IDisposable subscription,
        Channel<QueuedShare> queue, Channel<QueuedShare> emergencyQueue,
        Exception error)
    {
        failStopCoordinator.BeginFailStop(ProcessExitCodes.GeneralFailure);
        Interlocked.CompareExchange(ref shareSubscription, null,
            subscription)?.Dispose();
        queue.Writer.TryComplete(error);
        emergencyQueue.Writer.TryComplete();
    }

    private void EnqueueShare(Channel<QueuedShare> queue,
        Channel<QueuedShare> emergencyQueue,
        BoundedQueueAccounting<QueuedShare> primaryAccounting,
        BoundedQueueAccounting<QueuedShare> emergencyAccounting, Share share)
    {
        if(share.BeamOriginReceipt)
        {
            AdmitBeamOrigin(share);
            return;
        }
        var requiresDurability = ShareAccounting.HasPpsLiability(share) ||
            (share.BlockOnly && share.IsBlockCandidate && share.BlockType == Blockchain.Beam.BeamConstants.UncertainBlockType &&
                Blockchain.Beam.BeamDeferredCredit.IsPending(share.TransactionConfirmationData));
        // A mixed-scheme relay sender records PPS envelopes locally. Leave its
        // ordinary statistical traffic to the receiver to avoid duplicate rows.
        if(clusterConfig.ShareRelay != null && !requiresDurability)
            return;

        var queued = new QueuedShare(
            Interlocked.Increment(ref nextQueuedShareId), share);
        queued.RequiresDurableAcknowledgement = requiresDurability;
        unresolvedShares[queued.Id] = queued;
        if(queued.RequiresDurableAcknowledgement)
            SetDurableAdmission(queued);
        else
            share.SetPersistenceAdmission(Task.CompletedTask);

        if(primaryAccounting.TryWrite(queue.Writer, queued))
            return;

        var saturation = new IOException(
            $"The bounded share-persistence queue reached its {PersistenceQueueCapacity}-share limit");
        var journalCompletion = queued.JournalCompletion ?? SetDurableAdmission(queued);

        if(emergencyAccounting.TryWrite(emergencyQueue.Writer, queued))
            return;

        var journalError = new IOException(
            $"The bounded emergency recovery-journal queue reached its " +
            $"{EmergencyJournalQueueCapacity}-share limit");
        journalCompletion.TrySetException(journalError);

        throw new SharePersistenceBacklogFailureException(
            () => FailStopUnresolvedSharesAsync(saturation, journalError),
            journalError);
    }

    private static TaskCompletionSource SetDurableAdmission(QueuedShare queued)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = completion.Task.ContinueWith(task => _ = task.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        queued.JournalCompletion = completion;
        queued.Share.SetPersistenceAdmission(completion.Task);
        return completion;
    }

    private async Task ProcessEmergencyJournalQueueAsync(
        ChannelReader<QueuedShare> reader,
        BoundedQueueAccounting<QueuedShare> accounting)
    {
        const int batchSize = 250;
        var batch = new List<QueuedShare>(batchSize);

        while(await reader.WaitToReadAsync(CancellationToken.None))
        {
            batch.Clear();
            while(batch.Count < batchSize &&
                  accounting.TryRead(reader, out var queued))
                batch.Add(queued);

            if(batch.Count == 0)
                continue;

            try
            {
                // One force-flushed chained frame and terminal-anchor update accounts for the
                // whole drained set. This preserves the same atomic recovery boundary while
                // avoiding two fsync operations for every individual overflow share.
                var invalid = await QuarantineInvalidJournalItemsAsync(batch);
                var valid = batch.Where(x => !invalid.Contains(x.Id)).Select(x => x.Share).ToArray();
                if(valid.Length > 0)
                    await WriteRecoveryJournalAsync(valid);
                if(invalid.Count > 0)
                    persistenceQueueWriter?.TryComplete(new InvalidDataException("Invalid share-accounting evidence quarantined during queue overflow"));

                foreach(var item in batch)
                {
                    unresolvedShares.TryRemove(item.Id, out _);
                    item.JournalCompletion?.TrySetResult();
                }

                NotifyAdminOnPolicyFallbackSafely();
                logger.Warn(
                    "Persisted {0} share(s) through the bounded emergency recovery-journal writer because the primary persistence queue was full",
                    batch.Count);
            }
            catch(Exception journalError)
            {
                var saturation = new IOException(
                    "The primary share-persistence queue was saturated");
                await FailStopUnresolvedSharesAsync(saturation, journalError);

                foreach(var item in batch)
                    item.JournalCompletion?.TrySetException(journalError);

                throw;
            }
        }
    }

    private async Task ProcessPersistenceQueueAsync(ChannelReader<QueuedShare> reader,
        BoundedQueueAccounting<QueuedShare> accounting, CancellationToken ct)
    {
        const int batchSize = 250;
        var batch = new List<QueuedShare>(batchSize);
        var batchStarted = DateTime.UtcNow;

        while(await reader.WaitToReadAsync(ct))
        {
            while(accounting.TryRead(reader, out var queued))
            {
                if(queued.Share.BlockOnly)
                {
                    // Preserve the prior immediate candidate lane: a candidate must not wait
                    // for an earlier partial ordinary-share batch to fill or flush.
                    await PersistQueuedSharesAsync(new[] { queued }, ct);
                    continue;
                }

                if(batch.Count == 0)
                    batchStarted = DateTime.UtcNow;

                batch.Add(queued);

                if(batch.Count >= batchSize)
                {
                    await PersistQueuedSharesAsync(batch.ToArray(), ct);
                    batch.Clear();
                    batchStarted = DateTime.UtcNow;
                }
            }

            if(batch.Count == 0)
                continue;

            var remaining = TimeSpan.FromSeconds(5) -
                (DateTime.UtcNow - batchStarted);

            // PPS responses await durable liabilities. Flush the currently available
            // batch without imposing the statistical-share dwell timer on miners.
            if(remaining > TimeSpan.Zero && !batch.Any(x => x.RequiresDurableAcknowledgement && !x.Share.IsRelayed))
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(remaining);

                try
                {
                    if(await reader.WaitToReadAsync(wait.Token))
                        continue;
                }
                catch(OperationCanceledException) when(
                    !ct.IsCancellationRequested && wait.IsCancellationRequested)
                {
                    // The batch dwell deadline expired. The only channel waiter was cancelled
                    // and observed before this partial batch is persisted.
                }
            }

            await PersistQueuedSharesAsync(batch.ToArray(), ct);
            batch.Clear();
            batchStarted = DateTime.UtcNow;
        }

        if(batch.Count > 0)
            await PersistQueuedSharesAsync(batch, ct);
    }

    private async Task PersistQueuedSharesAsync(IReadOnlyCollection<QueuedShare> queued,
        CancellationToken ct)
    {
        try
        {
            await PersistSharesAsync(queued.Select(x => x.Share).ToArray(), ct);
        }
        catch(InvalidDataException ex)
        {
            if(queued.Count == 1)
            {
                if(queued.Single().RequiresDurableAcknowledgement)
                    queued.Single().JournalCompletion?.TrySetException(ex);
                ex.Data[InvalidQueuedShareIdsKey] = new[] { queued.Single().Id };
                throw;
            }

            // Isolate deterministic accounting/configuration failures so one hostile or corrupt
            // record cannot strand the other records in a valid persistence batch. Successful
            // siblings are committed and removed normally; only rejected evidence is quarantined.
            var rejected = new List<long>();
            var failures = new List<Exception>();
            foreach(var item in queued.OrderBy(x => x.Id))
            {
                try
                {
                    await PersistQueuedSharesAsync(new[] { item }, ct);
                }
                catch(InvalidDataException itemError)
                {
                    rejected.Add(item.Id);
                    failures.Add(itemError);
                }
            }

            // A batch-level constraint can disappear after deterministic one-record replay
            // (for example, ordering around a concurrently committed idempotency receipt). If
            // every record then commits successfully, the original batch error is resolved and
            // must not trigger a false fail-stop with nothing left to journal.
            if(rejected.Count == 0)
                return;

            var isolated = new InvalidDataException(
                $"Rejected {rejected.Count} invalid share-accounting record(s); " +
                "valid siblings were committed independently",
                new AggregateException(failures));
            isolated.Data[InvalidQueuedShareIdsKey] = rejected.ToArray();
            throw isolated;
        }
        catch(TransactionCommittedCleanupException)
        {
            // Commit completed before provider cleanup failed. Remove this exact batch before
            // the outer durability boundary snapshots or journals anything; replaying it would
            // duplicate share and potentially block accounting.
            foreach(var item in queued)
            {
                unresolvedShares.TryRemove(item.Id, out _);
                item.JournalCompletion?.TrySetResult();
            }

            throw;
        }
        catch(Exception error)
        {
            foreach(var item in queued.Where(x => x.RequiresDurableAcknowledgement))
                item.JournalCompletion?.TrySetException(error);
            throw;
        }

        foreach(var item in queued)
        {
            unresolvedShares.TryRemove(item.Id, out _);
            item.JournalCompletion?.TrySetResult();
        }
    }

    private async Task JournalUnresolvedSharesOnShutdownAsync()
    {
        var unresolved = SnapshotUnresolvedShares();

        if(unresolved.Length == 0)
            return;

        var databaseError = new TimeoutException(
            "The hosted-service shutdown deadline expired before PostgreSQL drained the admitted share backlog");

        try
        {
            var invalid = await QuarantineInvalidJournalItemsAsync(unresolvedShares.Values.ToArray());
            var valid = unresolvedShares.Values.Where(x => !invalid.Contains(x.Id)).OrderBy(x => x.Id).Select(x => x.Share).ToArray();
            if(valid.Length > 0)
                await WriteRecoveryJournalAsync(valid);
            NotifyAdminOnPolicyFallbackSafely();

            foreach(var item in unresolvedShares.ToArray())
            {
                if(unresolvedShares.TryRemove(item.Key, out var removed))
                    removed.JournalCompletion?.TrySetResult();
            }
        }
        catch(Exception journalError)
        {
            await FailStopUnresolvedSharesAsync(databaseError, journalError);
            throw;
        }
    }

    private async Task<string> WriteAccountingQuarantineAsync(IList<Share> shares)
    {
        if(shares.Count == 0)
            throw new ArgumentException("A quarantine must contain evidence", nameof(shares));

        var directory = Path.GetDirectoryName(recoveryFilename)!;
        var quarantine = Path.Combine(directory,
            $"{Path.GetFileName(recoveryFilename)}.quarantine-" +
            $"{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Guid.NewGuid():N}");
        var temporary = $"{quarantine}.tmp";

        try
        {
            await using(var stream = recoveryPathOwnership.OpenRecoveryEntry(
                temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                FileOptions.Asynchronous | FileOptions.WriteThrough,
                "Share-accounting quarantine temporary"))
            {
                var payload = BuildRecoveryJournalPayload(shares, true, 1,
                    EmptyFrameDigest);
                await AppendRecoveryJournalAsync(stream, payload.Bytes,
                    RecoveryJournalFlush);
                stream.Position = 0;
                _ = ValidateRecoveryJournalDetailed(stream, temporary);
            }

            MoveRecoveryEntry(recoveryPathOwnership, temporary, quarantine);
            SyncRecoveryDirectory(recoveryPathOwnership, directory);
            return quarantine;
        }
        finally
        {
            try
            {
                recoveryPathOwnership.DeleteRecoveryEntry(temporary);
            }
            catch
            {
                // Preserve the original durability failure.
            }
        }
    }

    private static HashSet<long> GetInvalidQueuedShareIds(Exception error)
    {
        if(error.Data[InvalidQueuedShareIdsKey] is IEnumerable<long> values)
            return values.ToHashSet();

        return new HashSet<long>();
    }

    // Offline -rs deliberately has no live fee configuration. Validate before
    // recovery admission, including siblings that never got a database attempt.
    private void ValidateLiveJournalEvidence(Share share)
    {
        ShareAccounting.ValidateReplayHorizon(share, clock.Now, clusterConfig.PaymentProcessing?.ShareAccountingRetentionDays ?? 30);
        foreach(var projection in ShareAccounting.ValidateAndFlatten(share, pools))
            if(!string.IsNullOrEmpty(projection.AccountingId))
                ShareAccounting.CreatePpsCredit(pools[projection.PoolId], projection, false);
    }

    private Dictionary<long,InvalidDataException> InvalidJournalItems(IEnumerable<QueuedShare> items)
    {
        var errors = new Dictionary<long,InvalidDataException>();
        foreach(var item in items)
        {
            try { ValidateLiveJournalEvidence(item.Share); }
            catch(InvalidDataException ex) { errors.Add(item.Id, ex); }
        }
        return errors;
    }

    private async Task<HashSet<long>> QuarantineInvalidJournalItemsAsync(IReadOnlyCollection<QueuedShare> items)
    {
        var errors = InvalidJournalItems(items);
        if(errors.Count != 0)
        {
            var rejected = items.Where(x => errors.ContainsKey(x.Id)).OrderBy(x => x.Id).ToArray();
            var path = await WriteAccountingQuarantineAsync(rejected.Select(x => x.Share).ToArray());
            foreach(var item in rejected)
                item.JournalCompletion?.TrySetException(errors[item.Id]);
            logger.Error("Quarantined {0} invalid share-accounting record(s) in {1}", rejected.Length, path);
        }
        return errors.Keys.ToHashSet();
    }

    private async Task JournalUnresolvedSharesAfterPipelineFailureAsync(
        Exception pipelineError)
    {
        var unresolved = SnapshotUnresolvedShares();
        if(unresolved.Length == 0)
        {
            await recoveryFailureHandler.StopClusterAfterJournalAsync(
                unresolved, recoveryFilename, pipelineError);
            return;
        }

        try
        {
            var rejectedIds = GetInvalidQueuedShareIds(pipelineError);
            var invalid = InvalidJournalItems(unresolvedShares.Values);
            rejectedIds.UnionWith(invalid.Keys);
            Share[] quarantinedShares = Array.Empty<Share>();
            string quarantineFilename = null;
            if(rejectedIds.Count > 0)
            {
                var rejected = unresolvedShares.Values
                    .Where(x => rejectedIds.Contains(x.Id))
                    .OrderBy(x => x.Id)
                    .ToArray();
                if(rejected.Length > 0)
                {
                    quarantinedShares = rejected.Select(x => x.Share).ToArray();
                    quarantineFilename = await WriteAccountingQuarantineAsync(
                        quarantinedShares);
                    pipelineError.Data[AccountingQuarantinePathKey] =
                        quarantineFilename;
                    logger.Error(() =>
                        $"Quarantined {rejected.Length} invalid share-accounting " +
                        $"record(s) in {quarantineFilename}; preserve this evidence for " +
                        "manual reconciliation");

                    foreach(var item in rejected)
                    {
                        unresolvedShares.TryRemove(item.Id, out _);
                        item.JournalCompletion?.TrySetException(invalid.TryGetValue(item.Id, out var error) ? error : pipelineError);
                    }
                }
            }

            var recoverable = SnapshotUnresolvedShares();
            if(recoverable.Length > 0)
                await WriteRecoveryJournalAsync(recoverable);
            NotifyAdminOnPolicyFallbackSafely();

            foreach(var item in unresolvedShares.ToArray())
            {
                if(unresolvedShares.TryRemove(item.Key, out var removed))
                    removed.JournalCompletion?.TrySetResult();
            }

            if(quarantinedShares.Length > 0)
                await recoveryFailureHandler.StopClusterAfterJournalAsync(
                    recoverable, recoveryFilename, quarantinedShares,
                    quarantineFilename, pipelineError);
            else
                await recoveryFailureHandler.StopClusterAfterJournalAsync(
                    recoverable, recoveryFilename, pipelineError);
        }
        catch(Exception journalError)
        {
            pipelineError.Data["RecoveryJournalException"] = journalError;
            await FailStopUnresolvedSharesAsync(pipelineError, journalError);
            throw new IOException(
                "An unexpected share-persistence failure was followed by recovery-journal failure",
                new AggregateException(pipelineError, journalError));
        }
    }

    private Share[] SnapshotUnresolvedShares(Share additional = null)
    {
        var shares = unresolvedShares.Values
            .OrderBy(x => x.Id)
            .Select(x => x.Share)
            .ToList();

        if(additional != null && !shares.Contains(additional))
            shares.Add(additional);

        return shares.ToArray();
    }

    private Task FailStopUnresolvedSharesAsync(Exception databaseError,
        Exception journalError)
    {
        persistenceDrainCancellation.Cancel();
        var captured = failStopCoordinator.BeginFailStopAndCapture(
            ProcessExitCodes.UnreconciledShareDurabilityLoss,
            () => unresolvedShares.Values.ToArray());
        var unresolved = captured
            .OrderBy(x => x.Id)
            .Select(x => x.Share)
            .ToArray();

        // The exclusive admission boundary is already closed and captured above. Move durable
        // fatal evidence and the bounded operator notification off the synchronous Stratum/Rx
        // publication thread while retaining an awaitable task for hosted queue processing.
        var handling = Task.Factory.StartNew(() =>
            {
                // A dedicated thread guarantees that fatal evidence can make progress even when
                // the shared pool is starved. Blocking the dedicated worker across asynchronous
                // notification I/O cannot consume a Stratum, Rx or general thread-pool worker.
                try
                {
                    recoveryFailureHandler.StopClusterAsync(unresolved,
                            recoveryFilename, databaseError, journalError)
                        .GetAwaiter().GetResult();
                }
                finally
                {
                    foreach(var queued in unresolvedShares.Values)
                        queued.JournalCompletion?.TrySetException(journalError);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        lock(deferredFailStopGate)
            deferredFailStopHandling.Add(handling);
        return handling;
    }

    private void AcquireRecorderRecoveryOwnership()
    {
        // Production preflight already owns the path for the process lifetime. Direct service
        // fixtures do not run preflight, so acquire exactly one recorder-scoped hold only when the
        // shared process hold is absent and balance only that hold during StopAsync.
        if(recoveryPathOwnership is not TestShareRecoveryPathOwnership &&
           recoveryPathOwnership.IsHeld)
            return;

        recoveryPathOwnership.Acquire();
        Volatile.Write(ref recorderRecoveryOwnershipHeld, 1);
    }

    private void ReleaseRecorderRecoveryOwnership()
    {
        if(Interlocked.Exchange(ref recorderRecoveryOwnershipHeld, 0) != 0)
            recoveryPathOwnership.Release();
    }

    private sealed class QueuedShare
    {
        public QueuedShare(long id, Share share)
        {
            Id = id;
            Share = share;
        }

        public long Id { get; }
        public Share Share { get; }
        public TaskCompletionSource JournalCompletion { get; set; }
        public bool RequiresDurableAcknowledgement { get; set; }
    }

    private sealed class SharePersistenceBacklogFailureException : IOException,
        IMiningAdmissionFailure
    {
        public SharePersistenceBacklogFailureException(
            Func<Task> failStop, Exception journalError) :
            base("The bounded share-persistence queue and recovery journal were both unavailable",
                journalError)
        {
            this.failStop = failStop ??
                throw new ArgumentNullException(nameof(failStop));
        }

        private readonly Func<Task> failStop;

        public Task HandleAfterAdmissionReleasedAsync() => failStop();
    }
}
