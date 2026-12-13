using Miningcore.Rpc;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Numerics;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Alephium.Configuration;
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

namespace Miningcore.Blockchain.Alephium;

[CoinFamily(CoinFamily.Alephium)]
public class AlephiumPool : PoolBase
{
    public AlephiumPool(IComponentContext ctx,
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

    protected AlephiumJobManager manager;
    private AlephiumPoolConfigExtra extraPoolConfig;
    private AlephiumCoinTemplate coin;

    protected virtual async Task OnHelloAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<AlephiumWorkerContext>();
        var requestParams = request.ParamsAs<string[]>();

        var data = new object[]
        {
            "AlephiumStratum/1.0.0",
            false, // we do not currently support resuming connections
            poolConfig.ClientConnectionTimeout.ToString("X"),
            "0x5", // 5
            blockchainStats.NodeVersion
        };

        context.UserAgent = requestParams.FirstOrDefault()?.Trim();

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

        logger.Info(() => $"[{connection.ConnectionId}] Miner hello received (user agent withheld)");
    }

    protected virtual async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<AlephiumWorkerContext>();
        var requestParams = request.ParamsAs<string[]>();

        // setup worker context
        context.IsSubscribed = true;
        // If the user agent was set by a mining.hello, we don't want to overwrite that (to match actual protocol)
        if (string.IsNullOrEmpty(context.UserAgent))
        {
            context.UserAgent = requestParams.FirstOrDefault()?.Trim();
        }

        // Nicehash's stupid validator insists on "error" property present
        // in successful responses which is a violation of the JSON-RPC spec
        // [Respect the goddamn standards Nicehack :(]
        var response = new JsonRpcResponse<object>(connection.ConnectionId, request.Id);

        if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
        {
            response.Extra = new Dictionary<string, object>();
            response.Extra["error"] = null;
        }

        await connection.RespondAsync(response);
    }

    protected virtual async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<AlephiumWorkerContext>();
        var requestParams = request.ParamsAs<string[]>();
        var workerValue = requestParams?.Length > 0 ? requestParams[0] : null;
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        // assumes that minerName is an address
        var validAddress = await manager.ValidateAddress(minerName, ct);

        if(validAddress)
        {
            // Some miners authorize without subscribing. Use their agent for the NiceHash lookup.
            if(!context.IsSubscribed && string.IsNullOrEmpty(context.UserAgent))
                context.UserAgent = requestParams?.Length > 2 ? requestParams[2] : requestParams?.FirstOrDefault()?.Trim();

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

                context.IsSubscribed = true;
                context.AuthorizeIdentity(minerName, workerName);

                if(!ackBeforeLookup)
                    await connection.RespondAsync(response);

                // send extranonce
                await connection.NotifyAsync(AlephiumStratumMethods.SetExtraNonce, manager.GetSubscriberData(connection));

                // Static diff
                if(staticDiff.HasValue &&
                   (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                       context.VarDiff == null && staticDiff.Value > context.Difficulty))
                {
                    context.VarDiff = null; // disable vardiff
                    context.SetDifficulty(staticDiff.Value, DifficultyOrigin.Static);

                    logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {staticDiff.Value}");
                }

                var minerJobParams = CreateWorkerJob(connection) ?? throw new InvalidOperationException("No job available for login");

                // send intial update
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

    private AlephiumJobParams CreateWorkerJob(StratumConnection connection)
    {
        var source = manager.GetJobForStratum();
        if(source == null)
            return null;
        connection.Context.ApplyPendingDifficultyForJob(source);
        return PrepareWorkerJob(connection, source);
    }

    private AlephiumJobParams PrepareWorkerJob(StratumConnection connection, AlephiumJob source)
    {
        var context = connection.ContextAs<AlephiumWorkerContext>();
        var maxActiveJobs = extraPoolConfig?.MaxActiveJobs ?? 8;
        var job = source.ForWorker(context, () => manager.NextWorkerJobId("X"));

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
        var context = connection.ContextAs<AlephiumWorkerContext>();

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
                throw new AlephiumStratumException(AlephiumStratumError.InvalidWorker, "unauthorized worker");
            else if(!context.IsSubscribed)
                throw new AlephiumStratumException(AlephiumStratumError.InvalidWorker, "not subscribed");

            var requestParams = request.ParamsAs<AlephiumWorkerSubmitParams>();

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

            logger.Info(() => $"[{connection.ConnectionId}] Share accepted: D={Math.Round(share.Difficulty * AlephiumConstants.ShareMultiplier, 3)}");

            // update pool stats
            if(share.IsBlockCandidate)
                poolStats.LastPoolBlockTime = clock.Now;

            // update client stats
            context.Stats.ValidShares++;

            await UpdateVarDiffAsync(connection, false, ct);
        }

        catch(AlephiumStratumException ex)
        {
            // telemetry
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, false);

            // update client stats
            context.Stats.InvalidShares++;
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "AlephiumPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    protected virtual async Task OnNewJobAsync(AlephiumJobParams jobParams)
    {
        if(jobParams == null)
            return;
        logger.Info(() => $"Broadcasting job {jobParams.JobId}");

        await Guard(() => ForEachMinerAssignmentAsync(async (connection, ct) =>
        {
            var context = connection.ContextAs<AlephiumWorkerContext>();
            var minerJobParams = CreateWorkerJob(connection);

            if(minerJobParams != null)
                await SendJob(connection, context, minerJobParams);
        }));
    }

    private async Task SendJob(StratumConnection connection, AlephiumWorkerContext context, AlephiumJobParams jobParams)
    {
        var target = EncodeTarget(context.Difficulty);

        // clone job params
        var jobParamsActual = new AlephiumJobParams
        {
            JobId = jobParams.JobId,
            FromGroup = jobParams.FromGroup,
            ToGroup = jobParams.ToGroup,
            HeaderBlob = jobParams.HeaderBlob,
            TxsBlob = jobParams.TxsBlob,
            TargetBlob = target,
        };

        // send difficulty
        await connection.NotifyAsync(AlephiumStratumMethods.SetDifficulty, new object[] { context.Difficulty });

        // send job
        await connection.NotifyAsync(AlephiumStratumMethods.MiningNotify, new object[] { jobParamsActual });
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var multiplier = 16 * AlephiumConstants.Pow2xDiff1TargetNumZero;
        var result = shares * multiplier / interval;

        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => AlephiumConstants.ShareMultiplier;

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<AlephiumCoinTemplate>();
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<AlephiumPoolConfigExtra>();

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        var extraNonce1Size = extraPoolConfig?.ExtraNonce1Size ?? 2;

        manager = ctx.Resolve<AlephiumJobManager>(
            new TypedParameter(typeof(IExtraNonceProvider), new AlephiumExtraNonceProvider(poolConfig.Id, extraNonce1Size, clusterConfig.InstanceId)));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(()=> OnNewJobAsync(job),
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "AlephiumPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "AlephiumPool.SetupJobManager", failure: ex);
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
        return new AlephiumWorkerContext();
    }

    protected override async Task OnRequestAsync(StratumConnection connection,
        Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        if(!await AdmitDifficultyRequestAsync(connection, tsRequest.Value))
            return;

        var responseSequence = connection.ResponseSequence;
        var request = tsRequest.Value;
        var context = connection.ContextAs<AlephiumWorkerContext>();

        try
        {
            switch(request.Method)
            {
                case AlephiumStratumMethods.Hello:
                    await OnHelloAsync(connection, tsRequest);
                    break;

                case AlephiumStratumMethods.Noop:
                    context.LastActivity = clock.Now;

                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [Respect the goddamn standards Nicehack :(]
                    var responseNoop = new JsonRpcResponse<object>("1", request.Id);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        responseNoop.Extra = new Dictionary<string, object>();
                        responseNoop.Extra["error"] = null;
                    }

                    await connection.RespondAsync(responseNoop);
                    break;

                case AlephiumStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest);
                    break;

                case AlephiumStratumMethods.Authorize:
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case AlephiumStratumMethods.SubmitShare:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case AlephiumStratumMethods.SetGzip:
                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [Respect the goddamn standards Nicehack :(]
                    var responseSetGzip = new JsonRpcResponse<object>(false, request.Id);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        responseSetGzip.Extra = new Dictionary<string, object>();
                        responseSetGzip.Extra["error"] = null;
                    }

                    await connection.RespondAsync(responseSetGzip);
                    break;

                case AlephiumStratumMethods.SubmitHashrate:
                    break;

                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "AlephiumPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }
        
        catch(AlephiumStratumException ex)
        {
            if(CloseAfterStartedResponse(connection, responseSequence))
                throw;
            if(!connection.IsDisconnectRequested && !connection.IsTransportStopping)
                await connection.RespondAsync(new JsonRpcResponse(new JsonRpcError((int) ex.Code, ex.Message, null), request.Id, false));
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

    private protected override async Task RetargetWorkerAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        var source = manager.GetJobForStratum();
        if(TryRetargetForJob(connection, source, idle, ct))
            await SendJob(connection, connection.ContextAs<AlephiumWorkerContext>(), PrepareWorkerJob(connection, source));
    }
    
    private string EncodeTarget(double difficulty)
    {
        return AlephiumUtils.EncodeTarget(difficulty);
    }

    #endregion // Overrides
}
