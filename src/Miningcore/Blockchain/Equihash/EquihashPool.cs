using Miningcore.Rpc;
using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Equihash.Configuration;
using Miningcore.Blockchain.Equihash.Custom.Veruscoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Equihash;

[CoinFamily(CoinFamily.Equihash)]
public class EquihashPool : PoolBase
{
    public EquihashPool(IComponentContext ctx,
        JsonSerializerSettings serializerSettings,
        IConnectionFactory cf,
        IStatsRepository statsRepo,
        IMapper mapper,
        IMasterClock clock,
        IMessageBus messageBus,
        RecyclableMemoryStreamManager rmsm,
        NicehashService nicehashService) :
        base(ctx, serializerSettings, cf, statsRepo, mapper, clock, messageBus, rmsm, nicehashService)
    {
    }

    protected EquihashJobManager manager;
    private double hashrateDivisor;
    private EquihashPoolConfigExtra extraConfig;
    private EquihashCoinTemplate coin;

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<EquihashCoinTemplate>();

        base.Configure(pc, cc);

        extraConfig = pc.Extra.SafeExtensionDataAs<EquihashPoolConfigExtra>();

        if(pc.Template.As<EquihashCoinTemplate>().UsesZCashAddressFormat &&
           string.IsNullOrEmpty(extraConfig?.ZAddress))
            throw new TrustedPoolStartupException("Pool z-address is not configured", pc.Id);
    }

    private EquihashJobManager createEquihashExtraNonceProvider()
    {
        switch(coin.Symbol)
        {
            case "VRSC":
                return ctx.Resolve<EquihashJobManager>(new TypedParameter(typeof(IExtraNonceProvider), new VeruscoinExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId)));
            
            default:
                return ctx.Resolve<EquihashJobManager>(new TypedParameter(typeof(IExtraNonceProvider), new EquihashExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId)));
        }
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        manager = createEquihashExtraNonceProvider();

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(()=> OnNewJobAsync(job),
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "EquihashPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "EquihashPool.SetupJobManager", failure: ex);
                }));

            // start with initial blocktemplate
            await manager.Jobs.Take(1).ToTask(ct);
        }

        else
        {
            // keep updating NetworkStats
            disposables.Add(manager.Jobs.Subscribe());
        }

        hashrateDivisor = (double) new BigRational(manager.ChainConfig.Diff1BValue, EquihashConstants.ZCashDiff1b);
    }

    protected override async Task InitStatsAsync(CancellationToken ct)
    {
        await base.InitStatsAsync(ct);

        blockchainStats = manager.BlockchainStats;
    }

    private async Task SubscribeAndPublishAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        if(tsRequest.Value.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<EquihashWorkerContext>();
        var gate = await EnterAssignmentAsync(connection, ct);
        try
        {
            gate.Activate();
            ct.ThrowIfCancellationRequested();
            if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                return;

            var wasSubscribed = context.IsSubscribed;
            // The legacy hook may publish IsSubscribed before it returns. Keep the two
            // flags from opening background admission until the provider decision is final.
            var authorizeFirst = !wasSubscribed && context.IsAuthorized && clusterConfig.Nicehash?.EnableAutoDiff == true;
            if(authorizeFirst)
                context.IsAuthorized = false;

            await OnSubscribeAsync(connection, tsRequest);
            ct.ThrowIfCancellationRequested();
            if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                return;

            if(authorizeFirst)
            {
                if(context.IsSubscribed && context.IsNicehash)
                {
                    // Keep the validated identity visible during remote I/O, but leave
                    // subscription unready so broadcasts and idle retargets skip it.
                    context.IsSubscribed = false;
                    context.IsAuthorized = true;
                    gate.Release();
                    gate = null;
                    var minimum = await GetProviderMinimumAsync(context, ct);
                    gate = await EnterAssignmentAsync(connection, ct);
                    gate.Activate();
                    ct.ThrowIfCancellationRequested();
                    if(!context.IsAuthorized || connection.IsDisconnectRequested || connection.IsTransportStopping)
                        return;

                    // An accepted password already disabled VarDiff. A provider minimum
                    // may raise that assignment, never replace it with a lower value.
                    ApplyStaticDifficulty(connection, context, minimum);
                    context.IsSubscribed = true;
                }
                else
                    context.IsAuthorized = true;
            }

            if(!wasSubscribed && context.IsSubscribed && context.IsAuthorized)
                await PublishJobAsync(connection, cleanJob: true, announceTarget: true);
        }
        catch(Exception ex)
        {
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { gate?.Release(); }
    }

    private async Task<double?> GetProviderMinimumAsync(EquihashWorkerContext context, CancellationToken ct)
    {
        var minimum = await GetNicehashStaticMinDiff(context, coin.Name, coin.GetAlgorithmName(), ct);
        ct.ThrowIfCancellationRequested();
        if(minimum is { } value && (!double.IsFinite(value) || value <= 0 || value > context.WireTargetMaximumDifficulty))
            throw new StratumException(StratumError.Other, "NiceHash difficulty outside supported range");
        return minimum;
    }

    private void ApplyStaticDifficulty(StratumConnection connection, EquihashWorkerContext context, double? staticDiff)
    {
        if(staticDiff.HasValue &&
           (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
               context.VarDiff == null && staticDiff.Value > context.Difficulty))
        {
            context.VarDiff = null; // disable vardiff
            context.SetDifficulty(staticDiff.Value, DifficultyOrigin.Static);

            logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {staticDiff.Value}");

            context.AnnounceStaticDifficulty = true;
        }
    }

    // The dispatcher owns the assignment gate while running this two-argument hook.
    protected async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<EquihashWorkerContext>();
        var requestParams = request.ParamsAs<string[]>();
        if(!context.IsSubscribed)
            context.UserAgent = requestParams.FirstOrDefault()?.Trim();

        var data = new object[]
        {
            connection.ConnectionId,
        }
        .Concat(manager.GetSubscriberData(connection))
        .ToArray();

        // Nicehash's stupid validator insists on "error" property present
        // in successful responses which is a violation of the JSON-RPC spec
        // [We miss you Oliver <3 We miss you so much <3 Respect the goddamn standards Nicehash :(]
        var response = new JsonRpcResponse<object[]>(data, request.Id);

        if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
        {
            response.Extra = new Dictionary<string, object>();
            response.Extra["error"] = null;
        }

        await connection.RespondAsync(response);

        context.IsSubscribed = true;
    }

    protected async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<EquihashWorkerContext>();
        var requestParams = request.ParamsAs<string[]>();
        var workerValue = requestParams?.Length > 0 ? requestParams[0] : null;
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        // assumes that workerName is an address
        var validAddress = await manager.ValidateAddressAsync(minerName, ct);

        if(validAddress)
        {
            // extract control vars from password
            var staticDiff = GetStaticDiffFromPassparts(passParts);
            if(await RejectUnrepresentableLoginDifficultyAsync(connection, request.Id, staticDiff, ct))
                return;

            var response = new JsonRpcResponse<object>(true, request.Id);
            if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                response.Extra = new Dictionary<string, object> { ["error"] = null };

            var ackBeforeLookup = context.IsNicehash && clusterConfig.Nicehash?.EnableAutoDiff == true;
            WorkerAssignmentLease assignmentGate;
            try
            {
                if(ackBeforeLookup)
                {
                    // Drain prior work before acknowledging a re-login; the remote lookup must not hold the gate.
                    if(!await SetWorkerUnauthorizedAsync(connection, ct))
                        return;
                    ct.ThrowIfCancellationRequested();
                    if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                        return;
                    await connection.RespondAsync(response);
                }

                // Nicehash support
                var nicehashDiff = ackBeforeLookup ? await GetProviderMinimumAsync(context, ct) : null;

                if(nicehashDiff.HasValue)
                {
                    if(!staticDiff.HasValue || nicehashDiff > staticDiff)
                    {
                        logger.Info(() => $"[{connection.ConnectionId}] Nicehash detected. Using API supplied difficulty of {nicehashDiff.Value}");

                        staticDiff = nicehashDiff;
                    }

                    else
                        logger.Info(() => $"[{connection.ConnectionId}] Nicehash detected. Using miner supplied difficulty of {staticDiff.Value}");
                }

                assignmentGate = await EnterAssignmentAsync(connection, ct);
            }
            catch(Exception ex) when(ackBeforeLookup || ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // No new assignment owns the gate yet. End the failed login without sending another reply.
                Guard(() => Disconnect(connection));
                Guard(context.CloseDifficultyAssignments);
                throw;
            }

            try
            {
                assignmentGate.Activate();
                ct.ThrowIfCancellationRequested();
                if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                    return;

                context.AuthorizeIdentity(minerName, workerName);

                if(!ackBeforeLookup)
                    await connection.RespondAsync(response);

                ApplyStaticDifficulty(connection, context, staticDiff);

                if(context.IsSubscribed)
                    await PublishJobAsync(connection, cleanJob: true, announceTarget: true);

                logger.Info(() => $"[{connection.ConnectionId}] Authorized worker (identity withheld)");
            }
            catch(Exception ex)
            {
                FailAssignmentPublication(connection, ex, ct);
                throw;
            }
            finally { assignmentGate.Release(); }
        }

        else
        {
            if(!await SetWorkerUnauthorizedAsync(connection, ct))
                return;
            await connection.RespondErrorAsync(StratumError.UnauthorizedWorker, "Authorization failed", request.Id, false);

            if(TryClaimLoginFailureDisconnect(connection, ct))
            {
                // issue short-time ban if unauthorized to prevent DDos on daemon (validateaddress RPC)
                if(BanClient(connection, loginFailureBanTimeout))
                    logger.Info(() => $"[{connection.ConnectionId}] Banning unauthorized worker (identity withheld) for {loginFailureBanTimeout.TotalSeconds} sec");

                Disconnect(connection);
            }
        }
    }

    private async Task PublishJobAsync(StratumConnection connection, bool cleanJob, bool announceTarget = false,
        bool onlyIfDifficultyChanged = false, bool skipRepeatWork = false)
    {
        var context = connection.ContextAs<EquihashWorkerContext>();
        var source = manager.GetJobForStratum();
        var changed = context.ApplyPendingDifficultyForJob(source);
        if(!changed && onlyIfDifficultyChanged)
            return;

        var job = source.ForWorker(context, () => manager.NextWorkerJobId());

        // update context
        lock(context)
        {
            context.AddJob(job, manager.maxActiveJobs);
        }

        if(context.AnnounceStaticDifficulty)
        {
            await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
            context.AnnounceStaticDifficulty = false;
        }
        if(changed || announceTarget)
            await connection.NotifyAsync(EquihashStratumMethods.SetTarget, new object[] { EncodeTarget(context.Difficulty) });
        var previous = context.LastPublishedJob;
        if(skipRepeatWork && ReferenceEquals(previous, job))
            return; // The requested target was acknowledged; this exact job is still usable.
        cleanJob |= previous == null || source.BlockTemplate?.PreviousBlockhash != previous.BlockTemplate?.PreviousBlockhash ||
            source.BlockTemplate?.Height > previous.BlockTemplate?.Height;
        await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, job.GetJobParams(cleanJob));
        context.LastPublishedJob = job;
    }

    protected virtual async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<EquihashWorkerContext>();

        try
        {
            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            // check age of submission (aged submissions are usually caused by high server load)
            var requestAge = clock.Now - tsRequest.Timestamp.UtcDateTime;

            if(requestAge > maxShareAge)
            {
                logger.Warn(() => $"[{connection.ConnectionId}] Dropping stale share submission request (server overloaded?)");
                return;
            }

            // check worker state
            context.LastActivity = clock.Now;

            // validate worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.UnauthorizedWorker, "unauthorized worker");
            else if(!context.IsSubscribed)
                throw new StratumException(StratumError.NotSubscribed, "not subscribed");

            var requestParams = request.ParamsAs<string[]>();

            // submit
            var share = await manager.SubmitShareAsync(connection, requestParams, ct);
            
            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [We miss you Oliver <3 We miss you so much <3 Respect the goddamn standards Nicehash :(]
            var response = new JsonRpcResponse<object>(true, request.Id);

            if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
            {
                response.Extra = new Dictionary<string, object>();
                response.Extra["error"] = null;
            }
            
            await PublishShareAndAcknowledgeAsync(share,
                () => connection.RespondAsync(response));

            // telemetry
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, true);

            logger.Info(() => $"[{connection.ConnectionId}] Share accepted: D={Math.Round(share.Difficulty, 3)}");

            // update pool stats
            if(share.IsBlockCandidate)
                poolStats.LastPoolBlockTime = clock.Now;

            // update client stats
            context.Stats.ValidShares++;

            await UpdateVarDiffAsync(connection, false, ct);
        }

        catch(StratumException ex)
        {
            // telemetry
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, false);

            // update client stats
            context.Stats.InvalidShares++;
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "EquihashPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    private async Task OnSuggestTargetAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var assignmentGate = await EnterAssignmentAsync(connection, ct);
        try
        {
            assignmentGate.Activate();
            ct.ThrowIfCancellationRequested();
            var request = tsRequest.Value;
            var context = connection.ContextAs<EquihashWorkerContext>();

            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            var requestParams = request.ParamsAs<string[]>();
            var target = requestParams.FirstOrDefault();

            if(!string.IsNullOrEmpty(target))
            {
                if(target.Length <= 64 && target.All(char.IsAsciiHexDigit) &&
                    System.Numerics.BigInteger.TryParse("0" + target, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var targetBig) &&
                    targetBig.Sign > 0)
                {
                    var newDiff = Math.Min(context.WireTargetMaximumDifficulty,
                        (double) new BigRational(manager.ChainConfig.Diff1BValue, targetBig));
                    var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];

                    if(newDiff >= poolEndpoint.Difficulty)
                    {
                        if(!CanCompleteWorkerRequest(connection))
                            return;
                        context.EnqueueNewDifficulty(newDiff, DifficultyOrigin.Device);
                        // ZIP 301: set_target takes effect on the next job, not on outstanding work.
                        if(context.IsAuthorized && context.IsSubscribed)
                            await PublishJobAsync(connection, cleanJob: false, announceTarget: true, skipRepeatWork: true);
                        else
                        {
                            context.ApplyPendingDifficulty();
                            await connection.NotifyAsync(EquihashStratumMethods.SetTarget, new object[] { EncodeTarget(context.Difficulty) });
                        }
                    }

                    else
                        await connection.RespondErrorAsync(StratumError.Other, "suggested difficulty too low", request.Id);
                }

                else
                    await connection.RespondErrorAsync(StratumError.Other, "invalid target", request.Id);
            }

            else
                await connection.RespondErrorAsync(StratumError.Other, "invalid target", request.Id);
        }
        catch(Exception ex)
        {
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { assignmentGate.Release(); }
    }

    protected override async Task OnRequestAsync(StratumConnection connection,
        Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        if(!await AdmitDifficultyRequestAsync(connection, tsRequest.Value))
            return;

        var responseSequence = connection.ResponseSequence;
        var request = tsRequest.Value;

        try
        {
            switch(request.Method)
            {
                case BitcoinStratumMethods.Subscribe:
                    await SubscribeAndPublishAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.Authorize:
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.SubmitShare:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case EquihashStratumMethods.SuggestTarget:
                    await OnSuggestTargetAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.ExtraNonceSubscribe:
                    // ignored
                    break;

                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "EquihashPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await HandleRequestDenialAsync(connection, responseSequence, request.Id, ex);
        }
    }

    protected async Task OnNewJobAsync(object jobParams)
    {
        logger.Info(() => $"Broadcasting job {((object[]) jobParams)[0]}");

        await Guard(() => ForEachMinerAssignmentAsync((connection, _) => PublishJobAsync(connection, cleanJob: false)));
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var multiplier = BitcoinConstants.Pow2x32;
        var result = shares * multiplier / interval / 1000000 * 2;
        
        result /= hashrateDivisor;
        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override bool IsWorkerReadyForSweep(StratumConnection connection) =>
        base.IsWorkerReadyForSweep(connection) && connection.Context.IsSubscribed;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => 1;

    protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken ct)
    {
        await base.OnVarDiffUpdateAsync(connection, newDiff, ct);

        await PublishJobAsync(connection, cleanJob: false, onlyIfDifficultyChanged: true);
    }

    protected override WorkerContextBase CreateWorkerContext()
    {
        return new EquihashWorkerContext
        {
            WireTargetMaximumDifficulty = UInt256ShareTarget.MaximumDifficulty(manager.ChainConfig.Diff1BValue)
        };
    }

    private string EncodeTarget(double difficulty)
    {
        return EquihashUtils.EncodeTarget(difficulty, manager.ChainConfig);
    }
}
