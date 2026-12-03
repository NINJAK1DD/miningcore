using Miningcore.Rpc;
using System.Numerics;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Kaspa.Configuration;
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

namespace Miningcore.Blockchain.Kaspa;

[CoinFamily(CoinFamily.Kaspa)]
public class KaspaPool : PoolBase
{
    public KaspaPool(IComponentContext ctx,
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

    protected KaspaJobManager manager;
    private KaspaPoolConfigExtra extraPoolConfig;
    private KaspaCoinTemplate coin;
    
    protected virtual async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<KaspaWorkerContext>();

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");
            
        // setup worker context
        var requestParams = request.ParamsAs<string[]>();
        context.UserAgent = requestParams.FirstOrDefault()?.Trim();
        context.IsLargeJob = manager.ValidateIsLargeJob(context.UserAgent);

        if(manager.ValidateIsGodMiner(context.UserAgent))
        {
            var data = new object[]
            {
                null,
            }
            .Concat(manager.GetSubscriberData(connection))
            .ToArray();

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [We miss you Oliver <3 We miss you so much <3 Respect the goddamn standards Nicehash :(]
            var response = new JsonRpcResponse<object[]>(data, request.Id);

            if(poolConfig.EnableAsicBoost == true)
            {
                response.Extra = new Dictionary<string, object>();
                response.Extra["error"] = null;
            }

            await connection.RespondAsync(response);
        }
        
        else
        {
            var data = new object[]
            {
                true,
                "KaspaStratum/1.0.0",
            };

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [Respect the goddamn standards Nicehack :(]
            var response = new JsonRpcResponse<object[]>(data, request.Id);

            if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
            {
                response.Extra = new Dictionary<string, object>();
                response.Extra["error"] = null;
            }

            await connection.RespondAsync(response);
            await connection.NotifyAsync(KaspaStratumMethods.SetExtraNonce, manager.GetSubscriberData(connection));
        }

        context.IsSubscribed = true;
    }

    protected virtual async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");
        
        var context = connection.ContextAs<KaspaWorkerContext>();
        
        if(!context.IsSubscribed)
            throw new StratumException(StratumError.NotSubscribed, "subscribe first please, we aren't savages");
        
        var requestParams = request.ParamsAs<string[]>();

        var workerValue = requestParams?.Length > 0 ? requestParams[0] : null;
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        // assumes that minerName is an address
        var (_, addressError) = KaspaUtils.ValidateAddress(minerName, manager.Network, coin);
        if(addressError == null)
        {
            // extract control vars from password
            var staticDiff = GetStaticDiffFromPassparts(passParts);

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
                    if(connection.IsDisconnectRequested)
                        return;
                    await connection.RespondAsync(response);
                }

                // Nicehash support
                var nicehashDiff = await GetNicehashStaticMinDiff(context, coin.Name, coin.GetAlgorithmName(), ct);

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
                if(connection.IsDisconnectRequested)
                    return;

                context.AuthorizeIdentity(minerName, workerName);

                if(!ackBeforeLookup)
                    await connection.RespondAsync(response);

                // Static diff
                if(staticDiff.HasValue &&
                   (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                       context.VarDiff == null && staticDiff.Value > context.Difficulty))
                {
                    // There are several reports of IDIOTS mining with ridiculous amount of hashrate and maliciously using a very low staticDiff in order to attack mining pools.
                    // StaticDiff is now disabled by default for the KASPA family. Use it at your own risks.
                    if(extraPoolConfig.EnableStaticDifficulty)
                        context.VarDiff = null; // disable vardiff

                    context.SetDifficulty(staticDiff.Value, extraPoolConfig.EnableStaticDifficulty ? DifficultyOrigin.Static : DifficultyOrigin.Automatic);
                    context.ApplyPendingDifficulty();

                    if(extraPoolConfig.EnableStaticDifficulty)
                        logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {staticDiff.Value}");
                    else
                        logger.Warn(() => $"[{connection.ConnectionId}] Requesting static difficulty of {staticDiff.Value} (Request has been ignored and instead used as 'initial difficulty' for varDiff)");
                }

                var minerJobParams = CreateWorkerJob(connection);

                // send intial update
                await connection.NotifyAsync(KaspaStratumMethods.SetDifficulty, new object[] { context.Difficulty });
                await SendJob(connection, context, minerJobParams);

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
            logger.Warn(() => $"[{connection.ConnectionId}] Unauthorized worker: invalid-address");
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

    private object[] CreateWorkerJob(StratumConnection connection)
    {
        WarnAboveCandidateTarget(connection);
        var context = connection.ContextAs<KaspaWorkerContext>();
        var maxActiveJobs = extraPoolConfig?.MaxActiveJobs ?? 8;
        var job = (KaspaJob) manager.GetJobForStratum().ForWorker(context, () => manager.NextWorkerJobId("D"));

        // update context
        lock(context)
        {
            context.AddJob(job, maxActiveJobs);
        }

        return job.GetJobParams();
    }

    protected virtual async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<KaspaWorkerContext>();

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
                throw new StratumException(StratumError.UnauthorizedWorker, "Unauthorized worker");
            else if(!context.IsSubscribed)
                throw new StratumException(StratumError.NotSubscribed, "Not subscribed");

            var requestParams = request.ParamsAs<string[]>();

            // submit
            var share = await manager.SubmitShareAsync(connection, requestParams, ct);

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [Respect the goddamn standards Nicehack :(]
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

            logger.Info(() => $"[{connection.ConnectionId}] Share accepted: D={Math.Round(share.Difficulty * coin.ShareMultiplier, 3)}");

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
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "KaspaPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    protected virtual async Task OnNewJobAsync(object[] jobParams)
    {
        logger.Info(() => $"Broadcasting job {jobParams[0]}");

        await Guard(() => ForEachMinerAssignmentAsync(async (connection, ct) =>
        {
            var context = connection.ContextAs<KaspaWorkerContext>();

            // varDiff: if the client has a pending difficulty change, apply it now
            if(context.ApplyPendingDifficulty())
                await connection.NotifyAsync(KaspaStratumMethods.SetDifficulty, new object[] { context.Difficulty });

            var minerJobParams = CreateWorkerJob(connection);

            await SendJob(connection, context, minerJobParams);
        }));
    }

    private async Task SendJob(StratumConnection connection, KaspaWorkerContext context, object[] jobParams)
    {
        object[] jobParamsActual;
        if(context.IsLargeJob)
        {
            jobParamsActual = new object[] {
                jobParams[0],
                jobParams[1],
            };
        }
        else
        {
            jobParamsActual = new object[] {
                jobParams[0],
                jobParams[2],
                jobParams[3],
            };
        }

        // send job
        await connection.NotifyAsync(KaspaStratumMethods.MiningNotify, jobParamsActual);
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var multiplier = coin.HashrateMultiplier;
        var result = shares * multiplier / interval;

        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => coin.ShareMultiplier;

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<KaspaCoinTemplate>();
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<KaspaPoolConfigExtra>();

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        var extraNonce1Size = extraPoolConfig?.ExtraNonce1Size ?? 2;

        manager = ctx.Resolve<KaspaJobManager>(
            new TypedParameter(typeof(IExtraNonceProvider), new KaspaExtraNonceProvider(poolConfig.Id, extraNonce1Size, clusterConfig.InstanceId)));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(()=> OnNewJobAsync(job),
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "KaspaPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "KaspaPool.SetupJobManager", failure: ex);
                }));

            // start with initial blocktemplate
            await manager.Jobs.Take(1).ToTask(ct);
        }

        else
        {
            // keep updating NetworkStats
            disposables.Add(manager.Jobs.Subscribe());
        }
    }

    protected override async Task InitStatsAsync(CancellationToken ct)
    {
        await base.InitStatsAsync(ct);

        blockchainStats = manager.BlockchainStats;
    }

    protected override WorkerContextBase CreateWorkerContext()
    {
        return new KaspaWorkerContext();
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
                case KaspaStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest, ct);
                    break;
                
                case KaspaStratumMethods.ExtraNonceSubscribe:
                    var context = connection.ContextAs<KaspaWorkerContext>();
                    
                    var data = new object[]
                    {
                        context.ExtraNonce1,
                        KaspaConstants.ExtranoncePlaceHolderLength - manager.GetExtraNonce1Size(),
                    };
                    
                    await connection.NotifyAsync(KaspaStratumMethods.SetExtraNonce, data);
                    break;
                
                case KaspaStratumMethods.Authorize:
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case KaspaStratumMethods.SubmitShare:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;
                
                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "KaspaPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await HandleRequestDenialAsync(connection, responseSequence, request.Id, ex);
        }
    }

    protected override async Task<double?> GetNicehashStaticMinDiff(WorkerContextBase context, string coinName, string algoName, CancellationToken ct)
    {
        var result = await base.GetNicehashStaticMinDiff(context, coinName, algoName, ct);

        // adjust value to fit with our target value calculation
        if(result.HasValue)
            result = result.Value / uint.MaxValue;

        return result;
    }

    protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken ct)
    {
        await base.OnVarDiffUpdateAsync(connection, newDiff, ct);

        var context = connection.ContextAs<KaspaWorkerContext>();

        if(context.ApplyPendingDifficulty())
        {
            var minerJobParams = CreateWorkerJob(connection);

            // send varDiff update
            await connection.NotifyAsync(KaspaStratumMethods.SetDifficulty, new object[] { context.Difficulty });
            await SendJob(connection, context, minerJobParams);
        }
    }

    #endregion // Overrides
}
