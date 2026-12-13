using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Autofac;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Rpc;
using Miningcore.Stratum;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using DaemonBlock = Miningcore.Blockchain.Bitcoin.DaemonResponses.Block;

namespace Miningcore.Blockchain.Bitcoin.MergedMining;

internal sealed class MergedIntakePausedException() :
    StratumException(StratumError.JobNotFound,"merged intake paused: payout policy not verified");

internal enum AuxiliaryTemplateChange
{
    None,
    Template,
    ChainTip,
}

internal enum AuxiliaryAddressValidation
{
    Valid,
    Invalid,
    Unavailable,
}

internal enum AuxiliarySubmissionResult
{
    Accepted,
    Rejected,
    Ambiguous,
}

internal enum AuxiliaryBlockLookupResult
{
    Accepted,
    LostToDifferentProof,
    MissingProof,
    Orphaned,
    Unavailable,
}

internal enum ParentBlockLookupResult
{
    Accepted,
    MissingCoinbase,
    KnownInactive,
    Unavailable,
}

internal sealed record AuxiliaryTemplateRpcResult(
    RpcResponse<AuxBlockTemplate> Response,
    AuxiliaryTemplateRpcOutcome Outcome,
    TimeSpan Timeout);

public class MergedMiningBitcoinJobManager : BitcoinJobManager
{
    public MergedMiningBitcoinJobManager(IComponentContext ctx, IMasterClock clock,
        IMessageBus messageBus, IExtraNonceProvider extraNonceProvider,
        IBlockCandidateRecorder blockCandidateRecorder) :
        base(ctx, clock, messageBus, extraNonceProvider,
            blockCandidateRecorder)
    {
        Contract.RequiresNonNull(blockCandidateRecorder);
        this.blockCandidateRecorder = blockCandidateRecorder;
    }

    private const string CreateAuxBlock = "createauxblock";
    private const string SubmitAuxBlock = "submitauxblock";
    private static readonly TimeSpan DefaultAuxiliaryTemplatePollTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan AuxiliaryStartupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AuxiliaryAddressValidationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BlockSubmissionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AmbiguousSubmissionLookupTimeout = TimeSpan.FromSeconds(5);
    private const int ValidatedAuxiliaryAddressCacheCapacity = 4096;

    private MergedMiningConfig mergedMiningConfig;
    private PoolConfig auxiliaryPoolConfig;
    private BitcoinTemplate parentCoin;
    private BitcoinTemplate auxiliaryCoin;
    private RpcClient auxiliaryRpc;
    private readonly AuxiliaryTemplateStateMachine auxiliaryTemplateState = new();
    internal AuxBlockTemplate StartupAuxiliaryTemplate =>
        auxiliaryTemplateState.StartupTemplate;
    private readonly IBlockCandidateRecorder blockCandidateRecorder;
    private readonly AuxiliaryAddressValidationCache validatedAuxiliaryAddresses =
        new(ValidatedAuxiliaryAddressCacheCapacity);
    private readonly object candidateOperationsLock = new();
    private readonly Dictionary<long, TaskCompletionSource<bool>> candidateOperations = new();
    private long nextCandidateOperationId;
    private int candidatePreparations;
    private bool candidateOperationsQuiescing;
    private TaskCompletionSource<bool> candidateQuiescence;
    private bool usesPairedAccounting;
    private (string Parent,string Auxiliary) rewardTerms;
    private sealed record LedgerProbe(long CheckedAt, bool Ready, bool Unreachable);
    private readonly SemaphoreSlim ledgerProbeGate = new(1,1);
    private LedgerProbe lastLedgerProbe;
    internal TimeProvider LedgerClock { get; init; } = TimeProvider.System;

    // Both periodic job refresh and submissions of cached jobs use the same
    // bounded probe. No database round-trip per nonce; the actual financial
    // transaction independently verifies the destination before every write.
    internal async ValueTask<bool> MergedIntakeReadyAsync(CancellationToken ct)
    {
        if(!MergedMiningEnabled) return true;
        bool Fresh(LedgerProbe probe) => probe != null &&
            LedgerClock.GetElapsedTime(probe.CheckedAt) < TimeSpan.FromSeconds(5);
        var prior = Volatile.Read(ref lastLedgerProbe);
        if(Fresh(prior)) return prior.Ready;
        await ledgerProbeGate.WaitAsync(ct);
        try
        {
            prior = Volatile.Read(ref lastLedgerProbe);
            if(Fresh(prior)) return prior.Ready;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var ready = true;
            var unreachable = false;
            try
            {
                await blockCandidateRecorder.VerifyMergedIntakeAsync(poolConfig.Id,auxiliaryPoolConfig.Id,
                    poolConfig.PaymentProcessing.PayoutScheme == PayoutScheme.PPS ||
                    auxiliaryPoolConfig.PaymentProcessing.PayoutScheme == PayoutScheme.PPS,!usesPairedAccounting,timeout.Token);
            }
            catch(Exception ex) when(!ct.IsCancellationRequested && !usesPairedAccounting &&
                ex is IOException or TimeoutException or OperationCanceledException or Npgsql.NpgsqlException { IsTransient: true }
                    or Miningcore.Persistence.Postgres.PostgresConnectionException)
            {
                // Never forget an observed conflict just because the next probe timed out.
                // Unverified SOLO wins still require transaction-time policy verification.
                ready = prior?.Ready != false;
                unreachable = true;
                if(prior?.Unreachable != true)
                    logger.Warn($"Pool {poolConfig.Id}: SOLO route database unreachable; retaining last intake decision. Candidate credit still requires ledger verification.");
            }
            catch(Exception ex) when(!ct.IsCancellationRequested)
            {
                ready = false;
                if(prior?.Ready != false)
                {
                    RpcConsumerDiagnostics.Write(logger,NLog.LogLevel.Error,"MergedMiningBitcoinJobManager.MergedIntakeReadyAsync",failure:ex);
                    ReportLedgerReadiness(false);
                }
            }
            Volatile.Write(ref lastLedgerProbe,new LedgerProbe(LedgerClock.GetTimestamp(),ready,unreachable));
            if(ready && prior?.Ready == false)
                ReportLedgerReadiness(true);
            return ready;
        }
        finally { ledgerProbeGate.Release(); }
    }

    private void ReportLedgerReadiness(bool ready)
    {
        var message = ready ? $"Pool {poolConfig.Id}: approved merged ledger verified; merged intake resumed." :
            !usesPairedAccounting ? $"Pool {poolConfig.Id}: SOLO intake paused. Check for a conflicting pooled commission or an invalid route-control installation." :
            $"Pool {poolConfig.Id}: pooled merged intake paused. Verify the approved payout database and mergedMiningLedger; jobs and shares are refused until verification succeeds.";
        if(ready) logger.Info(message); else logger.Warn(message);
        try { messageBus.SendMessage(new AdminNotification(ready ? "Merged mining intake resumed" : "Merged mining intake paused",message,
            ready ? AdminNotificationImportance.Routine : AdminNotificationImportance.FinancialOrSecurity,poolConfig.Id)); }
        catch(Exception ex) { RpcConsumerDiagnostics.Write(logger,NLog.LogLevel.Error,"MergedMiningBitcoinJobManager.ReportLedgerReadiness",failure:ex); }
    }

    private bool MergedMiningEnabled => mergedMiningConfig?.Enabled == true;

    protected override bool PollJobsWithBlockTemplateStream => MergedMiningEnabled;

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        // Validate the shared contract before template casts or daemon setup.
        auxiliaryPoolConfig = MergedMiningPayoutPolicy.Validate(pc, cc, requireAssignedTemplates: true);
        parentCoin = pc.Template.As<BitcoinTemplate>();
        base.Configure(pc, cc);

        mergedMiningConfig = MergedMiningConfigLoader.GetNormalizedConfig(pc);
        if(!MergedMiningEnabled)
            return;

        auxiliaryCoin = (BitcoinTemplate) auxiliaryPoolConfig.Template;
        usesPairedAccounting = ShareRelay.UsesPooledAccounting(pc, auxiliaryPoolConfig);
        rewardTerms = Payments.OrdinaryRewardPolicy.Merged(pc, auxiliaryPoolConfig);

        if(auxiliaryPoolConfig.Daemons.Length > 1)
            logger.Warn(() => $"Auxiliary pool '{auxiliaryPoolConfig.Id}' has {auxiliaryPoolConfig.Daemons.Length} daemon endpoints; merged mining uses only the first endpoint");

        if(!mergedMiningConfig.RequireAuxAddress)
            logger.Warn(() => "Merged mining allows workers without a DOGE address; their auxiliary candidates will not be submitted because no SOLO beneficiary can be attributed");

        // Parent ZMQ and Bitcoin Template Stream notifications do not report auxiliary-chain
        // tip changes. Polling guarantees that a fresh Dogecoin template is broadcast independently.
        if(pc.BlockRefreshInterval <= 0)
            pc.BlockRefreshInterval = 1000;

        var serializerSettings = ctx.Resolve<JsonSerializerSettings>();
        auxiliaryRpc = new RpcClient(auxiliaryPoolConfig.Daemons.First(), serializerSettings,
            messageBus, auxiliaryPoolConfig.Id);
    }

    protected override async Task EnsureDaemonsSynchedAsync(CancellationToken ct)
    {
        await base.EnsureDaemonsSynchedAsync(ct);

        if(!MergedMiningEnabled)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var notificationShown = false;

        do
        {
            var request = await GetAuxBlockTemplateAsync(ct, AuxiliaryStartupTimeout,
                AuxiliaryTemplateRpcPhase.Startup);
            ct.ThrowIfCancellationRequested();

            var freshTemplate = request.Outcome == AuxiliaryTemplateRpcOutcome.Success
                ? request.Response?.Response
                : null;
            if(freshTemplate != null)
            {
                CacheStartupAuxiliaryTemplate(freshTemplate);
                // A parseable daemon response is not yet a usable mining template.
                // Keep availability false until UpdateJob successfully constructs and
                // installs the first merged-mining job from it.
                PublishAuxiliaryTemplateState(
                    auxiliaryTemplateState.ReportUnavailable());
                logger.Info(() => $"Auxiliary daemon for {auxiliaryCoin.Name} is synched");
                return;
            }

            PublishAuxiliaryTemplateState(
                auxiliaryTemplateState.ReportUnavailable());

            if(!notificationShown)
            {
                logger.Info(() => $"Auxiliary daemon for {auxiliaryCoin.Name} is still syncing");
                notificationShown = true;
            }

            logger.Debug(() => $"Auxiliary daemon reports: " +
                DescribeAuxiliaryTemplateRpcFailure(request));
        } while(await timer.WaitForNextTickAsync(ct));
    }

    private async Task<AuxiliaryTemplateRpcResult> GetAuxBlockTemplateAsync(CancellationToken ct,
        TimeSpan timeout, AuxiliaryTemplateRpcPhase phase)
    {
        // Do not create an RPC attempt after host shutdown has already won. In-flight
        // requests still use the independent token below so completion, deadline, and
        // caller cancellation can be arbitrated exactly once.
        ct.ThrowIfCancellationRequested();

        using var requestCts = new CancellationTokenSource();
        using var deadlineCts = new CancellationTokenSource();
        var callerCancellation = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var callerCancellationRegistration = ct.Register(() =>
            callerCancellation.TrySetResult(true));
        var stopwatch = Stopwatch.StartNew();

        var rpcTask = auxiliaryRpc.ExecuteAsync<AuxBlockTemplate>(logger,
            CreateAuxBlock, requestCts.Token, new[] { auxiliaryPoolConfig.Address });
        var callerCancellationTask = callerCancellation.Task;
        var deadlineTask = Task.Delay(timeout, deadlineCts.Token);

        // Let the RPC task and both cancellation sources compete once. If the RPC wins,
        // its outcome is fixed here and a deadline firing before the continuation resumes
        // cannot retroactively reclassify the completed response as a timeout.
        var completedTask = await Task.WhenAny(rpcTask, callerCancellationTask,
            deadlineTask);
        var callerCancellationWon = completedTask == callerCancellationTask;
        var deadlineWon = completedTask == deadlineTask;

        if(completedTask != rpcTask)
            await requestCts.CancelAsync();

        var response = await rpcTask;
        stopwatch.Stop();
        await deadlineCts.CancelAsync();

        var outcome = ClassifyAuxiliaryTemplateRpcOutcome(response,
            callerCancellationWon, deadlineWon);
        messageBus.SendMessage(new AuxiliaryTemplateRpcTelemetryEvent(
            poolConfig.Id, auxiliaryPoolConfig.Id, phase, outcome,
            stopwatch.Elapsed));

        return new AuxiliaryTemplateRpcResult(response, outcome, timeout);
    }

    internal static AuxiliaryTemplateRpcOutcome ClassifyAuxiliaryTemplateRpcOutcome(
        RpcResponse<AuxBlockTemplate> response, bool callerCancellationWon,
        bool deadlineWon)
    {
        if(callerCancellationWon)
            return AuxiliaryTemplateRpcOutcome.Cancellation;

        if(deadlineWon)
            return AuxiliaryTemplateRpcOutcome.Timeout;

        if(response?.Error == null && response?.Response != null)
            return AuxiliaryTemplateRpcOutcome.Success;

        // RpcClient attaches JSON/protocol parsing failures as inner exceptions. The
        // endpoint replied but did not produce a usable RPC envelope, so keep those
        // distinct from connection and other transport failures.
        if(response?.Error?.InnerException is Newtonsoft.Json.JsonException)
            return AuxiliaryTemplateRpcOutcome.RpcError;

        // RpcClient preserves client-side cancellation and transport failures as
        // inner exceptions. Daemon-originated errors, even if their text happens to
        // be "Cancelled", remain RPC errors instead of being classified by message.
        if(response == null || response.Error?.InnerException != null ||
            response.Error == null)
            return AuxiliaryTemplateRpcOutcome.TransportFailure;

        return AuxiliaryTemplateRpcOutcome.RpcError;
    }

    internal static string DescribeAuxiliaryTemplateRpcFailure(
        AuxiliaryTemplateRpcResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.Outcome switch
        {
            AuxiliaryTemplateRpcOutcome.Timeout =>
                $"timed out after {result.Timeout.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)} ms",
            AuxiliaryTemplateRpcOutcome.Cancellation =>
                "cancelled by host shutdown",
            AuxiliaryTemplateRpcOutcome.RpcError =>
                result.Response?.Error is { } error ? $"RPC error (code {error.Code.ToString(CultureInfo.InvariantCulture)})" : "RPC error",
            AuxiliaryTemplateRpcOutcome.TransportFailure =>
                "transport failure",
            AuxiliaryTemplateRpcOutcome.Success => "completed successfully",
            _ => "unknown auxiliary-template RPC failure",
        };
    }

    private void PublishAuxiliaryTemplateState(
        AuxiliaryTemplateStateTransition transition)
    {
        if(!transition.ShouldPublish)
            return;

        // Gauges are level-triggered: reassert unchanged state so a transient
        // subscriber/metric update failure self-heals on the next refresh. Only the
        // FallbackStarted flag retains edge semantics for its counter.
        messageBus.SendMessage(new AuxiliaryTemplateStateTelemetryEvent(
            poolConfig.Id, auxiliaryPoolConfig.Id, transition.Available,
            transition.Degraded,
            transition.FallbackStarted));

        if(transition.FallbackStarted && transition.Template != null)
        {
            logger.Warn("Auxiliary template updates degraded; using cached block {0} [{1}]", transition.Template.Height, RpcConsumerDiagnostics.BlockHash(transition.Template.Hash));
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "MergedMiningBitcoinJobManager.PublishAuxiliaryTemplateState", stage: RpcConsumerDiagnostics.Stage.Degraded);
        }
        else if(transition.Degraded)
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "MergedMiningBitcoinJobManager.PublishAuxiliaryTemplateState", stage: RpcConsumerDiagnostics.Stage.Degraded);
        else if(transition.Recovered && transition.Template != null)
        {
            logger.Info(() => $"Auxiliary template updates recovered at block {transition.Template.Height} [{RpcConsumerDiagnostics.BlockHash(transition.Template.Hash)}]");
        }
    }

    internal static AuxiliaryTemplateChange ClassifyAuxiliaryTemplateChange(
        AuxBlockTemplate previous, AuxBlockTemplate current) =>
        AuxiliaryTemplateStateMachine.ClassifyChange(previous, current);

    protected override async Task<(bool IsNew, bool Force)> UpdateJob(CancellationToken ct,
        bool forceUpdate, string via = null, string json = null)
    {
        if(!MergedMiningEnabled)
            return await base.UpdateJob(ct, forceUpdate, via, json);

        try
        {
            if(!await MergedIntakeReadyAsync(ct)) return (false,false);
            if(forceUpdate)
                lastJobRebroadcast = clock.Now;

            // BT-stream payloads are snapshots that may wait behind newer poll events. Treat every
            // merged-mining trigger as a refresh signal and fetch the daemon's latest parent tip.
            var parentResponse = await GetBlockTemplateAsync(ct);

            if(parentResponse.Error != null || parentResponse.Response == null)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "MergedMiningBitcoinJobManager.UpdateJob", code: parentResponse.Error?.Code, stage: RpcConsumerDiagnostics.Stage.Unavailable);
                return (false, PreserveForceForVerifiedJob(forceUpdate, ct));
            }

            var previousJob = currentJob as MergedMiningBitcoinJob;
            var blockTemplate = parentResponse.Response;

            var previousAuxiliaryTemplate = previousJob?.AuxiliaryBlockTemplate ??
                StartupAuxiliaryTemplate;
            var shouldRefreshAuxiliaryTemplate = ShouldRefreshAuxiliaryTemplate(via,
                previousAuxiliaryTemplate != null);
            AuxBlockTemplate auxiliaryTemplate;

            if(!shouldRefreshAuxiliaryTemplate)
            {
                // Parent block-template stream events cannot prove that the auxiliary daemon has
                // recovered. Reuse the cached template without changing the degraded state.
                auxiliaryTemplate = previousAuxiliaryTemplate;
                auxiliaryTemplateState.ObserveUnrefreshedTemplate();
            }
            else
            {
                var auxiliaryTemplateTimeout = previousAuxiliaryTemplate == null
                    ? AuxiliaryStartupTimeout
                    : GetAuxiliaryTemplatePollTimeout();
                var auxiliaryRequest = await GetAuxBlockTemplateAsync(ct,
                    auxiliaryTemplateTimeout, AuxiliaryTemplateRpcPhase.Refresh);
                ct.ThrowIfCancellationRequested();

                var hasAuxiliaryTemplate = TryResolveAuxiliaryTemplate(
                    previousAuxiliaryTemplate, auxiliaryRequest,
                    out auxiliaryTemplate, out var usedCachedAuxiliaryTemplate);

                if(!hasAuxiliaryTemplate)
                {
                    // With no usable template there cannot be an earlier cached
                    // fallback episode; publish the unavailable level directly.
                    PublishAuxiliaryTemplateState(
                        auxiliaryTemplateState.ReportUnavailable());
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "MergedMiningBitcoinJobManager.UpdateJob");
                    return (false, PreserveForceForVerifiedJob(forceUpdate, ct));
                }

                if(usedCachedAuxiliaryTemplate)
                {
                    var error = DescribeAuxiliaryTemplateRpcFailure(auxiliaryRequest);
                    // Cached fallback can become degraded immediately only when an
                    // auxiliary template is already installed in the active job.
                    PublishAuxiliaryTemplateState(
                        auxiliaryTemplateState.ObserveCachedTemplate(
                            auxiliaryTemplate,
                            previousJob?.AuxiliaryBlockTemplate != null,
                            error));
                }
                else
                {
                    // Receiving a fresh response does not prove that it can produce a
                    // usable merged-mining job. Commit recovery only after the fresh
                    // template is installed, or after proving that the active job
                    // already contains the identical template.
                    // Deliberately preserve the original first-job predicate here;
                    // it is not the inverse of the cached installed-template check.
                    auxiliaryTemplateState.ObserveFreshTemplate(auxiliaryTemplate,
                        firstJob: previousJob == null);
                }
            }

            var parentIsNew = IsNewParentTemplate(previousJob?.BlockTemplate, blockTemplate);

            var auxiliaryChange = ClassifyAuxiliaryTemplateChange(
                previousJob?.AuxiliaryBlockTemplate, auxiliaryTemplate);
            var auxiliaryIsNew = auxiliaryChange != AuxiliaryTemplateChange.None;

            if(parentIsNew)
                messageBus.NotifyChainHeight(poolConfig.Id, blockTemplate.Height, poolConfig.Template);

            if(auxiliaryChange == AuxiliaryTemplateChange.ChainTip)
                messageBus.NotifyChainHeight(auxiliaryPoolConfig.Id, auxiliaryTemplate.Height,
                    auxiliaryPoolConfig.Template);

            if(parentIsNew || auxiliaryIsNew || forceUpdate)
            {
                MergedMiningBitcoinJob job;

                try
                {
                    job = CreateMergedMiningJob(blockTemplate, auxiliaryTemplate);
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {
                    PublishAuxiliaryTemplateState(
                        auxiliaryTemplateState.JobInstallationFailed(
                            previousJob?.AuxiliaryBlockTemplate));

                    throw;
                }

                if(parentIsNew)
                {
                    logger.Info(() => via != null
                        ? $"Detected new parent block {blockTemplate.Height} [{via}]"
                        : $"Detected new parent block {blockTemplate.Height}");

                    BlockchainStats.LastNetworkBlockTime = clock.Now;
                    BlockchainStats.BlockHeight = blockTemplate.Height;
                    BlockchainStats.NetworkDifficulty = job.Difficulty;
                    BlockchainStats.NextNetworkTarget = blockTemplate.Target;
                    BlockchainStats.NextNetworkBits = blockTemplate.Bits;
                }
                else if(auxiliaryChange == AuxiliaryTemplateChange.ChainTip)
                {
                    logger.Info(() => $"Detected new auxiliary block {auxiliaryTemplate.Height} [{auxiliaryTemplate.Hash}]");
                }
                else if(auxiliaryChange == AuxiliaryTemplateChange.Template)
                {
                    logger.Debug(() => $"Detected auxiliary template update {auxiliaryTemplate.Height} [{auxiliaryTemplate.Hash}]");
                }
                else
                {
                    logger.Debug(() => via != null
                        ? $"Merged template update {blockTemplate.Height} [{via}]"
                        : $"Merged template update {blockTemplate.Height}");
                }

                Volatile.Write(ref currentJob, job);
                PublishAuxiliaryTemplateState(
                    auxiliaryTemplateState.JobInstalled(auxiliaryTemplate,
                        previousJob == null));
            }
            else
                PublishAuxiliaryTemplateState(
                    auxiliaryTemplateState.NoJobRequired(auxiliaryTemplate));

            // Every successful forced path installed a verified job above, so
            // retaining Force here is the intentional existing-work rebroadcast.
            return (parentIsNew || auxiliaryIsNew, forceUpdate);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {
            return (false, false);
        }
        catch(OperationCanceledException)
        {
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MergedMiningBitcoinJobManager.UpdateJob", failure: ex);
        }
        finally
        {
            // Cancellation and unrelated failures must not leak pending intent into
            // the next update or publish state corrections during shutdown.
            auxiliaryTemplateState.AbandonPendingObservation();
        }

        return (false, PreserveForceForVerifiedJob(forceUpdate, ct));
    }

    internal void CacheStartupAuxiliaryTemplate(AuxBlockTemplate auxiliaryTemplate)
        => auxiliaryTemplateState.CacheStartupTemplate(auxiliaryTemplate);

    protected virtual MergedMiningBitcoinJob CreateMergedMiningJob(BlockTemplate blockTemplate,
        AuxBlockTemplate auxiliaryTemplate)
    {
        var job = new MergedMiningBitcoinJob();
        job.InitMerged(blockTemplate, auxiliaryTemplate, NextJobId(), poolConfig,
            extraPoolConfig, clusterConfig, clock, poolAddressDestination, network, isPoS,
            ShareMultiplier, parentCoin.CoinbaseHasherValue, parentCoin.HeaderHasherValue,
            !isPoS ? parentCoin.BlockHasherValue :
                parentCoin.PoSBlockHasherValue ?? parentCoin.BlockHasherValue);
        return job;
    }

    private TimeSpan GetAuxiliaryTemplatePollTimeout()
    {
        return mergedMiningConfig?.AuxiliaryTemplatePollTimeoutMs > 0
            ? TimeSpan.FromMilliseconds(mergedMiningConfig.AuxiliaryTemplatePollTimeoutMs)
            : DefaultAuxiliaryTemplatePollTimeout;
    }

    internal static bool IsNewParentTemplate(BlockTemplate previous, BlockTemplate current)
    {
        if(current == null)
            return false;

        if(previous == null)
            return true;

        return !string.Equals(previous.PreviousBlockhash, current.PreviousBlockhash,
                StringComparison.OrdinalIgnoreCase) ||
            current.Height > previous.Height;
    }

    internal static bool ShouldRefreshAuxiliaryTemplate(string via, bool hasCachedTemplate)
    {
        if(!hasCachedTemplate)
            return true;

        return via is not JobRefreshBy.BlockTemplateStream and
            not JobRefreshBy.BlockTemplateStreamRefresh;
    }

    internal static bool TryResolveAuxiliaryTemplate(AuxBlockTemplate previous,
        AuxiliaryTemplateRpcResult result, out AuxBlockTemplate template,
        out bool usedCached)
    {
        var freshTemplate = result?.Outcome == AuxiliaryTemplateRpcOutcome.Success
            ? result.Response?.Response
            : null;
        if(freshTemplate != null)
        {
            template = freshTemplate;
            usedCached = false;
            return true;
        }

        template = previous;
        usedCached = previous != null;
        return previous != null;
    }

    internal async Task<AuxiliaryAddressValidation> ValidateAuxiliaryAddressAsync(string address,
        CancellationToken ct)
    {
        if(!MergedMiningEnabled)
            return AuxiliaryAddressValidation.Valid;

        if(string.IsNullOrWhiteSpace(address))
            return mergedMiningConfig.RequireAuxAddress
                ? AuxiliaryAddressValidation.Invalid
                : AuxiliaryAddressValidation.Valid;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(AuxiliaryAddressValidationTimeout);
        var result = await auxiliaryRpc.ExecuteAsync<ValidateAddressResponse>(logger,
            BitcoinCommands.ValidateAddress, cts.Token, new[] { address });
        var validation = ClassifyAuxiliaryAddressValidation(result);

        if(validation == AuxiliaryAddressValidation.Valid)
            validatedAuxiliaryAddresses.Add(address);
        else if(validation == AuxiliaryAddressValidation.Invalid)
            validatedAuxiliaryAddresses.Remove(address);
        else if(ResolveAuxiliaryAddressValidation(validation,
                    validatedAuxiliaryAddresses.Contains(address)) ==
                AuxiliaryAddressValidation.Valid)
        {
            logger.Debug(() => $"Reusing previously validated auxiliary payout address while '{auxiliaryPoolConfig.Id}' address validation is unavailable");
            validation = AuxiliaryAddressValidation.Valid;
        }

        return validation;
    }

    internal static AuxiliaryAddressValidation ResolveAuxiliaryAddressValidation(
        AuxiliaryAddressValidation validation, bool previouslyValidated)
    {
        return validation == AuxiliaryAddressValidation.Unavailable && previouslyValidated
            ? AuxiliaryAddressValidation.Valid
            : validation;
    }

    internal static AuxiliaryAddressValidation ClassifyAuxiliaryAddressValidation(
        RpcResponse<ValidateAddressResponse> result)
    {
        if(result?.Error != null || result?.Response == null)
            return AuxiliaryAddressValidation.Unavailable;

        return result.Response.IsValid
            ? AuxiliaryAddressValidation.Valid
            : AuxiliaryAddressValidation.Invalid;
    }

    public override async ValueTask<Share> SubmitShareAsync(StratumConnection worker, object submission,
        CancellationToken ct)
    {
        if(!MergedMiningEnabled)
            return await base.SubmitShareAsync(worker, submission, ct);

        Contract.RequiresNonNull(worker);
        Contract.RequiresNonNull(submission);

        if(submission is not object[] submitParams || submitParams.Length < 5)
            throw new StratumException(StratumError.Other, "invalid params");

        var context = worker.ContextAs<MergedMiningBitcoinWorkerContext>();
        if(auxiliaryPoolConfig.PaymentProcessing.PayoutScheme != PayoutScheme.SOLO &&
           string.IsNullOrWhiteSpace(context.AuxiliaryMiner))
            throw new StratumException(StratumError.UnauthorizedWorker,
                "auxiliary payout address is required for pooled merged mining");

        var workerValue = (submitParams[0] as string)?.Trim();
        var jobId = submitParams[1] as string;
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;
        var versionBits = context.VersionRollingMask.HasValue && submitParams.Length > 5
            ? submitParams[5] as string
            : null;

        if(string.IsNullOrEmpty(workerValue))
            throw new StratumException(StratumError.Other, "missing or invalid workername");

        if(!await MergedIntakeReadyAsync(ct))
            throw new MergedIntakePausedException();
        MergedMiningBitcoinJob job;
        lock(context)
        {
            job = context.GetJob(jobId) as MergedMiningBitcoinJob;
        }

        if(job == null)
            throw new StratumException(StratumError.JobNotFound, "job not found");

        using var candidatePreparation = BeginCandidatePreparation();
        var result = ProcessMergedShare(job, worker, extraNonce2, nTime, nonce, versionBits);
        context.MarkProofAccepted();
        var share = result.Share;

        share.PoolId = poolConfig.Id;
        share.IpAddress = worker.RemoteEndpoint?.Address?.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Source = clusterConfig.ClusterName;
        var now = clock.Now;
        EnsureStatisticalShareSession(context, share, poolConfig.Id,
            share.IpAddress, now);
        share.Created = now;
        var hasCandidate = share.IsBlockCandidate || !string.IsNullOrEmpty(result.AuxPowHex);
        if(usesPairedAccounting)
            share.AccountingId = hasCandidate && ProofHex.IsExact(result.ParentHeaderHex, 160)
                ? AuxPowBlockConfirmation.WinningProofId(result.ParentHeaderHex).ToString("N")
                : ShareAccounting.CreateId();
        TaskCompletionSource<bool> candidateStart = null;
        Task<bool[]> candidateOperation = null;

        if(!hasCandidate)
        {
            // Validation is complete and this proof cannot produce a block. Shutdown does not
            // need to wait for the remaining ordinary statistical-share publication.
            candidatePreparation.Dispose();
        }
        else
        {
            // Reserve manager ownership synchronously as soon as proof validation identifies a
            // candidate. The start gate preserves statistical-share ordering without leaving a
            // host-shutdown gap before the operation becomes visible to the drain coordinator.
            candidateStart = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            candidateOperation = StartCandidateOperationAsync(operationToken =>
                SubmitCandidatePathsAsync(worker, context, result, share, operationToken),
                candidatePreparation, candidateStart.Task);
        }

        Exception statisticalError = null;
        try
        {
            result.PooledAdmissionFailed = hasCandidate && usesPairedAccounting;
            if(usesPairedAccounting && !string.IsNullOrWhiteSpace(context.AuxiliaryMiner))
            {
                share.AccountingRole = ShareAccountingRole.Parent;
                share.RewardBasisSatoshis = job.RewardBasisSatoshis;
                share.PreserveCreated = true;
                share.PairedShare = CreateAuxiliaryShareProjection(context, result,
                    share, now);
                Miningcore.Mining.ShareAccounting.AttachPpsCreditEvidence(
                    poolConfig, share);
                Miningcore.Mining.ShareAccounting.AttachPpsCreditEvidence(
                    auxiliaryPoolConfig, share.PairedShare);
            }
            else if(usesPairedAccounting)
            {
                share.AccountingRole = ShareAccountingRole.Single;
                share.RewardBasisSatoshis = job.RewardBasisSatoshis;
                share.PreserveCreated = true;
                Miningcore.Mining.ShareAccounting.AttachPpsCreditEvidence(
                    poolConfig, share);
            }
            else
            {
                // SOLO/SOLO proofs are ordinary statistical shares. Normalize every
                // accounting-only field defensively before crossing the persistence boundary.
                share.AccountingId = null;
                share.AccountingRole = ShareAccountingRole.None;
                share.RewardBasisSatoshis = 0;
                share.PpsCalculatedAmount = null;
                share.PpsArithmeticVersion = 0;
                share.PairedShare = null;
            }

            var statisticalShare = CreateStatisticalShare(share);
            statisticalShare.RequiresMergedLedger=usesPairedAccounting;
            if(hasCandidate)
            {
                if(share.IsBlockCandidate && RequiresWinningShare(poolConfig))
                {
                    var row = CreateParentBlockOnlyShare(share);
                    row.BlockType = "merged-parent-uncertain";
                    row.TransactionConfirmationData = AuxPowBlockConfirmation.ReservationPrefix +
                        AuxPowBlockConfirmation.CreateParentUncertain(row.BlockHash);
                    result.ParentReservation = row;
                }
                if(!string.IsNullOrEmpty(result.AuxPowHex) && RequiresWinningShare(auxiliaryPoolConfig) &&
                    !string.IsNullOrWhiteSpace(context.AuxiliaryMiner))
                {
                    var template = result.AuxiliaryBlockTemplate;
                    result.AuxiliaryReservation = new Share
                    {
                        BlockOnly = true, IsBlockCandidate = true, PoolId = auxiliaryPoolConfig.Id,
                        BlockType = "auxpow-claim", BlockHeight = template.Height, BlockHash = template.Hash,
                        OrdinaryRewardPolicy = rewardTerms.Auxiliary,
                        Created = now, Miner = context.AuxiliaryMiner, Source = share.Source,
                        NetworkDifficulty = result.AuxiliaryDifficulty,
                        WinningAccountingId = ShareAccounting.ParseCanonicalId(share.AccountingId),
                        TransactionConfirmationData = AuxPowBlockConfirmation.ReservationPrefix +
                            AuxPowBlockConfirmation.CreateClaim(template.Hash, result.ParentHeaderHex)
                    };
                }
                var reservations = new[] {result.ParentReservation, result.AuxiliaryReservation}.OfType<Share>().ToArray();
                if(reservations.Length != 0 || poolConfig.PaymentProcessing.PayoutScheme == PayoutScheme.PPS ||
                    auxiliaryPoolConfig.PaymentProcessing.PayoutScheme == PayoutScheme.PPS)
                {
                    // This validated proof is owned by the manager, not the miner's socket.
                    if(!ProofHex.IsExact(result.ParentHeaderHex,160))
                        throw new InvalidDataException("A pooled merged candidate requires its exact parent header");
                    using var admission = new CancellationTokenSource(BlockSubmissionTimeout);
                    try
                    {
                        await blockCandidateRecorder.ReserveMergedCandidatesAsync(reservations, statisticalShare, admission.Token);
                    }
                    catch(LedgerVerificationException)
                    {
                        // The write saw a newer route than the cached intake probe.
                        // Don't keep offering work for the remainder of its TTL.
                        await ledgerProbeGate.WaitAsync();
                        try
                        {
                            var prior = Volatile.Read(ref lastLedgerProbe);
                            Volatile.Write(ref lastLedgerProbe,new LedgerProbe(LedgerClock.GetTimestamp(),false,false));
                            if(prior?.Ready != false) ReportLedgerReadiness(false);
                        }
                        finally { ledgerProbeGate.Release(); }
                        throw;
                    }
                }
                result.PooledAdmissionFailed = false;
            }
            messageBus.SendMessage(statisticalShare);
            share.SetPersistenceAdmission(statisticalShare.PersistenceAdmission);
            share.StatisticalRecordEmitted = true;
        }
        catch(Exception ex)
        {
            statisticalError = ex;
            if(result.PooledAdmissionFailed)
            {
                if(share.IsBlockCandidate && RequiresCandidateAdmission(poolConfig))
                    ReportUnsubmittedCandidate(poolConfig.Id, share.BlockHeight, share.BlockHash);
                if(!string.IsNullOrEmpty(result.AuxPowHex) && RequiresCandidateAdmission(auxiliaryPoolConfig))
                    ReportUnsubmittedCandidate(auxiliaryPoolConfig.Id, result.AuxiliaryBlockTemplate.Height, result.AuxiliaryBlockTemplate.Hash);
            }
        }
        finally
        {
            // A synchronous telemetry subscriber failure must not strand a validated candidate.
            candidateStart?.TrySetResult(true);
        }

        try
        {
            if(candidateOperation != null)
                await candidateOperation;
        }
        catch(Exception candidateError) when(statisticalError != null)
        {
            throw new AggregateException(
                "Merged-mining accounting failed and an independent candidate path also failed",
                statisticalError, candidateError);
        }

        if(statisticalError != null)
            ExceptionDispatchInfo.Capture(statisticalError).Throw();

        return share;
    }

    protected virtual MergedMiningShareResult ProcessMergedShare(
        MergedMiningBitcoinJob job, StratumConnection worker, string extraNonce2,
        string nTime, string nonce, string versionBits) =>
        job.ProcessShareMerged(worker, extraNonce2, nTime, nonce, versionBits);

    internal Share CreateAuxiliaryShareProjection(
        MergedMiningBitcoinWorkerContext context, MergedMiningShareResult result,
        Share parent, DateTime created)
    {
        var parentMultiplier = parentCoin.ShareMultiplier;
        var auxiliaryMultiplier = auxiliaryCoin.ShareMultiplier;
        if(!double.IsFinite(parentMultiplier) || parentMultiplier <= 0 ||
           !double.IsFinite(auxiliaryMultiplier) || auxiliaryMultiplier <= 0)
            throw new InvalidDataException(
                "Merged-mining templates require positive finite share multipliers");

        // The supported LTC/DOGE contract has no auxiliary consensus deductions, so DOGE's raw
        // coinbase value is its spendable pool reward basis. Any future #113 generalisation must
        // supply a typed post-deduction basis rather than reusing this DOGE-specific assumption.
        var rewardSatoshis = result.AuxiliaryBlockTemplate.CoinbaseValue;

        if(rewardSatoshis <= 0 || rewardSatoshis != decimal.Truncate(rewardSatoshis) ||
           rewardSatoshis > long.MaxValue)
            throw new InvalidDataException(
                "Auxiliary reward basis must be a positive whole-satoshi amount");

        return new Share
        {
            PoolId = auxiliaryPoolConfig.Id,
            Miner = context.AuxiliaryMiner,
            Worker = parent.Worker,
            UserAgent = parent.UserAgent,
            IpAddress = parent.IpAddress,
            Source = parent.Source,
            Difficulty = parent.Difficulty * parentMultiplier / auxiliaryMultiplier,
            ShareDifficulty = parent.ShareDifficulty,
            ActualDifficulty = parent.ShareDifficulty / auxiliaryMultiplier,
            SessionId = parent.SessionId,
            PreserveCreated = true,
            AccountingId = parent.AccountingId,
            AccountingRole = ShareAccountingRole.Auxiliary,
            RewardBasisSatoshis = (long) rewardSatoshis,
            BlockHeight = result.AuxiliaryBlockTemplate.Height,
            NetworkDifficulty = result.AuxiliaryDifficulty,
            Created = created,
        };
    }

    internal CandidatePreparationLease BeginCandidatePreparation()
    {
        lock(candidateOperationsLock)
        {
            if(candidateOperationsQuiescing)
                throw new OperationCanceledException(
                    "Merged-mining share processing is quiescing for shutdown");

            candidatePreparations++;
            return new CandidatePreparationLease(this);
        }
    }

    internal Task<bool[]> StartCandidateOperationAsync(
        Func<CancellationToken, Task<bool[]>> operation,
        CandidatePreparationLease preparation, Task startSignal = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(preparation);

        var operationId = Interlocked.Increment(ref nextCandidateOperationId);
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        lock(candidateOperationsLock)
        {
            if(preparation.Owner != this || preparation.Completed)
                throw new InvalidOperationException(
                    "Candidate preparation lease is not active for this manager");

            // Candidate registration and preparation release are one atomic handoff. A shutdown
            // drain can therefore never observe both counters at zero between validation and
            // ownership transfer.
            candidateOperations.Add(operationId, completion);
            preparation.Completed = true;
            candidatePreparations--;
        }

        var task = ExecuteCandidateOperationAsync(operation, startSignal);
        _ = ObserveCandidateOperationAsync(operationId, completion, task);
        return task;
    }

    private static async Task<bool[]> ExecuteCandidateOperationAsync(
        Func<CancellationToken, Task<bool[]>> operation, Task startSignal)
    {
        if(startSignal != null)
            await startSignal;

        using var deadline = new CancellationTokenSource(BlockSubmissionTimeout);
        return await operation(deadline.Token);
    }

    protected virtual async Task<bool[]> SubmitCandidatePathsAsync(StratumConnection worker,
        MergedMiningBitcoinWorkerContext context, MergedMiningShareResult result,
        Share share, CancellationToken operationToken)
    {
        Task<bool> parentSubmission = null;
        Task<bool> auxiliarySubmission = null;

        if(share.IsBlockCandidate && !(result.PooledAdmissionFailed && RequiresCandidateAdmission(poolConfig)))
        {
            logger.Info(() => $"Submitting parent block {share.BlockHeight} [{share.BlockHash}]");
            parentSubmission = SubmitAndPersistParentBlockAsync(share,
                result.ParentBlockHex, operationToken, result.ParentReservation);
        }

        if(!string.IsNullOrEmpty(result.AuxPowHex) && !(result.PooledAdmissionFailed && RequiresCandidateAdmission(auxiliaryPoolConfig)))
            auxiliarySubmission = SubmitAuxiliaryBlockAsync(worker, context, result,
                operationToken);

        var blockFoundSignaled = 0;
        async Task<bool> TrackAcceptedSubmissionAsync(Task<bool> submission)
        {
            var accepted = await submission;
            if(accepted && Interlocked.CompareExchange(ref blockFoundSignaled, 1, 0) == 0)
                OnBlockFound();

            return accepted;
        }

        var submissions = new Task<bool>[] { parentSubmission, auxiliarySubmission }
            .Where(x => x != null)
            .Select(TrackAcceptedSubmissionAsync)
            .ToArray();

        // The internal deadline bounds daemon RPC and attribution only. Persistence
        // deliberately ignores miner and RPC cancellation and follows the database
        // retry/recovery-journal policy, so the complete drain can exceed ten seconds.
        // Drain both chains before propagating an error so an accepted peer result is
        // never left unobserved or unpersisted.
        return await DrainSubmissionTasksAsync(submissions);
    }

    private async Task ObserveCandidateOperationAsync(long operationId,
        TaskCompletionSource<bool> completion, Task operation)
    {
        try
        {
            await operation;
        }
        catch(Exception ex)
        {
            // The Stratum request path normally observes this exception too. The manager-level
            // observer is required for EOF races where DispatchAsync has already stopped
            // awaiting the request processor.
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MergedMiningBitcoinJobManager.ObserveCandidateOperationAsync", failure: ex);
        }
        finally
        {
            lock(candidateOperationsLock)
            {
                candidateOperations.Remove(operationId);
                TryCompleteCandidateQuiescenceLocked();
            }

            completion.TrySetResult(true);
        }
    }

    public async Task DrainCandidateOperationsAsync()
    {
        Task quiescence;
        blockCandidateRecorder.BeginShutdown();

        lock(candidateOperationsLock)
        {
            candidateOperationsQuiescing = true;
            if(candidatePreparations == 0 && candidateOperations.Count == 0)
                return;

            candidateQuiescence ??= new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            quiescence = candidateQuiescence.Task;
            logger.Info(() => $"Waiting for {candidatePreparations} merged-mining proof validation(s) and {candidateOperations.Count} candidate operation(s)");
        }

        await quiescence;
    }

    private void ReleaseCandidatePreparation(CandidatePreparationLease preparation)
    {
        lock(candidateOperationsLock)
        {
            if(preparation.Owner != this || preparation.Completed)
                return;

            preparation.Completed = true;
            candidatePreparations--;
            TryCompleteCandidateQuiescenceLocked();
        }
    }

    private void TryCompleteCandidateQuiescenceLocked()
    {
        if(candidateOperationsQuiescing && candidatePreparations == 0 &&
            candidateOperations.Count == 0)
            candidateQuiescence?.TrySetResult(true);
    }

    internal sealed class CandidatePreparationLease : IDisposable
    {
        internal CandidatePreparationLease(MergedMiningBitcoinJobManager owner)
        {
            Owner = owner;
        }

        internal MergedMiningBitcoinJobManager Owner { get; }
        internal bool Completed { get; set; }

        public void Dispose() => Owner.ReleaseCandidatePreparation(this);
    }

    internal async Task<bool> SubmitAndPersistParentBlockAsync(Share share,
        string blockHex, CancellationToken ct, Share reservation = null)
    {
        SubmitResult acceptResponse;

        try
        {
            acceptResponse = await SubmitParentBlockWithReconciliationAsync(share,
                blockHex, ct);
        }
        catch(StratumException)
        {
            throw;
        }
        catch(Exception ex)
        {
            // Local proof validation has already succeeded. A malformed/missing JSON-RPC batch,
            // transport exception or operation timeout cannot prove that litecoind rejected the
            // candidate, so persist an exact-hash marker for normal active-chain reconciliation.
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MergedMiningBitcoinJobManager.SubmitAndPersistParentBlockAsync", failure: ex);
            acceptResponse = new SubmitResult(false, null, true);
        }
        share.IsBlockCandidate = acceptResponse.Accepted;

        if(share.IsBlockCandidate)
        {
            share.BlockType = "merged-parent";
            share.TransactionConfirmationData = acceptResponse.CoinbaseTx;
            logger.Info(() => $"Parent daemon accepted block {share.BlockHeight} [{share.BlockHash}] (miner identity withheld)");
        }
        else if(acceptResponse.Ambiguous)
        {
            share.IsBlockCandidate = true;
            share.BlockType = "merged-parent-uncertain";
            share.TransactionConfirmationData =
                AuxPowBlockConfirmation.CreateParentUncertain(share.BlockHash);
            logger.Warn(() => $"Parent submission outcome for block {share.BlockHeight} [{share.BlockHash}] is uncertain; durable reconciliation queued");
        }
        else
        {
            share.TransactionConfirmationData = null;
            if(reservation != null)
                await PersistReservationRejectionAsync(reservation);
        }

        if(share.IsBlockCandidate)
        {
            await blockCandidateRecorder.PersistBlockCandidateAsync(
                CreateParentBlockOnlyShare(share));
            MarkParentBlockRecordEmitted(share);
        }

        return acceptResponse.Accepted;
    }

    internal static async Task<bool[]> DrainSubmissionTasksAsync(
        IEnumerable<Task<bool>> submissions)
    {
        ArgumentNullException.ThrowIfNull(submissions);

        var all = Task.WhenAll(submissions);

        try
        {
            // Task.WhenAll does not fail until every supplied task has reached a terminal state
            // and observes every task exception, which is the independent-chain drain contract.
            return await all;
        }

        catch
        {
            if(all.Exception?.InnerExceptions.Count > 1)
                throw new AggregateException(
                    "Multiple merged-mining submission paths failed",
                    all.Exception.InnerExceptions);

            throw;
        }
    }

    internal static void MarkParentBlockRecordEmitted(Share share)
    {
        ArgumentNullException.ThrowIfNull(share);

        // The durable block-only copy is now the sole candidate record. Return the original
        // proof as an ordinary statistical share so both current and pre-merged-mining relay
        // receivers cannot attempt a second block insert during a rolling deployment.
        share.BlockRecordEmitted = true;
        share.IsBlockCandidate = false;
        share.BlockType = null;
        share.TransactionConfirmationData = null;
    }

    internal static Share CreateStatisticalShare(Share share)
    {
        ArgumentNullException.ThrowIfNull(share);

        return new Share
        {
            PoolId = share.PoolId,
            Miner = share.Miner,
            Worker = share.Worker,
            UserAgent = share.UserAgent,
            IpAddress = share.IpAddress,
            Source = share.Source,
            Difficulty = share.Difficulty,
            ShareDifficulty = share.ShareDifficulty,
            ActualDifficulty = share.ActualDifficulty,
            SessionId = share.SessionId,
            PreserveCreated = share.PreserveCreated || share.IsBlockCandidate,
            AccountingId = share.AccountingId,
            AccountingRole = share.AccountingRole,
            RewardBasisSatoshis = share.RewardBasisSatoshis,
            PpsCalculatedAmount = share.PpsCalculatedAmount,
            PpsArithmeticVersion = share.PpsArithmeticVersion,
            PairedShare = share.PairedShare,
            BlockHeight = share.BlockHeight,
            BlockReward = share.BlockReward,
            BlockRewardDouble = share.BlockRewardDouble,
            NetworkDifficulty = share.NetworkDifficulty,
            Created = share.Created,
        };
    }

    internal static string EnsureStatisticalShareSession(
        MergedMiningBitcoinWorkerContext context, Share share, string poolId,
        string ipAddress, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(share);

        lock(context)
        {
            if(string.IsNullOrEmpty(context.SessionId))
            {
                context.SessionId = WorkerSessionTracker.GetOrCreateSessionId(
                    poolId, context.Miner, context.Worker, ipAddress, nowUtc);
            }

            share.SessionId = context.SessionId;
            return context.SessionId;
        }
    }

    internal static bool RequiresWinningShare(PoolConfig pool) =>
        pool?.PaymentProcessing?.PayoutScheme is PayoutScheme.PROP or PayoutScheme.PPLNS or PayoutScheme.PPLNSBF;

    private static bool RequiresCandidateAdmission(PoolConfig pool) =>
        RequiresWinningShare(pool) || pool?.PaymentProcessing?.PayoutScheme == PayoutScheme.PPS;

    private void ReportUnsubmittedCandidate(string pool, long height, string hash)
    {
        var message = $"Pool {pool}, height {height}, proof {RpcConsumerDiagnostics.BlockHash(hash)}: durable accounting admission was not confirmed. No daemon submission was started on this side; the reward may be forfeited. Check the shared ledger before recovery.";
        logger.Warn(message);
        try { messageBus.SendMessage(new AdminNotification("Merged candidate not submitted", message,
            AdminNotificationImportance.FinancialOrSecurity, pool)); }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MergedMiningBitcoinJobManager.ReportUnsubmittedCandidate", failure: ex);
        }
    }

    private Share CreateParentBlockOnlyShare(Share share)
    {
        return new Share
        {
            PoolId = share.PoolId,
            Miner = share.Miner,
            Worker = share.Worker,
            UserAgent = share.UserAgent,
            IpAddress = share.IpAddress,
            Source = share.Source,
            Difficulty = share.Difficulty,
            ShareDifficulty = share.ShareDifficulty,
            ActualDifficulty = share.ActualDifficulty,
            SessionId = share.SessionId,
            BlockOnly = true,
            WinningAccountingId = RequiresWinningShare(poolConfig) && share.AccountingId != null ?
                ShareAccounting.ParseCanonicalId(share.AccountingId) : null,
            BlockHeight = share.BlockHeight,
            BlockReward = share.BlockReward,
            BlockRewardDouble = share.BlockRewardDouble,
            BlockHash = share.BlockHash,
            BlockType = share.BlockType,
            OrdinaryRewardPolicy = rewardTerms.Parent,
            IsBlockCandidate = true,
            TransactionConfirmationData = share.TransactionConfirmationData,
            NetworkDifficulty = share.NetworkDifficulty,
            Created = share.Created,
        };
    }

    private Task PersistReservationRejectionAsync(Share reservation)
    {
        // The outcome must survive a disconnected sender even for a definitive rejection.
        reservation.TransactionConfirmationData = AuxPowBlockConfirmation.RejectionPrefix + reservation.TransactionConfirmationData;
        return blockCandidateRecorder.PersistBlockCandidateAsync(reservation);
    }

    protected virtual async Task<SubmitResult> SubmitParentBlockWithReconciliationAsync(Share share,
        string blockHex, CancellationToken ct)
    {
        var result = await SubmitBlockAsync(share, blockHex, ct, false);
        if(result.Duplicate && !string.IsNullOrEmpty(result.CoinbaseTx))
        {
            logger.Warn(() => $"Parent submission returned duplicate, but block {share.BlockHeight} [{share.BlockHash}] is active on the daemon");
            return new SubmitResult(true, result.CoinbaseTx);
        }

        if(result.Accepted || !result.Ambiguous)
            return result;

        using var cts = CreateAmbiguousLookupCancellationTokenSource(ct);
        var response = await rpc.ExecuteAsync<DaemonBlock>(logger, BitcoinCommands.GetBlock,
            cts.Token, new object[] { share.BlockHash });
        var lookupResult = ClassifyParentBlockLookup(share.BlockHash, response,
            out var coinbaseTransaction);

        if(lookupResult == ParentBlockLookupResult.Accepted)
        {
            logger.Warn(() => $"Parent submission response was ambiguous, but block {share.BlockHeight} [{share.BlockHash}] is present on the daemon");
            return new SubmitResult(true, coinbaseTransaction);
        }

        if(lookupResult == ParentBlockLookupResult.MissingCoinbase)
        {
            logger.Warn(() => $"Parent block {share.BlockHeight} [{share.BlockHash}] is active but its coinbase transaction is unavailable; durable reconciliation queued");
            return new SubmitResult(false, null, true, result.Duplicate);
        }

        if(lookupResult == ParentBlockLookupResult.KnownInactive)
        {
            logger.Warn(() => $"Parent submission response was ambiguous, but block {share.BlockHeight} [{share.BlockHash}] is known only outside the active chain");
            return new SubmitResult(false, null, false, result.Duplicate);
        }

        return result;
    }

    private async Task<bool> SubmitAuxiliaryBlockAsync(StratumConnection worker,
        MergedMiningBitcoinWorkerContext context, MergedMiningShareResult result, CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(context.AuxiliaryMiner))
        {
            logger.Warn(() => $"Skipping auxiliary block {result.AuxiliaryBlockTemplate.Height}: worker supplied no auxiliary address");
            return false;
        }

        var template = result.AuxiliaryBlockTemplate;
        logger.Info(() => $"Submitting auxiliary block {template.Height} [{template.Hash}]");

        var submitResponse = await auxiliaryRpc.ExecuteAsync<JToken>(logger, SubmitAuxBlock, ct,
            new object[] { template.Hash, result.AuxPowHex });

        var submissionResult = ClassifyAuxiliarySubmissionResponse(submitResponse);
        var accepted = false;
        var uncertain = false;

        if(RequiresAuxiliaryProofLookup(submissionResult))
        {
            var lookupResult = await GetAuxiliaryBlockLookupResultAsync(template.Hash,
                result.ParentHeaderHex, ct);
            (accepted, uncertain) = ClassifyAuxiliarySubmissionOutcome(
                submissionResult, lookupResult);

            if(accepted)
                logger.Info(() => $"Auxiliary block {template.Height} [{template.Hash}] is active with the submitted parent proof");
            else if(lookupResult == AuxiliaryBlockLookupResult.LostToDifferentProof)
                logger.Warn(() => $"Auxiliary block {template.Height} [{template.Hash}] is active, but was accepted with a different parent proof");
            else if(lookupResult == AuxiliaryBlockLookupResult.Orphaned)
                logger.Warn(() => $"Auxiliary block {template.Height} [{template.Hash}] is known by the daemon but is not active");
        }

        if(!accepted && !uncertain)
        {
            if(result.AuxiliaryReservation != null)
                await PersistReservationRejectionAsync(result.AuxiliaryReservation);
            logger.Warn("Auxiliary block {0} [{1}] was not accepted", template.Height, RpcConsumerDiagnostics.BlockHash(template.Hash));
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "MergedMiningBitcoinJobManager.SubmitAuxiliaryBlockAsync", code: submitResponse.Error?.Code, stage: RpcConsumerDiagnostics.Stage.Rejected);
            return false;
        }

        var auxiliaryShare = new Share
        {
            PoolId = auxiliaryPoolConfig.Id,
            Miner = context.AuxiliaryMiner,
            Worker = context.Worker,
            UserAgent = context.UserAgent,
            IpAddress = worker.RemoteEndpoint?.Address?.ToString(),
            Source = clusterConfig.ClusterName,
            Difficulty = result.Share.Difficulty,
            ShareDifficulty = result.Share.ShareDifficulty,
            ActualDifficulty = result.Share.ActualDifficulty,
            NetworkDifficulty = result.AuxiliaryDifficulty,
            BlockHeight = template.Height,
            BlockHash = template.Hash,
            BlockType = uncertain ? "auxpow-claim" : "auxpow",
            OrdinaryRewardPolicy = rewardTerms.Auxiliary,
            WinningAccountingId = RequiresWinningShare(auxiliaryPoolConfig) && result.Share.AccountingId != null ?
                ShareAccounting.ParseCanonicalId(result.Share.AccountingId) : null,
            IsBlockCandidate = true,
            BlockOnly = true,
            // submitauxblock only confirms acceptance. Persist the accepted block immediately;
            // the payout handler resolves this marker to the coinbase txid via getblock.
            TransactionConfirmationData = uncertain
                ? AuxPowBlockConfirmation.CreateClaim(template.Hash, result.ParentHeaderHex)
                : AuxPowBlockConfirmation.CreatePending(template.Hash),
            SessionId = context.SessionId,
            // Both the accepted marker and an uncertain claim close the round
            // at proof validation, not when the auxiliary daemon replies.
            Created = result.Share.Created,
        };

        await blockCandidateRecorder.PersistBlockCandidateAsync(auxiliaryShare);
        if(uncertain)
            logger.Warn(() => $"Auxiliary submission outcome for block {template.Height} [{template.Hash}] is uncertain; durable reconciliation queued");
        else
            logger.Info(() => $"Auxiliary daemon accepted block {template.Height} [{template.Hash}]; coinbase reconciliation queued");

        return accepted;
    }

    internal static AuxiliarySubmissionResult ClassifyAuxiliarySubmissionResponse(
        RpcResponse<JToken> response)
    {
        if(response == null)
            return AuxiliarySubmissionResult.Ambiguous;

        if(response.Error != null)
            return response.Error.Code == -500
                ? AuxiliarySubmissionResult.Ambiguous
                : AuxiliarySubmissionResult.Rejected;

        if(response.Response?.Type != JTokenType.Boolean)
            return AuxiliarySubmissionResult.Ambiguous;

        return response.Response.Value<bool>()
            ? AuxiliarySubmissionResult.Accepted
            : AuxiliarySubmissionResult.Rejected;
    }

    internal static (bool Accepted, bool Uncertain) ClassifyAuxiliarySubmissionOutcome(
        AuxiliarySubmissionResult submissionResult, AuxiliaryBlockLookupResult lookupResult)
    {
        if(!RequiresAuxiliaryProofLookup(submissionResult))
            return (false, false);

        return lookupResult switch
        {
            AuxiliaryBlockLookupResult.Accepted => (true, false),
            AuxiliaryBlockLookupResult.Unavailable => (false, true),
            AuxiliaryBlockLookupResult.MissingProof => (false, true),
            AuxiliaryBlockLookupResult.LostToDifferentProof => (false, false),
            AuxiliaryBlockLookupResult.Orphaned => (false, false),
            _ => (false, false),
        };
    }

    internal static bool RequiresAuxiliaryProofLookup(
        AuxiliarySubmissionResult submissionResult)
    {
        return submissionResult is AuxiliarySubmissionResult.Accepted or
            AuxiliarySubmissionResult.Ambiguous;
    }

    private async Task<AuxiliaryBlockLookupResult> GetAuxiliaryBlockLookupResultAsync(
        string blockHash, string parentHeaderHex, CancellationToken ct)
    {
        using var cts = CreateAmbiguousLookupCancellationTokenSource(ct);
        var response = await auxiliaryRpc.ExecuteAsync<DaemonBlock>(logger,
            BitcoinCommands.GetBlock, cts.Token, new object[] { blockHash });

        return ClassifyAuxiliaryBlockLookup(blockHash, parentHeaderHex, response);
    }

    internal static CancellationTokenSource CreateAmbiguousLookupCancellationTokenSource(
        CancellationToken operationToken)
    {
        var result = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
        result.CancelAfter(AmbiguousSubmissionLookupTimeout);
        return result;
    }

    internal static AuxiliaryBlockLookupResult ClassifyAuxiliaryBlockLookup(
        string blockHash, string parentHeaderHex, RpcResponse<DaemonBlock> response)
    {
        if(response?.Response == null || response.Error != null ||
            !string.Equals(response.Response.Hash, blockHash, StringComparison.OrdinalIgnoreCase))
            return AuxiliaryBlockLookupResult.Unavailable;

        if(response.Response.Confirmations < 0)
            return AuxiliaryBlockLookupResult.Orphaned;

        if(response.Response.Confirmations == 0)
            return AuxiliaryBlockLookupResult.Unavailable;

        var acceptedParentBlock = response.Response.AuxPow?.ParentBlock;
        if(!ProofHex.IsExact(acceptedParentBlock,160) || !ProofHex.IsExact(parentHeaderHex,160))
            return AuxiliaryBlockLookupResult.MissingProof;

        return string.Equals(acceptedParentBlock, parentHeaderHex,
            StringComparison.OrdinalIgnoreCase)
            ? AuxiliaryBlockLookupResult.Accepted
            : AuxiliaryBlockLookupResult.LostToDifferentProof;
    }

    internal static ParentBlockLookupResult ClassifyParentBlockLookup(
        string blockHash, RpcResponse<DaemonBlock> response, out string coinbaseTransaction)
    {
        coinbaseTransaction = null;

        if(response?.Response == null || response.Error != null ||
            !string.Equals(response.Response.Hash, blockHash, StringComparison.OrdinalIgnoreCase))
            return ParentBlockLookupResult.Unavailable;

        if(response.Response.Confirmations < 0)
            return ParentBlockLookupResult.KnownInactive;

        if(response.Response.Confirmations == 0)
            return ParentBlockLookupResult.Unavailable;

        coinbaseTransaction = response.Response.Transactions?.FirstOrDefault();
        return string.IsNullOrEmpty(coinbaseTransaction)
            ? ParentBlockLookupResult.MissingCoinbase
            : ParentBlockLookupResult.Accepted;
    }
}
