using Miningcore.Rpc;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Nicehash;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Time;
using Miningcore.Util;
using Miningcore.VarDiff;
using Newtonsoft.Json;
using NLog;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

// ReSharper disable InconsistentlySynchronizedField

namespace Miningcore.Mining;

public abstract class PoolBase : StratumServer,
    IMiningPool
{
    protected PoolBase(IComponentContext ctx,
        JsonSerializerSettings serializerSettings,
        IConnectionFactory cf,
        IStatsRepository statsRepo,
        IMapper mapper,
        IMasterClock clock,
        IMessageBus messageBus,
        RecyclableMemoryStreamManager rmsm,
        NicehashService nicehashService) : base(ctx, messageBus, rmsm, clock)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(serializerSettings);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(statsRepo);
        Contract.RequiresNonNull(mapper);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(messageBus);
        Contract.RequiresNonNull(nicehashService);

        this.serializerSettings = serializerSettings;
        this.cf = cf;
        blocksRepo = ctx.Resolve<IBlockRepository>();
        shareRepo = ctx.Resolve<IShareRepository>();
        this.statsRepo = statsRepo;
        this.mapper = mapper;
        this.nicehashService = nicehashService;
    }

    protected PoolStats poolStats = new();
    protected readonly JsonSerializerSettings serializerSettings;
    protected readonly IConnectionFactory cf;
    protected readonly IBlockRepository blocksRepo;
    protected readonly IShareRepository shareRepo;
    protected readonly IStatsRepository statsRepo;
    protected readonly IMapper mapper;
    protected readonly NicehashService nicehashService;
    protected readonly CompositeDisposable disposables = new();
    protected BlockchainStats blockchainStats;
    protected static readonly TimeSpan maxShareAge = TimeSpan.FromSeconds(6);
    protected static readonly TimeSpan loginFailureBanTimeout = TimeSpan.FromSeconds(10);
    private static readonly Regex regexStaticDiff = new(@"\Ad=(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\z",
        RegexOptions.Compiled | RegexOptions.NonBacktracking);
    protected const string PasswordControlVarsSeparator = ";";
    private StratumListenerReservationSession stratumListenerReservations;
    internal TimeProvider VarDiffTimeProvider { get; set; } = TimeProvider.System;

    protected abstract Task SetupJobManager(CancellationToken ct);
    protected virtual void NotifyPoolOnline()
    {
        LogPoolInfo();
        messageBus.NotifyPoolStatus(this, PoolStatus.Online);
    }
    protected abstract WorkerContextBase CreateWorkerContext();

    protected virtual double? GetStaticDiffFromPassparts(string[] parts)
    {
        if(parts == null || parts.Length == 0)
            return null;

        foreach(var part in parts)
        {
            var field = part.AsSpan().Trim();
            if(regexStaticDiff.IsMatch(field) &&
                double.TryParse(field[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out var diff) &&
                double.IsFinite(diff))
                return diff;
        }

        return null;
    }

    protected override void OnConnect(StratumConnection connection, IPEndPoint ipEndPoint)
    {
        // setup context
        var context = CreateWorkerContext();
        var poolEndpoint = poolConfig.Ports[ipEndPoint.Port];
        var varDiff = poolConfig.EnableInternalStratum == true ? poolEndpoint.VarDiff : null;

        context.Init(poolEndpoint.Difficulty, varDiff, clock, VarDiffTimeProvider, poolEndpoint.DifficultyGraceSeconds);
        if(UsesCandidateDifficultyPolicy)
        {
            context.BeforeApplyPendingDifficulty = () => EnforceCandidateDifficultyCeiling(connection, context);
            context.AfterApplyPendingDifficulty = () => WarnAboveCandidateTarget(connection, context,
                context.SelectedCandidateLimit ?? CandidateAssignmentLimit);
            // Establish the endpoint seed before exposing the connection. Bitcoin
            // and BLAKE2b retain their separate, existing assignment policies.
            context.ApplyPendingDifficulty();
        }

        // The socket is already registered for shutdown. Publish worker state only after setup succeeds.
        connection.SetContext(context);

        // StratumConnection bounds TLS, PROXY framing and the first complete request with
        // a relative startup deadline; partial bytes no longer defeat the silence check.
    }

    #region VarDiff

    // An effective runtime bound, independent of the operator's nullable MaxDiff.
    protected virtual bool UsesCandidateDifficultyPolicy => false;
    protected virtual double CandidateAssignmentLimit => double.MaxValue;
    protected virtual double MaximumVarDiff => CandidateAssignmentLimit;

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<WorkerContextBase, CandidateWarning> candidateWarnings = new();
    private sealed class CandidateWarning { internal double? Difficulty; internal bool IncompatibleFloor; }

    // Runs under the existing assignment gate (or before OnConnect publication).
    private void EnforceCandidateDifficultyCeiling(StratumConnection connection, WorkerContextBase context)
    {
        var limit = context.SelectedCandidateLimit ?? CandidateAssignmentLimit;
        var compatible = CandidateShareCredit.BoundAutomaticAssignment(context, limit);
        var state = candidateWarnings.GetValue(context, static _ => new());
        if(!compatible && !state.IncompatibleFloor)
        {
            var floor = Math.Max(context.MinimumVarDiffDifficulty, context.VarDiff.Config.MinDiff);
            var networkIncompatible = floor > limit;
            var incompatibleLimit = networkIncompatible ? limit : Math.Min(context.MaximumDifficulty, context.VarDiff.Config.MaxDiff ?? double.MaxValue);
            logger.Warn(() => $"[{connection.ConnectionId}] VarDiff floor {floor} is incompatible with {(networkIncompatible ? "candidate target" : "configured/protocol maximum")} {incompatibleLimit}; using the least excessive legal assignment. Review the configured or device floor.");
            PublishTelemetry(TelemetryCategory.DifficultyAssignment, networkIncompatible ? "vardiff-floor-above-network" : "vardiff-floor-incompatible", TimeSpan.Zero);
        }
        state.IncompatibleFloor = !compatible;
        WarnAboveCandidateTarget(connection, context, limit);
    }

    protected void WarnAboveCandidateTarget(StratumConnection connection) =>
        WarnAboveCandidateTarget(connection, connection.Context, CandidateAssignmentLimit);

    protected void WarnAboveCandidateTarget(StratumConnection connection, object template) =>
        WarnAboveCandidateTarget(connection, connection.Context, CandidateShareCredit.Limit(template));

    private void WarnAboveCandidateTarget(StratumConnection connection, WorkerContextBase context, double limit)
    {
        var state = candidateWarnings.GetValue(context, static _ => new());
        if(context.Difficulty <= limit || context.VarDiff != null && context.PendingDifficulty <= limit)
        {
            state.Difficulty = null; // A later incompatible episode must warn again.
            return;
        }
        if(state.Difficulty == context.Difficulty)
            return;
        state.Difficulty = context.Difficulty;
        logger.Warn(() => $"[{connection.ConnectionId}] Assignment {context.Difficulty} exceeds candidate target {limit}. Candidate credit is capped; honest work can be under-credited and firmware can discard candidates. Lower the port/static/device floor.");
        PublishTelemetry(TelemetryCategory.DifficultyAssignment, "assignment-above-network", TimeSpan.Zero);
    }

    protected virtual async Task UpdateVarDiffAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        await RunAssignmentAsync(connection, () => UpdateVarDiffCoreAsync(connection, idle, ct), ct, skipIfBusy: idle);
    }

    // Call only while owning the worker's assignment gate. BLAKE2b uses this
    // core inside its terminal-publication boundary without acquiring twice.
    protected async Task UpdateVarDiffCoreAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(idle && !CanPublishBackgroundAssignment(connection))
            return;
        if(connection.Context.VarDiff != null)
            await RetargetWorkerAsync(connection, idle, ct);
    }

    private protected virtual Task RetargetWorkerAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        var next = CalculateVarDiff(connection, idle, MaximumVarDiff, ct);
        return next.HasValue ? OnVarDiffUpdateAsync(connection, next.Value, ct) : Task.CompletedTask;
    }

    // Called under the assignment gate. The caller retains this exact source for
    // encoding the worker job; even the rate calculation must not resample the manager.
    private protected bool TryRetargetForJob(StratumConnection connection, object source, bool idle, CancellationToken ct)
    {
        if(source == null || !CanPublishBackgroundAssignment(connection))
            return false;
        var next = CalculateVarDiff(connection, idle, CandidateShareCredit.Limit(source), ct);
        if(!next.HasValue)
            return false;
        connection.Context.EnqueueNewDifficulty(next.Value);
        return connection.Context.ApplyPendingDifficultyForJob(source);
    }

    private double? CalculateVarDiff(StratumConnection connection, bool idle, double maximum, CancellationToken ct)
    {
        logger.Debug(() => $"[{connection.ConnectionId}] Updating VarDiff{(idle ? " [IDLE]" : "")}");
        var options = poolConfig.Ports[connection.LocalEndpoint.Port].VarDiff;
        var next = idle
            ? VarDiffManager.IdleUpdate(connection.Context, options, clock, maximum, ct)
            : VarDiffManager.Update(connection.Context, options, clock, maximum, ct);
        if(next.HasValue)
            logger.Info(() => $"[{connection.ConnectionId}] VarDiff update to {Math.Round(next.Value, 3)}{(idle ? " [IDLE]" : "")}");
        return next;
    }

    private async Task RunIdleSweepsAsync(int interval, Func<CancellationToken, Task> sweep, CancellationToken ct)
    {
        await Guard(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(interval), VarDiffTimeProvider);

            while(await timer.WaitForNextTickAsync(ct))
            {
                logger.Debug(() => "Worker idle sweep begins");

                await Guard(() => sweep(ct));

                logger.Debug(() => "Worker idle sweep ends");
            }
        }, ex =>
        {
            if(ex is not OperationCanceledException)
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PoolBase.RunVardiffIdleUpdaterAsync", failure: ex);
        });
    }

    // Only the default RetargetWorkerAsync calls this hook. Pools pinning a template
    // through TryRetargetForJob publish from their RetargetWorkerAsync override instead.
    protected virtual Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken _)
    {
        connection.Context.EnqueueNewDifficulty(newDiff);

        return Task.CompletedTask;
    }

    internal Task RunIdleVarDiffPassAsync(CancellationToken ct) =>
        ForEachMinerAsync(UpdateIdleVarDiffAsync, ct);

    internal Task RunIdleExpiryPassAsync(CancellationToken ct) =>
        ForEachMinerAsync(null, ct);

    internal Task UpdateIdleVarDiffAsync(StratumConnection connection, CancellationToken ct) =>
        Guard(() => UpdateVarDiffAsync(connection, true, ct), ex =>
        {
            if(!assignmentFailureReports.TryGetValue(connection, out _) &&
                (ex is not OperationCanceledException || !ct.IsCancellationRequested))
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PoolBase.RunVardiffIdleUpdaterAsync", failure: ex);
        });

    #endregion // VarDiff

    // Serialize calculation, state mutation and complete asynchronous publication.
    // Acquire after daemon/NiceHash lookups, never around share validation/accounting.
    // All producers for a worker use this gate even when VarDiff is replaced/disabled.
    internal virtual async ValueTask<WorkerAssignmentLease> EnterAssignmentAsync(StratumConnection connection,
        CancellationToken ct, bool skipIfBusy = false)
    {
        ct.ThrowIfCancellationRequested();
        var worker = connection.Context;
        WorkerAssignmentLease.ThrowIfNestedAssignment(worker);
        var lease = new WorkerAssignmentLease(worker);
        if(skipIfBusy)
        {
            if(!worker.AssignmentGate.Wait(0, ct))
                return null;
        }
        else
            await worker.AssignmentGate.WaitAsync(ct);
        return lease;
    }

    protected async Task RunAssignmentAsync(StratumConnection connection, Func<Task> assignment,
        CancellationToken ct = default, bool skipIfBusy = false)
    {
        var gate = await EnterAssignmentAsync(connection, ct, skipIfBusy);
        if(gate == null)
            return;
        try
        {
            gate.Activate();
            ct.ThrowIfCancellationRequested();
            if(!connection.IsDisconnectRequested)
                await assignment();
        }
        catch(Exception ex)
        {
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { gate.Release(); }
    }

    // Login requests are serial per socket, but a job or idle update may already own
    // its assignment gate. Close eligibility first; drain that owner before replying
    // to the rejected login. Callers already inside the gate clear the flag directly.
    protected async Task<bool> SetWorkerUnauthorizedAsync(StratumConnection connection, CancellationToken ct)
    {
        var worker = connection.Context;
        if(worker.IsAuthorized)
        {
            worker.IsAuthorized = false;
            var gate = await EnterAssignmentAsync(connection, ct);
            try
            {
                if(!worker.IsAuthorized && !worker.IsSubscribed)
                    worker.DiscardLoginPolicy();
            }
            finally { gate.Release(); }
        }
        ct.ThrowIfCancellationRequested();
        return CanCompleteWorkerRequest(connection);
    }

    protected bool CanCompleteWorkerRequest(StratumConnection connection) =>
        connection.IsAlive && !connection.IsDisconnectRequested && !connection.IsTransportStopping && IsConnectionAdmissionOpen;

    // A queued denial does not own teardown. Only the first live claimant may
    // apply the login ban and disconnect; a competing owner keeps that responsibility.
    protected bool TryClaimLoginFailureDisconnect(StratumConnection connection, CancellationToken ct) =>
        clusterConfig?.Banning?.BanOnLoginFailure != false && CanCompleteWorkerRequest(connection) &&
        !ct.IsCancellationRequested && connection.TryBeginDisconnect();

    protected virtual bool IsWorkerReadyForSweep(StratumConnection connection) =>
        connection.Context?.IsAuthorized == true;

    protected bool CanPublishBackgroundAssignment(StratumConnection connection) =>
        connection.IsAlive && !connection.IsDisconnectRequested && !connection.IsTransportStopping &&
        IsWorkerReadyForSweep(connection);

    // Invoked while still owning the assignment gate. No later producer or
    // buffered submission may reuse a partially published assignment.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<StratumConnection, object> assignmentFailureReports = new();

    protected void FailAssignmentPublication(StratumConnection connection, Exception failure, CancellationToken ct = default)
    {
        var first = connection.TryBeginDisconnect();
        // Cleanup must never replace the original publication failure, including
        // callbacks that already removed the context or closed the transport.
        Guard(() => connection.Context?.CloseDifficultyAssignments());
        if(first && !(failure is OperationCanceledException && ct.IsCancellationRequested))
        {
            assignmentFailureReports.GetValue(connection, static _ => new());
            Guard(() => RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "PoolBase.AssignmentPublication", failure: failure,
                connectionId: connection.ConnectionId));
        }
        Guard(() => Disconnect(connection));
    }

    protected virtual bool UsesSharedDifficultyRequestBudget => true;
    protected virtual int AuthorizationPasswordIndex => 1;

    // A reply already attempted by this request cannot be replaced with a denial.
    // In contrast, a pre-reply rejection that triggered an auto-ban is a normal close.
    private protected static bool CloseAfterStartedResponse(StratumConnection connection, long responseSequence)
    {
        if(connection.ResponseSequence == responseSequence)
            return false;

        Guard(connection.Disconnect);
        return true;
    }

    private protected async Task HandleRequestDenialAsync(StratumConnection connection, long responseSequence,
        object requestId, StratumException failure, bool revokeAuthorization = false, CancellationToken ct = default)
    {
        if(CloseAfterStartedResponse(connection, responseSequence))
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);

        if(connection.IsDisconnectRequested || connection.IsTransportStopping)
            return;
        if(revokeAuthorization && !await SetWorkerUnauthorizedAsync(connection, ct))
            return;
        await connection.RespondErrorAsync(failure.Code, failure.Message, requestId, false);
    }

    protected Task<bool> AdmitDifficultyRequestAsync(StratumConnection connection, Miningcore.JsonRpc.JsonRpcRequest request) =>
        AdmitDifficultyRequestCoreAsync(connection, request);

    protected virtual bool IsDifficultyLogin(string method) => method is "mining.authorize" or "login";

    protected async Task<bool> AdmitDifficultyRequestCoreAsync(StratumConnection connection, Miningcore.JsonRpc.JsonRpcRequest request,
        bool? configureRequestsMinimum = null, bool? loginRequestsDifficulty = null)
    {
        if(!UsesSharedDifficultyRequestBudget)
            return true;
        if(connection.IsDisconnectRequested)
            return false;
        var suggestion = request.Method is Blockchain.Bitcoin.BitcoinStratumMethods.SuggestDifficulty or
            Blockchain.Equihash.EquihashStratumMethods.SuggestTarget;
        var login = IsDifficultyLogin(request.Method);
        if(!suggestion && !login && request.Method != "mining.configure")
            return true;
        var controlled = suggestion || login && loginRequestsDifficulty == true;
        var parameters = suggestion || request.Params == null || configureRequestsMinimum.HasValue || loginRequestsDifficulty.HasValue ? null :
            request.Params as Newtonsoft.Json.Linq.JToken ?? Newtonsoft.Json.Linq.JToken.FromObject(request.Params);
        if(login && !loginRequestsDifficulty.HasValue)
        {
            // Authorization itself is not a difficulty producer. Inspect only
            // protocol hint fields, including Beam's top-level login fields.
            var password = parameters is Newtonsoft.Json.Linq.JArray array ? array.ElementAtOrDefault(AuthorizationPasswordIndex) :
                (parameters as Newtonsoft.Json.Linq.JObject)?["pass"];
            var agent = (parameters as Newtonsoft.Json.Linq.JObject)?["agent"];
            if(request.Extra != null)
            {
                if(password == null && request.Extra.TryGetValue("pass", out var pass))
                    password = pass == null ? null : Newtonsoft.Json.Linq.JToken.FromObject(pass);
                if(agent == null && request.Extra.TryGetValue("agent", out var userAgent))
                    agent = userAgent == null ? null : Newtonsoft.Json.Linq.JToken.FromObject(userAgent);
            }
            controlled = connection.Context.IsNicehash ||
                agent?.Type == Newtonsoft.Json.Linq.JTokenType.String && agent.ToObject<string>()
                    .Contains(Miningcore.Nicehash.API.NicehashConstants.NicehashUA, StringComparison.OrdinalIgnoreCase) ||
                password?.Type == Newtonsoft.Json.Linq.JTokenType.String &&
                GetStaticDiffFromPassparts(password.ToObject<string>().Split(PasswordControlVarsSeparator)).HasValue;
        }
        if(request.Method == "mining.configure")
            controlled = configureRequestsMinimum ?? (parameters is Newtonsoft.Json.Linq.JArray config && config.First is Newtonsoft.Json.Linq.JArray extensions &&
                extensions.Any(x => x.Type == Newtonsoft.Json.Linq.JTokenType.String && x.ToObject<string>() == "minimum-difficulty"));
        if(!controlled)
            return true;
        var budget = connection.Context.DifficultyRequests;
        var admission = budget.TryAcquire();
        if(admission == Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.Admission.Allowed)
            return true;
        if(admission == Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.Admission.Disconnect)
        {
            PublishTelemetry(TelemetryCategory.StratumAdmission, "difficulty-disconnect", TimeSpan.Zero);
            budget.TryClose();
            connection.Context.CloseDifficultyAssignments();
            connection.TryBeginDisconnect();
            Disconnect(connection);
            return false;
        }
        PublishTelemetry(TelemetryCategory.StratumAdmission, "difficulty-refused", TimeSpan.Zero);
        await RespondDifficultyBudgetRefusalAsync(connection, request);
        return false;
    }

    protected virtual Task RespondDifficultyBudgetRefusalAsync(StratumConnection connection,
        Miningcore.JsonRpc.JsonRpcRequest request) =>
        connection.RespondErrorAsync(StratumError.Other, "Too many difficulty requests; retry later", request.Id, false);

    protected Task ForEachMinerAssignmentAsync(Func<StratumConnection, CancellationToken, Task> func)
    {
        // Reject at the producer, before per-miner exception handling can turn
        // inherited ownership into a pool-wide series of disconnects.
        try { WorkerAssignmentLease.ThrowIfNestedAssignment(null); }
        catch(InvalidOperationException ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PoolBase.NestedAssignmentBroadcast", failure: ex);
            throw;
        }
        return ForEachMinerAsync((connection, ct) => RunAssignmentAsync(connection,
            () => CanPublishBackgroundAssignment(connection) ? func(connection, ct) : Task.CompletedTask, ct));
    }

    protected Task ForEachMinerAsync(Func<StratumConnection, CancellationToken, Task> func)
    {
        return ForEachMinerAsync(func, CancellationToken.None);
    }

    protected async Task ForEachMinerAsync(Func<StratumConnection, CancellationToken, Task> func, CancellationToken ct)
    {
        await Parallel.ForEachAsync(connections, ct, async (kvp, _ct) =>
        {
            var connection = kvp.Value;

            try
            {
                if(!CanCheckIdle())
                    return;

                // Idle expiry protects transport capacity, including a worker whose
                // reauthorization failed. Only an authorized identity has effort or work.
                // A static-only timer checks expiry without doing effort lookups or retargets.
                var checkWorker = func != null && connection.Context.IsAuthorized;
                if(checkWorker)
                {
                    await SuspiciousMinerEffortCheck(connection, _ct);
                    if(!CanCheckIdle())
                        return;
                }

                if(IsIdleTimeoutExceeded(connection))
                {
                    // The claim deduplicates sweeps; the activity and transport-state
                    // samples are not atomic with it (peer EOF can still race this point).
                    if(CanCheckIdle() && connection.TryBeginDisconnect())
                    {
                        Disconnect(connection);
                        logger.Info(() => $"[{connection.ConnectionId}] Worker disconnected: idle timeout exceeded");
                        GuardPublicationCleanup(connection, () =>
                            PublishTelemetry(TelemetryCategory.StratumAdmission, "idle-timeout", TimeSpan.Zero));
                    }
                    return;
                }

                if(checkWorker && !_ct.IsCancellationRequested && CanPublishBackgroundAssignment(connection))
                    await func(connection, _ct);
            }

            catch(OperationCanceledException) when(_ct.IsCancellationRequested)
            {
                // Normal shutdown, including cancellation of effort-check RPCs.
            }
            catch(Exception ex)
            {
                if(!assignmentFailureReports.TryGetValue(connection, out _))
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PoolBase.ForEachMinerAsync", failure: ex,
                        connectionId: connection.ConnectionId);

                Disconnect(connection);
            }

            bool CanCheckIdle() => !_ct.IsCancellationRequested && connection.IsAlive &&
                !connection.IsDisconnectRequested && !connection.IsTransportStopping && connection.Context != null;
        });
    }

    protected bool IsIdleTimeoutExceeded(StratumConnection connection) =>
        poolConfig.ClientConnectionTimeout > 0 &&
        (clock.Now - connection.Context.LastActivity).TotalSeconds > poolConfig.ClientConnectionTimeout;

    protected void GuardPublicationCleanup(StratumConnection connection, Action cleanup)
    {
        Guard(cleanup, error => Guard(() => StratumDiagnostics.Write(logger, NLog.LogLevel.Debug,
            StratumDiagnostics.Event.PublicationCleanupFailure, connection.ConnectionId, error)));
    }

    protected async Task SuspiciousMinerEffortCheck(StratumConnection connection, CancellationToken ct)
    {
        if(poolConfig.Banning?.Enabled == true && poolConfig.Banning?.MinerEffortPercent.HasValue == true && poolConfig.Banning?.MinerEffortTime.HasValue == true)
        {
            var worker = connection.Context;
            var miner = worker.Miner;
            var lastBlockTime = await cf.Run(con => blocksRepo.GetLastPoolBlockTimeAsync(con, poolConfig.Id, ct));
            var dateStart = lastBlockTime ?? worker.Created;
            var minerEffort = await cf.Run(con => shareRepo.GetMinerEffortBetweenCreatedAsync(con, poolConfig.Id, miner, dateStart, clock.Now, ct));
            // A completed lookup describes the sampled identity, not a later login.
            if(minerEffort.HasValue && !ct.IsCancellationRequested && connection.IsAlive &&
                !connection.IsDisconnectRequested && !connection.IsTransportStopping && worker.IsAuthorized &&
                string.Equals(miner, worker.Miner, StringComparison.Ordinal))
            {
                logger.Debug(() => $"[{connection.ConnectionId}] Checking effort for worker: {minerEffort.Value}%");

                if(minerEffort.Value >= poolConfig.Banning.MinerEffortPercent.Value)
                {
                    // Login publishes its identity under this gate. Keep database I/O and
                    // external ban callbacks outside; only the final check and close claim
                    // must be indivisible with respect to a successful re-login.
                    var gate = await EnterAssignmentAsync(connection, ct);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if(!CanCompleteWorkerRequest(connection) || !worker.IsAuthorized ||
                            !string.Equals(miner, worker.Miner, StringComparison.Ordinal) || !connection.TryBeginDisconnect())
                            return;
                    }
                    finally { gate.Release(); }

                    try
                    {
                        if(BanClient(connection, TimeSpan.FromSeconds(poolConfig.Banning.MinerEffortTime.Value)))
                            logger.Info(() => $"[{connection.ConnectionId}] Banning worker for suspicious effort for {poolConfig.Banning.MinerEffortTime.Value} sec");
                        else
                            logger.Info(() => $"[{connection.ConnectionId}] Worker disconnected: suspicious effort threshold reached; no address ban applied");
                    }
                    finally
                    {
                        // This sweep owns the disconnect, including when policy suppresses
                        // an address ban. Only a genuine failure belongs in the error path.
                        Disconnect(connection);
                    }
                }
            }
        }
    }

    protected void SetupBanManagement()
    {
        if(poolConfig.Banning?.Enabled == true)
        {
            var managerType = clusterConfig.Banning?.Manager ?? BanManagerKind.Integrated;
            banManager = ctx.ResolveKeyed<IBanManager>(managerType);
        }
    }

    protected virtual async Task InitStatsAsync(CancellationToken ct)
    {
        if(clusterConfig.ShareRelay == null)
            await LoadStatsAsync(ct);
    }

    private async Task LoadStatsAsync(CancellationToken ct)
    {
        try
        {
            logger.Debug(() => "Loading pool stats");

            var stats = await cf.Run(con => statsRepo.GetLastPoolStatsAsync(con, poolConfig.Id, ct));

            if(stats != null)
            {
                poolStats = mapper.Map<PoolStats>(stats);
                blockchainStats = mapper.Map<BlockchainStats>(stats);
            }
        }

        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "PoolBase.LoadStatsAsync", failure: ex);
        }
    }

    protected void ConsiderBan(StratumConnection connection, WorkerContextBase context, PoolShareBasedBanningConfig config)
    {
        if(config == null)
            return;

        var totalShares = context.Stats.ValidShares + context.Stats.InvalidShares;

        if(totalShares > config.CheckThreshold)
        {
            var ratioBad = (double) context.Stats.InvalidShares / totalShares;

            if(ratioBad < config.InvalidPercent / 100.0)
            {
                // reset stats
                context.Stats.ValidShares = 0;
                context.Stats.InvalidShares = 0;
            }

            else
            {
                if(poolConfig.Banning?.Enabled == true &&
                   (clusterConfig.Banning?.BanOnInvalidShares.HasValue == false ||
                       clusterConfig.Banning?.BanOnInvalidShares == true))
                {
                    if(BanClient(connection, TimeSpan.FromSeconds(config.Time)))
                        logger.Info(() => $"[{connection.ConnectionId}] Banning worker for {config.Time} sec: {Math.Floor(ratioBad * 100)}% of the last {totalShares} shares were invalid");

                    Disconnect(connection);
                }
            }
        }
    }

    internal async Task RunStratum(CancellationToken ct,
        StratumListenerReservation[] listeners)
    {
        var varDiffEnabled = listeners.Any(x =>
            x.Endpoint.PoolEndpoint.VarDiff != null);

        var server = base.RunAsync(ct, listeners);
        if(server.IsCompleted || (!varDiffEnabled && poolConfig.ClientConnectionTimeout <= 0))
        {
            await server;
            return;
        }

        // A failed or stopped listener must not leave the periodic sweep keeping the pool alive.
        using var stopSweeps = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sweeps = varDiffEnabled
            ? RunIdleSweepsAsync(poolConfig.VardiffIdleSweepInterval ?? 30, RunIdleVarDiffPassAsync, stopSweeps.Token)
            : RunIdleSweepsAsync(30, RunIdleExpiryPassAsync, stopSweeps.Token);
        try { await server; }
        finally
        {
            stopSweeps.Cancel();
            await sweeps;
        }
    }

    // Validate a miner-supplied difficulty before acknowledging its login. A
    // provider failure after the required NiceHash early ACK is terminal instead.
    protected async Task<bool> RejectUnrepresentableLoginDifficultyAsync(StratumConnection connection, object requestId,
        double? difficulty, CancellationToken ct)
    {
        if(!(difficulty > connection.Context.WireTargetMaximumDifficulty))
            return false;
        if(await SetWorkerUnauthorizedAsync(connection, ct))
            await connection.RespondErrorAsync(StratumError.Other, "Difficulty exceeds the protocol target range", requestId, false);
        return true;
    }

    protected virtual async Task<double?> GetNicehashStaticMinDiff(WorkerContextBase context, string coinName, string algoName,
        CancellationToken ct)
    {
        if(context.IsNicehash && clusterConfig.Nicehash?.EnableAutoDiff == true)
            return await nicehashService.GetStaticDiff(coinName, algoName, ct);

        return null;
    }

    private void LogPoolInfo()
    {
        logger.Info(() => "Pool Online");

        var msg = $@"

Mining Pool:            {poolConfig.Id}
Coin Type:              {poolConfig.Template.Symbol} [{poolConfig.Template.Symbol}]
Network Connected:      {blockchainStats.NetworkType}
Detected Reward Type:   {blockchainStats.RewardType}
Current Block Height:   {blockchainStats.BlockHeight}
Current Connect Peers:  {blockchainStats.ConnectedPeers}
Network Difficulty:     {(blockchainStats.NetworkDifficulty > 1000 ? FormatUtil.FormatQuantity(blockchainStats.NetworkDifficulty) : blockchainStats.NetworkDifficulty)}
Network Hash Rate:      {FormatUtil.FormatHashrate(blockchainStats.NetworkHashrate)}
Stratum Port(s):        {(poolConfig.Ports?.Any() == true ? string.Join(", ", poolConfig.Ports.Keys) : string.Empty)}
Pool Fee:               {(poolConfig.RewardRecipients?.Any() == true ? poolConfig.RewardRecipients.Where(x => x.Type != "dev").Sum(x => x.Percentage) : 0)}%
";

        logger.Info(() => msg);
    }

    #region API-Surface

    public PoolConfig Config => poolConfig;
    public PoolStats PoolStats => poolStats;
    public BlockchainStats NetworkStats => blockchainStats;

    public virtual void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);

        logger = LogUtil.GetPoolScopedLogger(typeof(PoolBase), pc);
        poolConfig = pc;
        clusterConfig = cc;
    }

    internal void AttachStratumListenerReservations(
        StratumListenerReservationSession reservations)
    {
        stratumListenerReservations = reservations ??
            throw new ArgumentNullException(nameof(reservations));
    }

    public abstract double HashrateFromShares(double shares, double interval);
    public virtual double ShareMultiplier => 1;

    public virtual async Task RunAsync(CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);

        logger.Info(() => "Starting Pool ...");
        if(poolConfig.PaymentProcessing is {PayoutScheme:PayoutScheme.PPLNSBF} payment &&
            (payment.PayoutSchemeConfig is not Newtonsoft.Json.Linq.JObject options ||
             options.GetValue("factor",StringComparison.OrdinalIgnoreCase)==null ||
             options.GetValue("blockFinderPercentage",StringComparison.OrdinalIgnoreCase)==null))
        {
            var effective=PplnsSettings.Resolve(payment);
            logger.Info($"PPLNSBF uses defaulted settings: effective factor {effective.Factor}, finder bonus {effective.BlockFinderPercentage}%");
        }
        StratumListenerReservation[] listeners = null;

        try
        {
            if(poolConfig.EnableInternalStratum == true)
            {
                if(stratumListenerReservations == null)
                {
                    throw new PoolStartupException(
                        "Internal Stratum listeners were not reserved before pool startup",
                        poolConfig.Id);
                }

                // Claim ownership before initialization can announce this pool online.
                listeners = stratumListenerReservations.Claim(poolConfig.Id);
            }

            SetupBanManagement();

            await SetupJobManager(ct);
            await InitStatsAsync(ct);

            if(listeners != null)
            {
                foreach(var listener in listeners)
                    listener.Activate();
            }

            NotifyPoolOnline();

            if(poolConfig.EnableInternalStratum == true)
                await RunStratum(ct, listeners);
            else
                await WaitForShutdownAsync(ct);
        }

        catch(PoolStartupException)
        {
            // just forward these
            throw;
        }

        catch(TaskCanceledException)
        {
            // just forward these
            throw;
        }

        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PoolBase.RunAsync", failure: ex);
            throw;
        }

        finally
        {
            if(listeners != null)
            {
                foreach(var listener in listeners)
                    listener.Dispose();
            }

            disposables.Dispose();
            logger.Info(() => "Pool Offline");
        }
    }

    internal static async Task WaitForShutdownAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {
            // Normal host shutdown for pools that only maintain jobs/network state for a relay
            // receiver and therefore have no internal Stratum listener to keep RunAsync alive.
        }
    }

    #endregion // API-Surface
}
