using Miningcore.Rpc;
using System.Collections.Concurrent;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Autofac;
using Autofac.Features.Metadata;
using Microsoft.Extensions.Hosting;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.BitcoinBlake2b;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using WalletLedger = Miningcore.Persistence.Postgres.Repositories.WalletLedger;
using BlockRepository = Miningcore.Persistence.Postgres.Repositories.BlockRepository;
using NLog;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments;

/// <summary>
/// Coin agnostic payment processor
/// </summary>
public class PayoutManager : ProcessStatusBackgroundService, IHostedLifecycleService
{
    public PayoutManager(ILifetimeScope lifetimeScope,
        IConnectionFactory cf,
        IBlockRepository blockRepo,
        IShareRepository shareRepo,
        IBalanceRepository balanceRepo,
        ClusterConfig clusterConfig,
        IMessageBus messageBus,
        IPayoutManagerLease payoutLease,
        IProcessStatus processStatus) : base(processStatus)
    {
        Contract.RequiresNonNull(lifetimeScope);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(messageBus);
        Contract.RequiresNonNull(payoutLease);

        this.lifetimeScope = lifetimeScope;
        this.cf = PgConnectionFactory.ForPayout(cf);
        this.blockRepo = blockRepo;
        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
        this.messageBus = messageBus;
        this.clusterConfig = clusterConfig;
        mergedRoutes=new ShareRelay.MergedRoutes(clusterConfig);
        this.payoutLease = payoutLease;
        subscribeToPoolStatus = true;

        interval = TimeSpan.FromSeconds(clusterConfig.PaymentProcessing.Interval > 0 ?
            clusterConfig.PaymentProcessing.Interval : 600);
    }

    internal PayoutManager(ILifetimeScope lifetimeScope,
        IConnectionFactory cf,
        IBlockRepository blockRepo,
        IShareRepository shareRepo,
        IBalanceRepository balanceRepo,
        ClusterConfig clusterConfig,
        IMessageBus messageBus,
        IPayoutManagerLease payoutLease,
        IProcessStatus processStatus,
        Func<CancellationToken, Task> executeOverride,
        bool subscribeToPoolStatus) :
        this(lifetimeScope, cf, blockRepo, shareRepo, balanceRepo, clusterConfig, messageBus,
            payoutLease, processStatus)
    {
        this.executeOverride = executeOverride;
        this.subscribeToPoolStatus = subscribeToPoolStatus;
    }

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();
    private readonly IBalanceRepository balanceRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly ILifetimeScope lifetimeScope;
    private readonly IShareRepository shareRepo;
    private readonly IMessageBus messageBus;
    private readonly TimeSpan interval;
    private readonly ConcurrentDictionary<string, IMiningPool> pools = new();
    // ExecuteAsync processes configured pools sequentially. The inspected
    // direct-settlement schema is database-global, so one process-lifetime
    // result is sufficient; do not access this cache from parallel pool work.
    private bool? directSettlementSchemaReady;
    private readonly ClusterConfig clusterConfig;
    private readonly ShareRelay.MergedRoutes mergedRoutes;
    private readonly IPayoutManagerLease payoutLease;
    private readonly Func<CancellationToken, Task> executeOverride;
    private readonly bool subscribeToPoolStatus;
    private readonly CompositeDisposable disposables = new();
    internal static readonly TimeSpan MergedParentShareSettlementDelay =
        TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan DirectSettlementReconciliationInterval =
        TimeSpan.FromHours(1);
    internal const int DirectSettlementReconciliationBatchSize = 64;
    internal const ulong DirectSettlementReconciliationDepth = 4_032;
    internal const int Blake2bOrphanReconciliationBatchSize = 64;
    // Two reviewed rolling maturity intervals. Keyset batches remain bounded;
    // older or already credited rewards require the operator recovery audit.
    internal const ulong Blake2bOrphanReconciliationDepth = BitcoinBlake2bReconciliationPolicy.RecoveryDepth;
    // ProcessPoolsAsync serializes pool cycles; never access this cursor cache
    // from concurrent classification work without adding synchronization.
    private readonly Dictionary<string, long> blake2bOrphanCursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> pearlReconciliationCursors = new(StringComparer.Ordinal);
    internal int AttachedPoolCount => pools.Count;

#if !DEBUG
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromMinutes(1);
#else
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromSeconds(15);
#endif

    public override async Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Defense in depth: a registration mistake must not acquire ownership or broadcast.
        if(clusterConfig.PaymentProcessing.Paused)
        {
            ProcessStatus.MarkFailed(ProcessExitCodes.ConfigurationRequiresOperator);
            throw new TrustedPoolStartupException("Cannot start the payout manager while cluster paymentProcessing.paused=true");
        }

        // Read-only preflight happens before durable ownership is acquired.
        await payoutLease.ValidateWalletControlAsync(ct);
        if(!await payoutLease.TryAcquireAsync(ct))
        {
            ProcessStatus.MarkFailed(payoutLease.RequiresRecovery
                ? ProcessExitCodes.PayoutOwnershipBlocked : ProcessExitCodes.GeneralFailure);
            var reason = payoutLease.AcquisitionFailure;

            throw new PoolStartupException(string.IsNullOrWhiteSpace(reason)
                ? "Another payout manager owns this PostgreSQL database, or a durable ownership marker remains after an unclean stop. " +
                  "Run exactly one payout/reconciliation processor per database. Clear a stale marker only after confirming the previous process is dead."
                : reason);
        }

        try
        {
            ct.ThrowIfCancellationRequested();

            // .NET 10 runs BackgroundService.ExecuteAsync entirely on a background thread.
            // Subscribe before StartAsync returns so immediate pool-online events cannot be lost.
            if(subscribeToPoolStatus)
            {
                disposables.Add(messageBus.Listen<PoolStatusNotification>()
                    .ObserveOn(TaskPoolScheduler.Default)
                    .Subscribe(OnPoolStatusNotification));
            }

            await base.StartAsync(ct);
        }

        catch
        {
            disposables.Dispose();
            await payoutLease.DisposeAsync();
            throw;
        }
    }

    // Quiesce wallet work at the start of host shutdown. Keep the witness alive
    // for the receiver and recorder until reverse-order StopAsync reaches us.
    Task IHostedLifecycleService.StoppingAsync(CancellationToken ct) => base.StopAsync(ct);
    Task IHostedLifecycleService.StartingAsync(CancellationToken ct) => Task.CompletedTask;
    Task IHostedLifecycleService.StartedAsync(CancellationToken ct) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppedAsync(CancellationToken ct) => Task.CompletedTask;

    public override async Task StopAsync(CancellationToken ct)
    {
        try
        {
            await base.StopAsync(ct);
        }

        finally
        {
            disposables.Dispose();
            await payoutLease.DisposeAsync();
        }
    }

    internal void AttachPool(IMiningPool pool)
    {
        pools.TryAdd(pool.Config.Id, pool);
    }

    private void OnPoolStatusNotification(PoolStatusNotification notification)
    {
        if(notification.Status == PoolStatus.Online)
            AttachPool(notification.Pool);
    }

    internal async Task ProcessPoolsAsync(CancellationToken ct)
    {
        foreach(var pool in pools.Values.ToArray().Where(x => x.Config.Enabled && x.Config.PaymentProcessing.Enabled))
        {
            var poolConfig = pool.Config;
            using var isolatedOperation = (pool as IIsolatedMiningPool)?.TryAcquireOperation();
            if(pool is IIsolatedMiningPool && isolatedOperation == null)
            {
                logger.Warn(() => $"Skipping payments for faulted pool {poolConfig.Id}; balances and liabilities are retained");
                continue;
            }

            logger.Info(() => $"Processing payments for pool {poolConfig.Id}");

            try
            {
                // Autofac owns disposable handlers. A short-lived scope releases its
                // references at the end of this cycle, including on failure.
                await using var payoutScope = lifetimeScope.BeginLifetimeScope();
                var family = HandleFamilyOverride(poolConfig.Template.Family, poolConfig);

                // resolve payout handler
                var handlerImpl = payoutScope.Resolve<IEnumerable<Meta<Lazy<IPayoutHandler, CoinFamilyAttribute>>>>()
                    .First(x => x.Value.Metadata.SupportedFamilies.Contains(family)).Value;

                var handler = handlerImpl.Value;
                await handler.ConfigureAsync(clusterConfig, poolConfig, ct);

                // resolve payout scheme
                var scheme = payoutScope.ResolveKeyed<IPayoutScheme>(poolConfig.PaymentProcessing.PayoutScheme);

                await UpdatePoolBalancesAsync(pool, poolConfig, handler, scheme, ct);
                await PayoutPoolBalancesAsync(pool, poolConfig, handler, ct);
            }

            catch(PayoutOutcomeUncertainException)
            {
                throw;
            }

            catch(InvalidOperationException ex)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.ProcessPoolsAsync", failure: ex.InnerException ?? ex, poolId: poolConfig.Id);
            }

            catch(AggregateException ex)
            {
                switch(ex.InnerException)
                {
                    case HttpRequestException httpEx:
                        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.ProcessPoolsAsync", failure: httpEx, poolId: poolConfig.Id);
                        break;

                    default:
                        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.ProcessPoolsAsync", failure: ex.InnerException ?? ex, poolId: poolConfig.Id);
                        break;
                }
            }

            catch(Exception ex)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.ProcessPoolsAsync", failure: ex, poolId: poolConfig.Id);
            }
        }

        await MaintainShareAccountingRetentionAsync(ct);
    }

    internal async Task MaintainShareAccountingRetentionAsync(
        CancellationToken ct)
    {
        if(!Program.RequiresShareAccountingPersistence(clusterConfig))
            return;

        var now = DateTime.UtcNow;
        var ppsPools = clusterConfig.Pools.Where(pool => pool.Enabled &&
            pool.PaymentProcessing?.Enabled == true &&
            pool.PaymentProcessing.PayoutScheme == PayoutScheme.PPS).ToArray();
        var replayDays = clusterConfig.PaymentProcessing?
            .ShareAccountingRetentionDays ?? 30;
        var pruneBatchSize = clusterConfig.PaymentProcessing?
            .ShareAccountingPruneBatchSize ?? 50_000;

        var pruneResult = await cf.RunTx(async (con, tx) =>
        {
            if(cf is PgConnectionFactory { RequiresWalletBinding: true } financial)
                await financial.PinWalletLedgerAsync(con, tx, ct, WalletLedger.Scope.Retention);
            var prunedShares = 0;
            var shareBacklog = false;
            foreach(var pool in ppsPools)
            {
                var cutoff = now.AddDays(-pool.PaymentProcessing
                    .PpsShareRetentionDays);
                var result = await shareRepo.PruneSharesBeforeInclusiveAsync(
                    con, tx, pool.Id, cutoff, pruneBatchSize, ct);
                prunedShares += result.PrunedRows;
                shareBacklog |= result.HasMore;
            }

            var evidence = await shareRepo.PruneShareAccountingEvidenceBeforeAsync(
                con, tx, now.AddDays(-replayDays) -
                    ShareAccounting.EvidencePruneSafetyMargin,
                pruneBatchSize, ct);
            return (Evidence: evidence, PrunedShares: prunedShares,
                ShareBacklog: shareBacklog);
        }, ct: ct);

        if(pruneResult.PrunedShares > 0)
            logger.Info(() =>
                $"Pruned {pruneResult.PrunedShares} expired PPS statistical share row(s)");
        if(pruneResult.ShareBacklog)
            logger.Warn(() =>
                "Expired PPS statistical shares remain after the bounded retention pass; " +
                "the backlog will continue draining during later payout cycles");
        if(pruneResult.Evidence.PrunedRows > 0)
            logger.Info(() =>
                $"Pruned {pruneResult.Evidence.PrunedRows} expired share-accounting evidence " +
                $"row(s) beyond the configured {replayDays}-day replay horizon plus " +
                $"the {ShareAccounting.EvidencePruneSafetyMargin.TotalDays:0}-day safety margin");
        if(pruneResult.Evidence.HasMore)
            logger.Warn(() =>
                "Expired share-accounting evidence remains after the bounded retention pass; " +
                "the backlog will continue draining during later payout cycles");
    }

    private static CoinFamily HandleFamilyOverride(CoinFamily family, PoolConfig pool)
    {
        switch(family)
        {
            case CoinFamily.Equihash:
                var equihashTemplate = pool.Template.As<EquihashCoinTemplate>();

                if(equihashTemplate.UseBitcoinPayoutHandler)
                    return CoinFamily.Bitcoin;

                break;
            
            case CoinFamily.Progpow:
            case CoinFamily.Satoshicash:
                return CoinFamily.Bitcoin;
        }

        return family;
    }

    internal async Task UpdatePoolBalancesAsync(IMiningPool pool, PoolConfig poolConfig, IPayoutHandler handler, IPayoutScheme scheme, CancellationToken ct)
    {
        var blocksToClassify = await LoadBlocksForClassificationAsync(pool,
            ct);
        if(handler is Miningcore.Blockchain.Pearl.PearlPayoutHandler pearl)
        {
            pearlReconciliationCursors.TryGetValue(poolConfig.Id, out var cursor);
            var revisited = await pearl.ReconciliationBlocksAsync(pool.NetworkStats?.BlockHeight ?? 0, cursor, ct);
            pearlReconciliationCursors[poolConfig.Id] = revisited.LastOrDefault()?.Id ?? 0;
            blocksToClassify = blocksToClassify.Concat(revisited).DistinctBy(x => x.Id).ToArray();
        }

        // Classifiers may normalize proof fields or return a different object.
        // Retain the identity read from storage, not a reconstruction after RPC.
        var observed = blocksToClassify.ToDictionary(x => x.Id, CustodialBlockIdentity.Capture);
        Block[] updatedBlocks;
        // Database loading may outlive local isolation. Do not begin new daemon
        // observations merely because the outer payout cycle already owns a lease.
        using(var classificationOperation = (pool as IIsolatedMiningPool)?.TryAcquireOperation())
        {
            if(pool is IIsolatedMiningPool && classificationOperation == null)
                return;
            var classificationStarted = Stopwatch.GetTimestamp();
            try
            {
                updatedBlocks = await handler.ClassifyBlocksAsync(pool, blocksToClassify, ct);
            }
            finally
            {
                if(BitcoinConfirmationPolicy.UsesSharedClassification(poolConfig.Template))
                    logger.Debug(() => $"[{poolConfig.Id}] Custodial classification attempt for {blocksToClassify.Length} records took {Stopwatch.GetElapsedTime(classificationStarted).TotalMilliseconds:0.###} ms");
            }
        }

        // Classification is observational, unlike an already-broadcast payment.
        // Discard the whole result if the daemon contract failed while it ran.
        // Once acquired, this separate lease owns all resulting DB transitions;
        // a later fault must let those transactions and post-commit reports finish.
        using var commitOperation = (pool as IIsolatedMiningPool)?.TryAcquireOperation();
        if(pool is IIsolatedMiningPool && commitOperation == null)
        {
            logger.Warn(() => $"Discarding block classifications for isolated pool {poolConfig.Id}; persisted block and balance state is unchanged");
            return;
        }

        if(updatedBlocks.Any())
        {
            var custodialCurrency=OrdinaryRewardPolicy.IsCustodialCoin(poolConfig);
            var orderByHeight = custodialCurrency || (RewardHistory.IsShared(poolConfig) && poolConfig.Template is BeamCoinTemplate);
            foreach(var block in updatedBlocks.OrderBy(x => orderByHeight ? x.BlockHeight : 0UL).ThenBy(x => x.Created))
            {
                if(!observed.TryGetValue(block.Id, out var identity))
                {
                    logger.Info(() => $"Skipping classification for pool {poolConfig.Id}, block ID {block.Id}: not in the observed batch");
                    continue;
                }
                block.CustodialClassificationIdentity = identity;
                if(ShouldDeferMergedParentShareSettlement(block, DateTime.UtcNow))
                {
                    logger.Info(() => $"Deferring effort and status processing for merged parent block {block.BlockHeight} until its paired ordinary share has settled");
                    continue;
                }

                logger.Info(() => $"Processing payments for pool {poolConfig.Id}, block {block.BlockHeight}");

                try
                {
                    var retry=await RunBlockUpdateTransactionAsync(poolConfig, block, async (con, tx) =>
                    {
                        if(block.Status == BlockStatus.Quarantined)
                            return await blockRepo.UpdateBlockAsync(con, tx, block);

                        await CalculateMissingEffortAsync(poolConfig, block, handler, con, tx, ct);

                        switch(block.Status)
                        {
                            case BlockStatus.Confirmed:
                                return await ApplyConfirmedBlockAsync(con, tx, pool, block,
                                    handler, scheme, ct);

                            case BlockStatus.Orphaned:
                            case BlockStatus.Pending:
                            case BlockStatus.Quarantined:
                                return await blockRepo.UpdateBlockAsync(con, tx, block);

                            default:
                                return false;
                        }
                    }, handler is IBlockAllocationHoldNotifier notifier ? notifier.NotifyAllocationHold : null);
                    // Never let a higher custodial win overtake an allocation
                    // that rolled back. Reclassify the pool on the next pass.
                    if(retry && custodialCurrency) break;
                }
                catch(Blockchain.MergedEntitlementException) when(block.IsMergedReward && block.Status == BlockStatus.Confirmed)
                {
                    // This row cannot allocate. The transaction rolled back; independent
                    // rounds still run their own entitlement and ordering checks.
                    ReportSharedHold(poolConfig.Id, block, "unverified merged reward entitlement",
                        $"row {block.Id}", BeamHoldClock.GetTimestamp(), perRow:true);
                }
                catch(Exception ex) when(block.Status ==
                        BlockStatus.Quarantined &&
                    BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block))
                {
                    // A corrupt direct audit row must stay excluded from every
                    // financial path, but an inability to stamp that one row
                    // must not starve later blocks or unrelated pool payouts.
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.UpdatePoolBalancesAsync", failure: ex);
                }
            }
        }

        else
            logger.Info(() => $"No updated blocks for pool {poolConfig.Id}");
    }

    internal async Task<Block[]> LoadBlocksForClassificationAsync(
        IMiningPool pool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pool);
        var poolConfig = pool.Config;
        // Pending rows remain the ordinary classification source. Confirmed and
        // orphaned direct settlements are additionally revisited in a bounded,
        // persisted rotation so later reorgs and reactivations remain visible.
        var pendingBlocks = await cf.ReadBlockLedgerAsync(ct, con =>
            blockRepo.GetPendingBlocksForPoolAsync(con, poolConfig.Id));
        if(poolConfig.Template is BitcoinBlake2bTemplate)
        {
            var tipHeight = pool.NetworkStats?.BlockHeight ?? 0;
            var minHeight = tipHeight <= long.MaxValue && tipHeight > Blake2bOrphanReconciliationDepth
                ? (long) (tipHeight - Blake2bOrphanReconciliationDepth) : 0L;
            blake2bOrphanCursors.TryGetValue(poolConfig.Id, out var cursor);
            Task<Block[]> Read(long afterId) => cf.ReadBlockLedgerAsync(ct, con =>
                blockRepo.GetBitcoinBlake2bOrphanedBlocksForReconciliationAsync(con,
                    poolConfig.Id, minHeight, afterId, Blake2bOrphanReconciliationBatchSize, ct));
            var orphaned = await Read(cursor);
            // An empty eligible window is a completed sweep too, so a healthy
            // idle pool still reports successful reconciliation activity.
            var sweepCompleted = orphaned.Length == 0;
            // A keyset cursor rotates through every eligible row, including
            // permanently unavailable evidence, instead of starving later rows.
            var wrapped = orphaned.Length == 0 && cursor != 0;
            if(wrapped) orphaned = await Read(0);
            blake2bOrphanCursors[poolConfig.Id] = orphaned.LastOrDefault()?.Id ?? 0;
            var oldest = orphaned.Length > 0 ? orphaned.Min(x => x.BlockHeight) : 0UL;
            var nearHorizon = orphaned.Count(x => x.BlockHeight <= (ulong) minHeight + BitcoinBlake2bReconciliationPolicy.HorizonWarningDepth);
            logger.Log(orphaned.Length == 0 ? LogLevel.Debug : LogLevel.Info,
                $"[{poolConfig.Id}] BLAKE2b orphan scan: rows {orphaned.Length}, cursor {blake2bOrphanCursors[poolConfig.Id]}, recovery depth {Blake2bOrphanReconciliationDepth}, minimum height {minHeight}, oldest batch height {oldest}, near-horizon batch rows {nearHorizon}, sweep completed {sweepCompleted}");
            try
            {
                messageBus.SendMessage(new BitcoinBlake2bReconciliationTelemetry(poolConfig.Id, orphaned.Length,
                    blake2bOrphanCursors[poolConfig.Id], minHeight, oldest, nearHorizon, sweepCompleted));
            }
            catch(Exception ex)
            {
                // Monitoring cannot suppress classification or change balances.
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.LoadBlocksForClassificationAsync", failure: ex);
            }
            return pendingBlocks.Concat(orphaned).DistinctBy(x => x.Id).ToArray();
        }
        if(poolConfig.Template is not BitcoinTemplate)
            return pendingBlocks;

        // Schema shape is immutable for the lifetime of a supported process:
        // migrations require every writer to stop before the new binary starts.
        // Cache the first fail-closed result instead of repeating the catalog
        // inspection for every Bitcoin-family pool on every payout cycle. Do
        // not gate on the current opt-in flag because historical direct rows
        // must keep reconciling after an operator disables new direct work.
        if(!directSettlementSchemaReady.HasValue)
        {
            directSettlementSchemaReady = await cf.ReadBlockLedgerAsync(ct, con =>
                blockRepo.HasBitcoinDirectSoloSchemaAsync(con, ct));
        }

        if(!directSettlementSchemaReady.Value)
            return pendingBlocks;

        var checkedBefore = DateTime.UtcNow -
            DirectSettlementReconciliationInterval;
        var tip = pool.NetworkStats?.BlockHeight ?? 0;
        var minimumBlockHeight = tip <= long.MaxValue &&
            tip > DirectSettlementReconciliationDepth
            ? (long) (tip - DirectSettlementReconciliationDepth)
            : 0L;
        var terminalDirectBlocks = await cf.ReadBlockLedgerAsync(ct, con =>
            blockRepo.GetBitcoinDirectBlocksForReconciliationAsync(
                con, poolConfig.Id, minimumBlockHeight, checkedBefore,
                DirectSettlementReconciliationBatchSize, ct));
        return pendingBlocks.Concat(terminalDirectBlocks).DistinctBy(x => x.Id).ToArray();
    }

    internal static bool ShouldDeferMergedParentShareSettlement(Block block,
        DateTime now)
    {
        if(block == null)
            return false;

        var isMergedParent = string.Equals(block.Type, "merged-parent",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(block.Type, "merged-parent-uncertain",
                StringComparison.OrdinalIgnoreCase);

        // Synchronous block-only persistence precedes the ordinary share recorder on both
        // direct and relay nodes. Always allow the normal five-second share buffer to settle
        // before effort or a terminal status can be frozen.
        return isMergedParent &&
            now - block.Created < MergedParentShareSettlementDelay;
    }

    // At most one reminder per pool and fixed reason in each interval, not one per waiting block.
    private readonly ConcurrentDictionary<(string Pool, string Reason), long> beamHoldNotices = new();
    internal TimeProvider BeamHoldClock { get; init; } = TimeProvider.System;

    private sealed class BeamAdmissionChangedException : Exception { }
    private sealed class SharedRoundChangedException : Exception { }
    private readonly ConcurrentDictionary<string,(long Id,long Since)> observedRoundHolds = new();

    internal async Task<bool> RunBlockUpdateTransactionAsync(PoolConfig poolConfig, Block block,
        Func<IDbConnection, IDbTransaction, Task<bool>> action, Action<Block> notifyAllocationHold = null)
    {
        var allocationHeld = false;
        BeamSettlementBlocker beamHold = null;
        SharedRoundHold sharedHold = null;
        string missingWinner = null;
        Task<bool> UpdateAsync() => cf.RunTx(async (con, tx) =>
        {
            if(cf is PgConnectionFactory { RequiresWalletBinding: true } financial)
            {
                if(poolConfig.Template is BeamCoinTemplate)
                    await BlockRepository.CheckVisibleBeamStorageAsync(con,tx,block.Status==BlockStatus.Confirmed);
                await financial.PinWalletLedgerAsync(con,tx,CancellationToken.None,
                    block.Status == BlockStatus.Confirmed &&
                    !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block) ?
                        (poolConfig.Template is BeamCoinTemplate ? WalletLedger.Scope.BeamWallet : WalletLedger.Scope.Reward) : WalletLedger.Scope.Intake);
            }
            // Serialize classification and crediting on the persisted block row. A second
            // process that classified the same pending block must wait, then observes the
            // committed terminal status and performs no balance changes or notifications.
            long? revision = null;
            var verifyTerms=poolConfig.OrdinaryRewardPolicy!=null && block.Status==BlockStatus.Confirmed &&
                !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block);
            var solo = poolConfig.PaymentProcessing?.PayoutScheme == PayoutScheme.SOLO;
            if(poolConfig.Template is BeamCoinTemplate && block.Status == BlockStatus.Confirmed)
            {
                await blockRepo.LockBeamSettlementAsync(con, tx, poolConfig.Id);
                try { await blockRepo.LockBeamProofRowsAsync(con,tx,block); }
                catch(Npgsql.PostgresException ex) when(ex.SqlState==Npgsql.PostgresErrorCodes.LockNotAvailable)
                {
                    throw new BeamAdmissionChangedException();
                }
                revision = await blockRepo.BeamRevisionAsync(con,tx,block,false,solo);
            }
            var persisted = await blockRepo.GetBlockByIdForUpdateAsync(con, tx, block.Id);
            if(persisted == null)
                return false;
            if(block.DirectScanOnly)
            {
                // Inconclusive evidence rotates the bounded terminal page, never
                // performs an allocation or emits a settlement notification.
                if(block.PoolId == poolConfig.Id && persisted.Status == block.Status &&
                   persisted.Status is BlockStatus.Confirmed or BlockStatus.Orphaned &&
                   SameDirectEvidence(persisted, block) && block.DirectSettlementLastChecked is {} scan &&
                   !(persisted.DirectSettlementLastChecked >= scan))
                    await blockRepo.TouchBitcoinDirectReconciliationAsync(con, tx, block.Id, scan);
                return false;
            }
            var ordinary=!persisted.IsMergedReward && !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted);
            var decision = await OrdinaryRewardPolicy.EvaluateAsync(con, tx, poolConfig, persisted, ordinary, verifyTerms);
            if(decision == OrdinaryRewardPolicy.Allocation.Hold)
            {
                missingWinner = "custodial reward has different or unknown payout terms; restore the original policies";
                return false;
            }
            // Only narrow the seal when cleanup was actually deferred. If
            // disputed evidence arrives during pruning, roll it all back.
            block.DeferSoloCleanup = decision == OrdinaryRewardPolicy.Allocation.RetainHistory;
            var independent = block.DeferSoloCleanup ? persisted : null;
            async Task<bool> Allocate()
            {
                var applied = await action(con,tx);
                if(applied && verifyTerms && !await OrdinaryRewardPolicy.SealAsync(con,tx,poolConfig.Id,poolConfig.OrdinaryRewardPolicy,poolConfig.MergedRewardPolicies,independent))
                    throw new SharedRoundChangedException();
                // Roll back balances, share cleanup and the block transition if
                // intake committed during the scan. Hold this short gate to COMMIT.
                if(applied && revision.HasValue &&
                    await blockRepo.BeamRevisionAsync(con,tx,block,true,solo) != revision.Value)
                    throw new BeamAdmissionChangedException();
                if(applied && revision.HasValue)
                    await blockRepo.RecordBeamAllocationAsync(con,tx,block,solo);
                return applied;
            }
            if(persisted.IsMergedReward)
            {
                if(!block.IsMergedReward || persisted.PoolId!=poolConfig.Id) return false;
                if(mergedRoutes.ForSide(persisted.PoolId) is {} localRoute)
                    await localRoute.PinAsync(con,tx,default);
                if(block.Status == BlockStatus.Confirmed)
                    await Blockchain.MergedRouteContract.VerifySettlementAsync(con,tx,persisted,poolConfig.PaymentProcessing?.PayoutScheme.ToString());
                else if(await Blockchain.MergedRouteContract.InstalledAsync(con,tx,default))
                    await Blockchain.MergedRouteContract.VerifyInstallationAsync(con,tx,default);
            }

            if(block.CustodialClassificationIdentity is {} input &&
                (input.PoolId != poolConfig.Id || input != CustodialBlockIdentity.Capture(persisted)))
            {
                var field = input.PoolId != poolConfig.Id ? nameof(input.PoolId) :
                    input.FirstChangedField(CustodialBlockIdentity.Capture(persisted));
                logger.Info(() => $"Skipping stale classification for pool {poolConfig.Id}, block ID {block.Id}: {field} changed");
                return false;
            }

            if(poolConfig.Template is BeamCoinTemplate)
            {
                if(persisted.Status != BlockStatus.Pending ||
                   persisted.PoolId != poolConfig.Id ||
                   (block.CustodialClassificationIdentity ?? CustodialBlockIdentity.Capture(block)) != CustodialBlockIdentity.Capture(persisted))
                    return false;

                if(block.Status == BlockStatus.Confirmed)
                {
                    // Inside the financial writer lease and locked block transaction:
                    // neither missing classifications nor a process restart may skip a round.
                    // A chain pays only one reward at a height. Even a different
                    // canonical hash after a reorg cannot retroactively undo a prior payout.
                    Persistence.Model.Share credit;
                    try { credit = BeamDeferredCredit.Restore(persisted); }
                    catch(InvalidDataException)
                    {
                        beamHold = new(persisted.Id, checked((long)persisted.BlockHeight), "invalid-deferred-weight");
                        persisted.Status = BlockStatus.Quarantined;
                        block.NotifyBlockFoundOnUpdate = block.NotifyBlockUnlockedOnUpdate = block.NotifyBlockConfirmationProgressOnUpdate = false;
                        return await blockRepo.UpdateBlockAsync(con, tx, persisted);
                    }
                    if(credit != null)
                    {
                        if(block.BeamWinningProof == null || !string.Equals(block.BeamWinningProof, persisted.Hash, StringComparison.OrdinalIgnoreCase))
                            return false;
                        try { await blockRepo.CollapsePendingBeamReplaysAsync(con, tx, persisted); }
                        catch(Npgsql.PostgresException ex) when(ex.SqlState==Npgsql.PostgresErrorCodes.LockNotAvailable)
                        {
                            // A recovery manifest can already own the claim and
                            // its next record may need one of our block locks.
                            throw new BeamAdmissionChangedException();
                        }
                    }
                    beamHold = await blockRepo.GetBeamSettlementBlockerAsync(con, tx, persisted,
                        poolConfig.PaymentProcessing.PayoutScheme is PayoutScheme.PROP or PayoutScheme.PPLNS or PayoutScheme.PPLNSBF,
                        poolConfig.PaymentProcessing.PayoutScheme == PayoutScheme.SOLO,
                        poolConfig.PaymentProcessing.PayoutScheme == PayoutScheme.PPLNSBF, block.BeamWinningProof);
                    if(beamHold?.Reason is "height-already-settled" or "later-round-settled")
                    {
                        persisted.Status = BlockStatus.Quarantined; // retain the original proof and financial evidence
                        block.NotifyBlockFoundOnUpdate = block.NotifyBlockUnlockedOnUpdate = block.NotifyBlockConfirmationProgressOnUpdate = false;
                        return await blockRepo.UpdateBlockAsync(con, tx, persisted);
                    }
                    if(beamHold?.Reason == "node-rejected")
                    {
                        persisted.Status = BlockStatus.Orphaned;
                        persisted.Reward = 0;
                        block.NotifyBlockFoundOnUpdate = block.NotifyBlockUnlockedOnUpdate = block.NotifyBlockConfirmationProgressOnUpdate = false;
                        return await blockRepo.UpdateBlockAsync(con, tx, persisted);
                    }
                    if(beamHold != null)
                        return false;
                    if(credit != null)
                    {
                        // First pass records a private observation, never an exportable share.
                        // Recheck claims under the same lock as credit, allocation and pruning.
                        if(!BeamDeferredCredit.IsReady(persisted.TransactionConfirmationData))
                        {
                            persisted.TransactionConfirmationData = BeamDeferredCredit.Ready(persisted.TransactionConfirmationData);
                            if(!await blockRepo.UpdateBlockAsync(con, tx, persisted))
                                throw new InvalidOperationException("Could not stage deferred Beam credit");
                            return false;
                        }
                        if(!await blockRepo.HasOtherBeamProofCreditAsync(con, tx, persisted))
                            await shareRepo.BatchInsertAsync(con, tx, new[] { credit }, CancellationToken.None);
                        block.TransactionConfirmationData = BeamDeferredCredit.Released(persisted.Hash,
                            BeamDeferredCredit.PendingMarker(persisted.TransactionConfirmationData));
                        block.Effort = block.MinerEffort = null;
                        if(!await Allocate())
                            throw new InvalidOperationException("Could not finalize deferred Beam credit");
                        // Allocate records the receipt after sealing the intake revision.
                        return true;
                    }
                }
            }

            if(BitcoinConfirmationPolicy.UsesSharedClassification(poolConfig.Template) &&
               !(BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted) &&
                 BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block)))
            {
                var observed = block.CustodialClassificationIdentity ?? CustodialBlockIdentity.Capture(block);
                if(!string.Equals(poolConfig.Id, persisted.PoolId, StringComparison.Ordinal) ||
                   observed != CustodialBlockIdentity.Capture(persisted) ||
                   (block.Status == BlockStatus.Confirmed && block.Reward <= 0))
                {
                    logger.Warn(() => $"Custodial block {block.Id}: stale identity or invalid reward; retry classification before settlement");
                    return false;
                }
            }

            var pearlCustodial = poolConfig.Template is PearlCoinTemplate;
            if(pearlCustodial && !Miningcore.Blockchain.Pearl.PearlPayoutHandler.CanApplyClassification(persisted, block))
                return false;
            if(pearlCustodial && block.Status == BlockStatus.Confirmed &&
               poolConfig.PaymentProcessing.PayoutScheme is PayoutScheme.PROP or PayoutScheme.PPLNS &&
               await blockRepo.HasLaterConfirmedCustodialBlockAsync(con, tx, block.PoolId, block.Created, block.Id))
            {
                block.Status = BlockStatus.Quarantined;
                block.NotifyBlockUnlockedOnUpdate = false;
                block.NotifyBlockConfirmationProgressOnUpdate = false;
                var quarantined = await blockRepo.UpdateBlockAsync(con, tx, block);
                if(quarantined)
                    sharedHold = await blockRepo.GetSharedRoundHoldAsync(con, tx, persisted);
                return quarantined;
            }

            var blake2bCustodial = poolConfig.Template is BitcoinBlake2bTemplate &&
                !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted);
            if(blake2bCustodial && !CanApplyBlake2bCustodialClassification(poolConfig, persisted, block))
                return false;

            if(blake2bCustodial && persisted.Status == BlockStatus.Orphaned &&
               block.Status == BlockStatus.Orphaned && persisted.Reward == block.Reward &&
               persisted.ConfirmationProgress == block.ConfirmationProgress &&
               persisted.Effort == block.Effort && persisted.MinerEffort == block.MinerEffort)
                return false;

            // Historical dev builds could orphan active rewards prematurely.
            // A later PROP/PPLNS settlement may then consume their original
            // shares. Guard all out-of-order confirmations, including reopened
            // Pending rows after restart; in-memory orphan provenance is unsafe.
            // The database-wide payout lease serializes financial writers, and
            // this check shares the locked-row transaction with any allocation.
            if(blake2bCustodial && block.Status == BlockStatus.Confirmed &&
               poolConfig.PaymentProcessing.PayoutScheme is PayoutScheme.PROP or PayoutScheme.PPLNS &&
               await blockRepo.HasLaterConfirmedCustodialBlockAsync(con, tx, block.PoolId, block.Created, block.Id))
            {
                // Persist a terminal scan state atomically with the history check.
                // Preserve financial evidence; fresh wallet proof may advance
                // progress, but cannot authorize reconstructing pruned shares.
                block.Status = BlockStatus.Quarantined;
                block.Reward = persisted.Reward;
                block.Effort = persisted.Effort;
                block.MinerEffort = persisted.MinerEffort;
                block.NotifyBlockFoundOnUpdate = false;
                block.NotifyBlockConfirmationProgressOnUpdate = false;
                block.NotifyBlockUnlockedOnUpdate = false;
                allocationHeld = await blockRepo.UpdateBlockAsync(con, tx, block);
                if(allocationHeld)
                    sharedHold = await blockRepo.GetSharedRoundHoldAsync(con, tx, persisted);
                return allocationHeld;
            }

            if(BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted) &&
               BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block))
            {
                // Classification runs after daemon IO. The row can be repaired in
                // that interval, including while it is still pending.
                if(!SameDirectEvidence(persisted, block))
                    return false;
                if(!CanApplyDirectSubmissionClassification(persisted, block))
                    return false;

                if(BitcoinDirectSubmission.WasObserved(
                       persisted.DirectSubmissionState) &&
                   string.Equals(block.DirectSubmissionState,
                       BitcoinDirectSubmission.ObservedActive,
                       StringComparison.Ordinal))
                    block.NotifyBlockFoundOnUpdate = false;
            }

            if(persisted.Status != BlockStatus.Pending &&
               !CanReconcileDirectBlock(persisted, block) && !blake2bCustodial && !pearlCustodial)
            {
                // A concurrent immutable-evidence change must not let one stale
                // row monopolize the bounded reconciliation prefix forever.
                // Touch only the scan timestamp; do not apply its classification.
                if(BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted) &&
                   persisted.Status is (BlockStatus.Confirmed or
                       BlockStatus.Orphaned) &&
                   block.DirectSettlementLastChecked.HasValue)
                    await blockRepo.TouchBitcoinDirectReconciliationAsync(con,
                        tx, persisted.Id,
                        block.DirectSettlementLastChecked.Value);

                return false;
            }

            // Acceptance is not finality. A pending, previously accepted block can
            // leave the active chain normally, before any balance was credited.
            if(block.Status==BlockStatus.Quarantined && persisted.IsMergedReward &&
                block.TransactionConfirmationData?.StartsWith("merged-conflict:",StringComparison.Ordinal)==true)
            {
                missingWinner="conflicting active merged proof; reconcile intervening allocations";
                return await blockRepo.UpdateBlockAsync(con,tx,block);
            }
            var protectHeight = block.Status == BlockStatus.Confirmed && RewardHistory.Protected(poolConfig, persisted);
            // Shared allocators already run the full round-order checks below.
            // Changing to a finder-only allocator cannot discharge an old shared boundary.
            var sharedScheme = RewardHistory.IsShared(poolConfig);
            if(protectHeight && await blockRepo.GetCustodialConflictAsync(con,tx,persisted,false,!sharedScheme) is {} paid)
            {
                persisted.Status=BlockStatus.Quarantined;
                persisted.TransactionConfirmationData=AuxPowBlockConfirmation.Conflict("late-winner",
                    persisted.TransactionConfirmationData,$"allocated-row:{paid}");
                block.NotifyBlockFoundOnUpdate=block.NotifyBlockUnlockedOnUpdate=block.NotifyBlockConfirmationProgressOnUpdate=false;
                allocationHeld=await blockRepo.UpdateBlockAsync(con,tx,persisted);
                if(allocationHeld) missingWinner=$"custodial allocation conflicts with paid row {paid}; reconcile before wallet payout";
                return allocationHeld;
            }
            if(block.Status == BlockStatus.Confirmed && poolConfig.Template is not BeamCoinTemplate &&
                !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted) &&
                sharedScheme)
            {
                if(AuxPowBlockConfirmation.IsReservation(persisted.TransactionConfirmationData))
                    return false; // Reconcile the submission before a maturity pass can spend this round.
                var hold = await blockRepo.GetSharedRoundHoldAsync(con, tx, persisted, protectHeight);
                if(hold is { AlreadySettled: true })
                {
                    // The later round may have consumed this one's work. Keep
                    // original evidence, do not pay fees, and never reconstruct it.
                    persisted.Status = BlockStatus.Quarantined;
                    if(protectHeight || hold.Merged)
                        persisted.TransactionConfirmationData = AuxPowBlockConfirmation.Conflict(
                            "late-winner", persisted.TransactionConfirmationData, $"settled-row:{hold.Id}");
                    block.NotifyBlockFoundOnUpdate = block.NotifyBlockUnlockedOnUpdate = block.NotifyBlockConfirmationProgressOnUpdate = false;
                    allocationHeld = await blockRepo.UpdateBlockAsync(con, tx, persisted);
                    if(allocationHeld)
                        sharedHold = hold;
                    return allocationHeld;
                }
                if(hold != null)
                {
                    sharedHold = hold;
                    if(hold.EqualTime)
                    {
                        // IDs cannot establish ownership of tied work. Each
                        // independently classified candidate retains its evidence.
                        persisted.Status = BlockStatus.Quarantined;
                        block.NotifyBlockFoundOnUpdate = block.NotifyBlockUnlockedOnUpdate = block.NotifyBlockConfirmationProgressOnUpdate = false;
                        return await blockRepo.UpdateBlockAsync(con, tx, persisted);
                    }
                    logger.Info(() => $"[{poolConfig.Id}] Deferring reward for row {block.Id}: conflicting round {hold.Id}");
                    return false;
                }
                if(persisted.IsMergedReward && (!persisted.WinningAccountingId.HasValue ||
                    !await blockRepo.LockWinningShareAsync(con,tx,persisted)))
                {
                    missingWinner = persisted.WinningAccountingId.HasValue ? "winning share not recorded" : "unbound legacy winning share";
                    return false;
                }
                var allocated = await Allocate();
                if(allocated && (await blockRepo.SharedRoundChangedAtCommitAsync(con,tx,persisted,protectHeight) ||
                    protectHeight && !persisted.IsMergedReward && await blockRepo.GetCustodialConflictAsync(con,tx,persisted,true,false)!=null))
                    throw new SharedRoundChangedException();
                return allocated;
            }
            var protectEffort=solo && block.Status==BlockStatus.Confirmed && !revision.HasValue &&
                !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted);
            // Classifiers can legitimately adjust height (e.g. an uncle). Use
            // one immutable classified interval through cleanup and the seal.
            var window=protectEffort ? SoloCleanupWindow.Capture(poolConfig.Id,block) : default;
            if(protectEffort) block.CleanupWindow=window;
            var before=protectEffort ? await blockRepo.GetSoloProtectionAsync(con,tx,window,false) : null;
            var applied=await Allocate();
            if(applied && protectEffort && (before==null || window!=SoloCleanupWindow.Capture(poolConfig.Id,block) ||
                await blockRepo.GetSoloProtectionAsync(con,tx,window,true) is not {} after || !before.SequenceEqual(after)))
                throw new SharedRoundChangedException();
            if(applied && protectHeight && await blockRepo.GetCustodialConflictAsync(con,tx,persisted,true,true)!=null)
                throw new SharedRoundChangedException();
            return applied;
        });
        bool updated;
        try { updated = await UpdateAsync(); }
        catch(Npgsql.PostgresException ex) when(ex.SqlState==Npgsql.PostgresErrorCodes.UniqueViolation &&
            ex.ConstraintName=="idx_blocks_custodial_credit")
        {
            logger.Warn(() => $"[{poolConfig.Id}] Another settlement won height {block.BlockHeight}; rolled back and will reclassify");
            return true;
        }
        catch(PaymentSchemes.MissingPropWorkException)
        {
            ReportSharedHold(poolConfig.Id, block, "missing PROP work",
                $"row {block.Id}", BeamHoldClock.GetTimestamp());
            return false;
        }
        catch(SharedRoundChangedException)
        {
            logger.Info(() => $"[{poolConfig.Id}] Candidate intake overlapped settlement of row {block.Id}; rolled back and will reclassify");
            return true;
        }
        catch(BeamAdmissionChangedException)
        {
            logger.Info(() => $"Beam pool {poolConfig.Id}: receipt intake changed during settlement; allocation rolled back for reclassification");
            return true;
        }

        if(updated && block.Status is BlockStatus.Confirmed or BlockStatus.Orphaned &&
            observedRoundHolds.TryGetValue(poolConfig.Id, out var previousRoot) && previousRoot.Id == block.Id)
            observedRoundHolds.TryRemove(new KeyValuePair<string,(long,long)>(poolConfig.Id,previousRoot));

        if(missingWinner != null)
            ReportSharedHold(poolConfig.Id,block,missingWinner,$"row {block.Id}",BeamHoldClock.GetTimestamp());

        if(sharedHold != null)
        {
            var now = BeamHoldClock.GetTimestamp();
            var reason = sharedHold.HeightConflict ? "merged height and timestamp order disagree" :
                sharedHold.AlreadySettled ? (sharedHold.EqualTime ? "equal timestamp with settled round" : "later round already settled") :
                sharedHold.EqualTime ? "ambiguous equal timestamps" : sharedHold.Quarantined ? "quarantined round" : "persistent unresolved round";
            var notify = sharedHold.HeightConflict || sharedHold.AlreadySettled || sharedHold.EqualTime || sharedHold.Quarantined;
            if(!notify)
            {
                var first = observedRoundHolds.AddOrUpdate(poolConfig.Id,(sharedHold.Id,now),
                    (_,old)=>old.Id==sharedHold.Id ? old : (sharedHold.Id,now));
                notify = BeamHoldClock.GetElapsedTime(first.Since,now)>=TimeSpan.FromMinutes(15);
            }
            if(notify)
                ReportSharedHold(poolConfig.Id,block,reason,$"rows {block.Id} and {sharedHold.Id}",now,
                    updated && (sharedHold.AlreadySettled || sharedHold.EqualTime));
        }
        if(beamHold?.Reason == "node-rejected")
        {
            if(updated)
            {
                var detail = $"Beam pool {poolConfig.Id}: row {block.Id} at height {block.BlockHeight} orphaned without allocation: node-rejected proof matched chain evidence. Reconcile the observations before intervening.";
                logger.Warn(detail);
                TryNotifyPostCommit(poolConfig.Id, block, "beam-rejection", () => messageBus.SendMessage(
                    new AdminNotification("Beam proof orphaned", detail, AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id)));
            }
        }
        else if(beamHold != null)
        {
            var alert = beamHold.Reason != "earlier-pending" || (beamHold.Height >= 0 &&
                block.BeamObservedTip is {} tip && tip >= (ulong)beamHold.Height && tip - (ulong)beamHold.Height >= 300);
            var key = (poolConfig.Id, alert ? beamHold.Reason : "recent-earlier-pending");
            var now = BeamHoldClock.GetTimestamp();
            if(beamHoldNotices.TryAdd(key, now) || (beamHoldNotices.TryGetValue(key, out var previous) &&
                BeamHoldClock.GetElapsedTime(previous, now) >= TimeSpan.FromMinutes(15) && beamHoldNotices.TryUpdate(key, now, previous)))
            {
                var detail = $"Beam pool {poolConfig.Id}: reward allocation held for row {block.Id} at height {block.BlockHeight}; blocking row {beamHold.Id}, reason: {beamHold.Reason}. Inspect both rows and settlement history before intervening.";
                logger.Warn(detail);
                if(alert) TryNotifyPostCommit(poolConfig.Id, block, "beam-allocation-hold", () => messageBus.SendMessage(
                    new AdminNotification("Beam payout hold", detail, AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id)));
            }
        }
        if(updated && allocationHeld && sharedHold == null)
        {
            logger.Warn(() => $"[{poolConfig.Id}] Block {block.BlockHeight}: quarantined for historical share and wallet audit before pooled allocation");
            TryNotifyPostCommit(poolConfig.Id, block, "allocation-hold",
                () => notifyAllocationHold?.Invoke(block));
        }

        if(updated && block.NotifyBlockFoundOnUpdate)
            TryNotifyPostCommit(poolConfig.Id, block, "block-found",
                () => messageBus.NotifyBlockFound(poolConfig.Id, block, poolConfig.Template));

        if(updated && block.NotifyBlockConfirmationProgressOnUpdate)
            TryNotifyPostCommit(poolConfig.Id, block, "block-confirmation-progress",
                () => messageBus.NotifyBlockConfirmationProgress(poolConfig.Id, block,
                    poolConfig.Template));

        if(updated && block.NotifyBlockUnlockedOnUpdate)
        {
            if(block.Status == BlockStatus.Confirmed &&
               BitcoinConfirmationPolicy.UsesSharedClassification(poolConfig.Template) &&
               !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block))
                logger.Info(() => $"[{poolConfig.Id}] Committed custodial confirmation for block {block.BlockHeight} worth {block.Reward:0.#####} {poolConfig.Template.Symbol}");
            TryNotifyPostCommit(poolConfig.Id, block, "block-unlocked",
                () => messageBus.NotifyBlockUnlocked(poolConfig.Id, block, poolConfig.Template));
        }
        return false;
    }

    internal static bool CanApplyBlake2bCustodialClassification(PoolConfig pool,
        Block persisted, Block classified)
    {
        if(pool?.Template is not BitcoinBlake2bTemplate ||
           persisted?.Status is not (BlockStatus.Pending or BlockStatus.Orphaned) ||
           classified?.Status is not (BlockStatus.Pending or BlockStatus.Confirmed or BlockStatus.Orphaned) ||
           BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted) ||
           BitcoinPayoutHandler.IsDirectCoinbaseSettlement(classified) ||
           persisted.Type is not (null or "block") ||
           persisted.Id <= 0 || persisted.Id != classified.Id ||
           !string.Equals(pool.Id, persisted.PoolId, StringComparison.Ordinal) ||
           !string.Equals(persisted.PoolId, classified.PoolId, StringComparison.Ordinal) ||
           persisted.BlockHeight != classified.BlockHeight ||
           !string.Equals(persisted.Type, classified.Type, StringComparison.Ordinal) ||
           !string.Equals(persisted.Miner, classified.Miner, StringComparison.Ordinal) ||
           persisted.Created != classified.Created ||
           !string.Equals(persisted.Source, classified.Source, StringComparison.Ordinal) ||
           persisted.NetworkDifficulty != classified.NetworkDifficulty ||
           !string.Equals(persisted.SettlementMode, classified.SettlementMode, StringComparison.Ordinal) ||
           persisted.Hash is not { Length: 64 } || !persisted.Hash.All(Uri.IsHexDigit) ||
           persisted.TransactionConfirmationData is not { Length: 64 } ||
           !persisted.TransactionConfirmationData.All(Uri.IsHexDigit) ||
           !string.Equals(persisted.Hash, classified.Hash, StringComparison.OrdinalIgnoreCase) ||
           !string.Equals(persisted.TransactionConfirmationData, classified.TransactionConfirmationData, StringComparison.OrdinalIgnoreCase))
            return false;
        // In particular, missing RPC evidence must not reopen an orphan. A
        // confirmed row is never admitted, so concurrent/replayed settlement
        // cannot credit the same block twice or reverse booked PPS liabilities.
        return (classified.Status != BlockStatus.Confirmed &&
                !(persisted.Status == BlockStatus.Orphaned && classified.Status == BlockStatus.Pending)) ||
            classified.BitcoinBlake2bCustodialEvidenceVerified && classified.Reward > 0;
    }

    internal static bool CanApplyDirectSubmissionClassification(
        Block persisted, Block classified)
    {
        var replayPayloadRequired = BitcoinDirectSubmission.RequiresReplay(
            persisted.DirectSubmissionState) ||
            BitcoinDirectSubmission.RequiresReplay(
                classified.DirectSubmissionState);

        if((replayPayloadRequired && !string.Equals(
                persisted.DirectSubmissionBlock,
                classified.DirectSubmissionBlock,
                StringComparison.Ordinal)) ||
           !string.Equals(persisted.Hash, classified.Hash,
               StringComparison.OrdinalIgnoreCase) ||
           !string.Equals(persisted.TransactionConfirmationData,
               classified.TransactionConfirmationData,
               StringComparison.OrdinalIgnoreCase) ||
           classified.DirectSubmissionAttempts <
               persisted.DirectSubmissionAttempts ||
           classified.DirectSubmissionDefinitiveMisses <
               persisted.DirectSubmissionDefinitiveMisses)
            return false;

        var from = persisted.DirectSubmissionState;
        var to = classified.DirectSubmissionState;
        if(string.Equals(from, to, StringComparison.Ordinal))
            return true;
        if(string.Equals(to, BitcoinDirectSubmission.Quarantined,
               StringComparison.Ordinal))
            return BitcoinDirectSubmission.CanTransitionToQuarantine(from);
        if(BitcoinDirectSubmission.RequiresReplay(from))
            return to is BitcoinDirectSubmission.SubmittedUncertain or
                BitcoinDirectSubmission.ObservedActive or
                BitcoinDirectSubmission.Rejected;
        if(string.Equals(from, BitcoinDirectSubmission.Rejected,
               StringComparison.Ordinal))
            return string.Equals(to, BitcoinDirectSubmission.ObservedActive,
                StringComparison.Ordinal);

        return false;
    }

    internal static bool CanReconcileDirectBlock(Block persisted,
        Block classified)
    {
        if(persisted?.Status is not (BlockStatus.Confirmed or
               BlockStatus.Orphaned) ||
           classified?.Status is not (BlockStatus.Pending or
               BlockStatus.Confirmed or BlockStatus.Orphaned or
               BlockStatus.Quarantined) ||
           !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(persisted) ||
           !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(classified))
            return false;

        // The row lock is also an immutable-evidence check. If anything changed
        // between classification and commit, fail closed and let a later cycle
        // classify the current persisted record.
        return SameDirectEvidence(persisted, classified);
    }

    internal static bool SameDirectEvidence(Block persisted, Block classified) =>
               persisted.Id == classified.Id &&
               string.Equals(persisted.PoolId, classified.PoolId,
                   StringComparison.Ordinal) &&
               persisted.BlockHeight == classified.BlockHeight &&
               string.Equals(persisted.Type, classified.Type,
                   StringComparison.Ordinal) &&
               string.Equals(persisted.SettlementMode, classified.SettlementMode,
                   StringComparison.Ordinal) &&
               string.Equals(persisted.Miner, classified.Miner,
                   StringComparison.Ordinal) &&
               string.Equals(persisted.Hash, classified.Hash,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(persisted.TransactionConfirmationData,
                   classified.TransactionConfirmationData,
                   StringComparison.OrdinalIgnoreCase) &&
               persisted.GrossRewardSatoshis ==
                   classified.GrossRewardSatoshis &&
               persisted.DirectMinerRewardSatoshis ==
                   classified.DirectMinerRewardSatoshis &&
               string.Equals(persisted.DirectMinerScriptPubKey,
                   classified.DirectMinerScriptPubKey,
                   StringComparison.Ordinal) &&
               string.Equals(persisted.DirectRecipientOutputs,
                   classified.DirectRecipientOutputs,
                   StringComparison.Ordinal) &&
               (string.IsNullOrEmpty(classified.DirectSubmissionBlock) ||
                string.Equals(persisted.DirectSubmissionBlock,
                    classified.DirectSubmissionBlock, StringComparison.Ordinal));

    internal async Task<bool> ApplyConfirmedBlockAsync(IDbConnection con, IDbTransaction tx,
        IMiningPool pool, Block block, IPayoutHandler handler, IPayoutScheme scheme,
        CancellationToken ct)
    {
        // A guarded transition (notably auxpow-claim promotion) must win before
        // any reward side effects are applied. Everything remains in this transaction,
        // so a later balance failure rolls the block transition back too.
        // Book the same gross in the block row and every downstream allocation.
        // Truncate rather than granting an atom the chain did not pay.
        if(!BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block))
            block.Reward = decimal.Round(block.Reward, 12, MidpointRounding.ToZero);
        if(!await blockRepo.UpdateBlockAsync(con, tx, block))
            return false;

        // The accepted coinbase is already the complete financial settlement.
        // Persisting the terminal block state is required; creating a balance or
        // wallet payment would pay the miner/recipients a second time.
        if(BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block))
            return true;

        // Blockchains that do not support block-reward payments via coinbase Tx
        // must generate balance records for all reward recipients instead.
        var gross = block.Reward;
        var blockReward = await handler.UpdateBlockRewardBalancesAsync(con, tx, pool,
            block, ct);

        if(blockReward < 0 || blockReward > gross)
            throw new InvalidDataException("Distributable reward is outside the confirmed gross reward; rolling back settlement");
        await scheme.UpdateBalancesAsync(con, tx, pool, handler, block, blockReward, ct);
        return true;
    }

    private void ReportSharedHold(string poolId, Block block, string reason, string rows, long now, bool terminal = false, bool perRow = false)
    {
        var key = (poolId,perRow ? $"shared-round:{reason}:{block.Id}" : "shared-round:" + reason);
        if(!terminal && !beamHoldNotices.TryAdd(key,now) &&
            !(beamHoldNotices.TryGetValue(key,out var last) && BeamHoldClock.GetElapsedTime(last,now)>=TimeSpan.FromMinutes(15)
                && beamHoldNotices.TryUpdate(key,now,last)))
            return;

        var detail = $"[{poolId}] Reward held for {rows}: {reason}. Reconcile block evidence, share history and balance changes before intervening.";
        logger.Warn(detail);
        TryNotifyPostCommit(poolId,block,"shared-round-hold",()=>messageBus.SendMessage(
            new AdminNotification("Shared reward allocation held",detail,AdminNotificationImportance.FinancialOrSecurity,poolId)));
    }

    private static void TryNotifyPostCommit(string poolId, Block block, string notification,
        Action action)
    {
        try
        {
            action();
        }

        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.TryNotifyPostCommit", failure: ex);
        }
    }

    internal async Task PayoutPoolBalancesAsync(IMiningPool pool, PoolConfig config,
        IPayoutHandler handler, CancellationToken ct)
    {
        // Recheck at the wallet-operation boundary, including callers outside the
        // normal cycle. Never start a new wallet payment after local isolation.
        using var isolatedOperation = (pool as IIsolatedMiningPool)?.TryAcquireOperation();
        if(pool is IIsolatedMiningPool && isolatedOperation == null)
        {
            logger.Warn(() => $"Skipping wallet payments for isolated pool {config.Id}; balances and liabilities are retained");
            return;
        }
        var beam=config.Template is BeamCoinTemplate;
        // Check the coin, not the current scheme: changing the configuration
        // cannot clear a dispute recorded while this pool used shared rewards.
        var mergedCurrency=RewardHistory.IsMergedCurrency(config);
        var financial=cf as PgConnectionFactory;
        if(payoutLease is PostgresPayoutManagerLease owner &&
            (!ReferenceEquals(owner.FinancialFactory,cf) ||
             (handler is PayoutHandlerBase real && !ReferenceEquals(real.FinancialFactory,cf))))
            throw new InvalidDataException("Wallet selection, admission and debit must use the same payout owner");
        var bindWallet=financial?.RequiresWalletBinding==true;
        var scope=beam ? WalletLedger.Scope.BeamWallet : mergedCurrency || config.OrdinaryRewardPolicy!=null ? WalletLedger.Scope.MergedWallet :
            handler is Miningcore.Blockchain.Pearl.PearlPayoutHandler ? WalletLedger.Scope.Pearl : WalletLedger.Scope.Wallet;
        var (balanceLedger,poolBalancesOverMinimum)=beam
            ? (bindWallet ? await cf.RunTx(async (con,tx) =>
                {
                    await BlockRepository.CheckVisibleBeamStorageAsync(con,tx,true);
                    await financial.PinWalletLedgerAsync(con,tx,ct,scope);
                    return await balanceRepo.GetBeamBalancesOverThresholdAsync(con,config.Id,config.PaymentProcessing.MinimumPayment);
                },ct:ct) : await cf.Run(con=>balanceRepo.GetBeamBalancesOverThresholdAsync(con,config.Id,config.PaymentProcessing.MinimumPayment)))
            : ((string)null,bindWallet ? await cf.RunTx(async (con,tx) =>
              {
                  await financial.PinWalletLedgerAsync(con,tx,ct,scope);
                  return await balanceRepo.GetPoolBalancesOverThresholdAsync(con,config.Id,config.PaymentProcessing.MinimumPayment);
              },ct:ct) : await cf.Run(con=>balanceRepo.GetPoolBalancesOverThresholdAsync(con,config.Id,config.PaymentProcessing.MinimumPayment)));
        if(handler is Miningcore.Blockchain.Pearl.PearlPayoutHandler pearl)
            poolBalancesOverMinimum = await pearl.PendingRecipientsAsync(ct) ?? poolBalancesOverMinimum;
        if(beam)
            poolBalancesOverMinimum = Blockchain.Beam.BeamPayoutHandler.WalletBalances(poolBalancesOverMinimum);

        if(poolBalancesOverMinimum.Length > 0)
        {
            // Admission is serialized with the database stop. A successful durable
            // admission permits this entire handler batch, including later requests.
            // Pause cannot recall it; the outstanding batch blocks resume until resolved.
            if(beam && balanceLedger==null)
            {
                logger.Warn("Beam wallet batch not admitted: balance selection is not bound to the registered ledger");
                return;
            }
            var batch = WalletPayoutBatch.Create(config.Id, poolBalancesOverMinimum) with { CheckBeamOutcomes=beam,
                OrdinaryRewardPolicy=config.OrdinaryRewardPolicy,
                MergedRewardPolicies=config.MergedRewardPolicies,
                CheckMergedOutcomes=mergedCurrency, BeamBalanceLedger=balanceLedger, CheckWalletTables=bindWallet, WalletScope=scope };
            if(!await payoutLease.TryBeginWalletPayoutAsync(ct, batch))
                return;

            try
            {
                await handler.PayoutAsync(pool, poolBalancesOverMinimum, ct);
            }

            catch(PayoutOutcomeUncertainException ex)
            {
                payoutLease.MarkFinancialOutcomeUncertain();

                try
                {
                    await NotifyPayoutUncertainAsync(poolBalancesOverMinimum, config, ex);
                }

                catch(Exception notificationEx)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.PayoutPoolBalancesAsync", failure: notificationEx);
                }

                throw;
            }

            catch(OperationCanceledException ex) when(ct.IsCancellationRequested)
            {
                // Cancellation reaching this branch may be pre-submission or may follow a
                // conclusive, fully persisted partial batch. A handler must classify every
                // ambiguous wallet outcome as PayoutOutcomeUncertainException instead, so no
                // ambiguity remains here and durable ownership can be released safely.
                await CompleteConclusiveBatchAsync(config, ex);
                throw;
            }

            catch(Exception ex)
            {
                // No handler may throw an ordinary exception after an ambiguous submission.
                // Such outcomes must be classified explicitly above. This path is therefore a
                // conclusive pre-submission/configuration failure and must not strand ownership.
                try
                {
                    await NotifyPayoutFailureAsync(poolBalancesOverMinimum, config, ex);
                }

                catch(Exception notificationEx)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.PayoutPoolBalancesAsync", failure: notificationEx);
                }

                await CompleteConclusiveBatchAsync(config, ex);
                throw;
            }
            await CompleteConclusiveBatchAsync(config, null);
        }

        else
            logger.Info(() => $"No balances over configured minimum payout for pool {config.Id}");
    }

    private async Task CompleteConclusiveBatchAsync(PoolConfig config, Exception handlerFailure)
    {
        try { await payoutLease.CompleteWalletPayoutAsync(CancellationToken.None); }
        catch(Exception completionFailure)
        {
            payoutLease.MarkFinancialOutcomeUncertain();
            var message = handlerFailure == null
                ? "Payout handler completed conclusively; database batch completion is unrecorded. Preserve existing payment receipts and reconcile the control record before restart."
                : "Payout handler failed conclusively; database batch completion is unrecorded. Preserve the original failure and reconcile the control record before restart.";
            logger.Error("[{0}] {1}", config.Id, message);
            RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "PayoutManager.CompleteConclusiveBatchAsync", failure: completionFailure);
            try
            {
                // No recipient uncertainty is inferred from a control-write failure.
                messageBus.SendMessage(new PaymentNotification(config.Id, message, 0, config.Template.Symbol, 0, null, null, null)
                { Outcome = PaymentNotificationOutcome.CompletionUnrecorded });
            }
            catch(Exception notificationFailure)
            {
                RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "PayoutManager.CompleteConclusiveBatchAsync", failure: notificationFailure);
            }
            throw new PayoutOutcomeUncertainException(message, handlerFailure == null ? completionFailure :
                new AggregateException(handlerFailure, completionFailure));
        }
    }

    private Task NotifyPayoutFailureAsync(Balance[] balances, PoolConfig pool, Exception ex)
    {
        messageBus.SendMessage(new PaymentNotification(pool.Id, ex.Message,
            balances.Sum(x => x.Amount), pool.Template.Symbol, balances.Length,
            null, null, null)
        {
            FailureDiagnostic = PaymentFailureDiagnostic.Create(ex.InnerException ?? ex),
            Reconciliation = (ex as PayoutBatchInterruptedException)?.Results,
        });

        return Task.CompletedTask;
    }

    private Task NotifyPayoutUncertainAsync(Balance[] balances, PoolConfig pool,
        PayoutOutcomeUncertainException ex)
    {
        var reconciliation = ex.Reconciliation ?? new PayoutReconciliation
        {
            Uncertain = balances.Select(x => new PayoutReconciliationEntry
            {
                Address = x.Address,
                Amount = x.Amount,
                Detail = ex.Message,
            }).ToArray(),
        };

        var attemptedEntries = (reconciliation.Accepted ??
                Array.Empty<PayoutReconciliationEntry>())
            .Concat(reconciliation.Failed ?? Array.Empty<PayoutReconciliationEntry>())
            .Concat(reconciliation.Uncertain ?? Array.Empty<PayoutReconciliationEntry>())
            .Where(x => x.SubmittedAmount.HasValue)
            .ToArray();
        var submittedAmount = attemptedEntries.Length > 0
            ? attemptedEntries.Sum(x => x.SubmittedAmount.Value)
            : (decimal?) null;
        var precisionAdjustment = attemptedEntries.Length > 0
            ? attemptedEntries.Sum(x => x.SubmittedAmount.Value - x.Amount)
            : (decimal?) null;

        messageBus.SendMessage(new PaymentNotification(pool.Id, ex.Message,
            balances.Sum(x => x.Amount), pool.Template.Symbol, balances.Length,
            null, null, null)
        {
            Outcome = PaymentNotificationOutcome.Uncertain,
            FailureDiagnostic = PaymentFailureDiagnostic.Create(ex.InnerException ?? ex),
            Reconciliation = reconciliation,
            SubmittedAmount = submittedAmount,
            PrecisionAdjustment = precisionAdjustment,
        });

        return Task.CompletedTask;
    }

    private async Task CalculateMissingEffortAsync(PoolConfig config, Block block, IPayoutHandler handler,
        IDbConnection writer, IDbTransaction tx, CancellationToken ct)
    {
        var height = RewardHistory.HeightLimit(config, block);
        var previous = await blockRepo.GetBlockBeforeAsync(writer, config.Id,
            [BlockStatus.Confirmed, BlockStatus.Orphaned, BlockStatus.Pending, BlockStatus.Quarantined],
            block.Created, tx, ct, height);
        var from = previous?.Created ?? DateTime.MinValue;
        var effort = await shareRepo.GetRoundEffortAsync(writer, tx, config.Id, block.Miner, from, block.Created, ct,
            height, height.HasValue ? RewardHistory.HeightLimit(config, previous) : null);
        if(height.HasValue)
        {
            // A pending marker may already contain an unbounded estimate from a
            // previous binary. A maximum would preserve next-height work forever.
            block.Effort = effort.Pool is {} total ? handler.AdjustBlockEffort(total) : null;
            block.MinerEffort = effort.Finder is {} finder ? handler.AdjustBlockEffort(finder) : null;
        }
        else if(effort.Pool.HasValue)
        {
            block.Effort = Math.Max(block.Effort ?? 0, handler.AdjustBlockEffort(effort.Pool.Value));
            if(effort.Finder.HasValue)
                block.MinerEffort = Math.Max(block.MinerEffort ?? 0, handler.AdjustBlockEffort(effort.Finder.Value));
        }
    }

    protected override async Task ExecuteCoreAsync(CancellationToken ct)
    {
        if(executeOverride != null)
        {
            await executeOverride(ct);
            return;
        }

        try
        {
            logger.Info(() => "Online");

            // Allow all pools to actually come up before the first payment processing run
            await Task.Delay(initialRunDelay, ct);

            using var timer = new PeriodicTimer(interval);

            do
            {
                // Refuse to begin another cycle if either the advisory session or durable
                // ownership token has been lost. Replacement startup remains fail-closed.
                await payoutLease.EnsureHeldAsync(ct);

                try
                {
                    await ProcessPoolsAsync(ct);
                }

                catch(PayoutOutcomeUncertainException ex)
                {
                    logger.Fatal("Payout processing stopped with an unknown wallet outcome. Durable ownership is retained until wallet reconciliation.");
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Fatal, "PayoutManager.ExecuteCoreAsync", failure: ex);
                    // The host logs BackgroundService failures again. Do not pass
                    // wallet error text or reconciliation details to that logger.
                    throw ex.ForHostReporting();
                }

                catch(OperationCanceledException)
                {
                    // ignored
                }

                catch(Exception ex)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutManager.ExecuteCoreAsync", failure: ex);
                }
            } while(await timer.WaitForNextTickAsync(ct));

            logger.Info(() => "Offline");
        }

        finally
        {
            disposables.Dispose();
        }
    }
}
