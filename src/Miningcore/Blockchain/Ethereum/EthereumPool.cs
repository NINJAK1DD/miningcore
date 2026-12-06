using Miningcore.Rpc;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Ethereum.Configuration;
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
using Newtonsoft.Json;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Ethereum;

[CoinFamily(CoinFamily.Ethereum)]
public class EthereumPool : PoolBase
{
    public EthereumPool(IComponentContext ctx,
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

    private EthereumJobManager manager;
    private EthereumCoinTemplate coin;
    private EthereumPoolConfigExtra extraPoolConfig;
    private string v1LoginMethod;

    protected override bool IsDifficultyLogin(string method) =>
        base.IsDifficultyLogin(method) || method != null && method == v1LoginMethod;

    #region // Protocol V2 handlers - https://github.com/nicehash/Specifications/blob/master/EthereumStratum_NiceHash_v1.0.0.txt

    private async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<EthereumWorkerContext>();

        if(request.Id == null)
            throw new StratumException(StratumError.Other, "missing request id");

        var requestParams = request.ParamsAs<string[]>();

        if(requestParams == null || requestParams.Length < 2 || requestParams.Any(string.IsNullOrEmpty))
            throw new StratumException(StratumError.MinusOne, "invalid request");

        // Requests are serial per socket. Reject a protocol switch without touching the
        // established session; commit a valid subscription atomically with respect to broadcasts.
        if(context.ProtocolVersion == 1)
            throw new StratumException(StratumError.MinusOne, "protocol mismatch");
        await RunAssignmentAsync(connection, () => CommitSubscriptionAsync(connection, context, request, requestParams[0]), ct);
    }

    private async Task CommitSubscriptionAsync(StratumConnection connection, EthereumWorkerContext context, JsonRpcRequest request, string agent)
    {
        if(!CanCompleteWorkerRequest(connection))
            return;
        if(!context.IsSubscribed)
        {
            manager.PrepareWorker(connection);
            context.UserAgent = agent.Trim();
        }

        var data = new object[]
        {
            new object[]
            {
                EthereumStratumMethods.MiningNotify,
                connection.ConnectionId,
                EthereumConstants.EthereumStratumVersion
            },
            context.ExtraNonce1
        }
        .ToArray();

        // Nicehash's stupid validator insists on "error" property present
        // in successful responses which is a violation of the JSON-RPC spec
        var response = new JsonRpcResponse<object[]>(data, request.Id);

        if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
        {
            response.Extra = new Dictionary<string, object>();
            response.Extra["error"] = null;
        }

        await connection.RespondAsync(response);

        // setup worker context
        context.ProtocolVersion = 2;
        context.IsSubscribed = true;
    }

    private Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct) =>
        AuthorizeWorkerAsync(connection, tsRequest, ct, isV1: false);

    private async Task AuthorizeWorkerAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest,
        CancellationToken ct, bool isV1)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<EthereumWorkerContext>();

        if(request.Id == null)
            throw new StratumException(isV1 ? StratumError.Other : StratumError.MinusOne, "missing request id");

        var requestParams = request.ParamsAs<string[]>();
        if(isV1 && requestParams?.Length < 1)
        {
            if(!await SetWorkerUnauthorizedAsync(connection, ct))
                return;
            throw new StratumException(StratumError.MinusOne, "invalid request");
        }

        var workerValue = requestParams?.Length > 0 ? requestParams[0] : "0";
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        var workerParts = workerValue?.Split('.');
        var minerName = workerParts?.Length > 0 ? workerParts[0].Trim() : null;
        var workerName = workerParts?.Length > 1 ? workerParts[1].Trim() : "0";

        var validAddress = manager.ValidateAddress(minerName);
        var response = new JsonRpcResponse<object>(validAddress, request.Id);
        if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
            response.Extra = new Dictionary<string, object> { ["error"] = null };

        if(!validAddress)
        {
            if(!await SetWorkerUnauthorizedAsync(connection, ct))
                return;
            await connection.RespondAsync(response);

            if(TryClaimLoginFailureDisconnect(connection, ct))
            {
                if(BanClient(connection, loginFailureBanTimeout))
                    logger.Info(() => $"[{connection.ConnectionId}] Banning unauthorized worker (identity withheld) for {loginFailureBanTimeout.TotalSeconds} sec");

                Disconnect(connection);
            }

            return;
        }

        // extract control vars from password
        var staticDiff = GetStaticDiffFromPassparts(passParts);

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

            if(isV1)
            {
                manager.PrepareWorker(connection);
                context.ProtocolVersion = 1;
                context.IsSubscribed = true;
            }

            context.AuthorizeIdentity(minerName.ToLowerInvariant(), workerName);

            if(!ackBeforeLookup)
                await connection.RespondAsync(response);

            // Static diff
            if(staticDiff.HasValue &&
               (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                   context.VarDiff == null && staticDiff.Value > context.Difficulty))
            {
                context.VarDiff = null; // disable vardiff
                context.SetDifficulty(staticDiff.Value, DifficultyOrigin.Static);

                logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {staticDiff.Value}");
            }

            if(!isV1)
                await SendJob(context, connection, announceInitialDifficulty: true);

            logger.Info(() => $"[{connection.ConnectionId}] Authorized worker (identity withheld)");
        }
        catch(Exception ex)
        {
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { assignmentGate.Release(); }
    }

    private EthereumJob CreateWorkerJob(EthereumWorkerContext context, out bool difficultyChanged)
    {
        var template = manager.GetJobForStratum();
        difficultyChanged = context.ApplyPendingDifficultyForJob(template);
        var job = template.ForWorker(context, () => manager.NextWorkerJobId("x8"));

        // update context
        lock(context)
        {
            context.AddJob(job, 6);
        }

        return job;
    }

    private async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct, bool v1 = false)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<EthereumWorkerContext>();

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

            // validate worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.UnauthorizedWorker, "unauthorized worker");
            if(!context.IsSubscribed)
                throw new StratumException(StratumError.NotSubscribed, "not subscribed");

            // check request
            var submitRequest = request.ParamsAs<string[]>();

            if(submitRequest.Length != 3 ||
               submitRequest.Any(string.IsNullOrEmpty))
                throw new StratumException(StratumError.MinusOne, "malformed PoW result");

            // recognize activity
            context.LastActivity = clock.Now;

            // submit
            Share share;

            if(!v1)
                share = await manager.SubmitShareV2Async(connection, submitRequest, ct);
            else
                share = await manager.SubmitShareV1Async(connection, submitRequest, GetWorkerNameFromV1Request(request, context), ct);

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

            logger.Info(() => $"[{connection.ConnectionId}] Share accepted: D={Math.Round(share.Difficulty / EthereumConstants.Pow2x32, 3)}");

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
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "EthereumPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    private async Task SendJob(EthereumWorkerContext context, StratumConnection connection, bool announceInitialDifficulty = false)
    {
        var ethereumJob = CreateWorkerJob(context, out var difficultyChanged);
        if(difficultyChanged || announceInitialDifficulty)
            await connection.NotifyAsync(EthereumStratumMethods.SetDifficulty, new object[] { context.Difficulty });

        // send job
        await connection.NotifyAsync(EthereumStratumMethods.MiningNotify, ethereumJob.GetJobParamsForStratum());
    }

    #endregion // Protocol V2 handlers

    #region // Protocol V1 handlers - https://github.com/sammy007/open-ethereum-pool/blob/master/docs/STRATUM.md

    private Task OnSubmitLoginAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct) =>
        AuthorizeWorkerAsync(connection, tsRequest, ct, isV1: true);

    private async Task OnGetWorkAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var issuingWork = false;
        var assignmentGate = await EnterAssignmentAsync(connection, ct);
        try
        {
            assignmentGate.Activate();
            ct.ThrowIfCancellationRequested();
            var request = tsRequest.Value;
            var context = connection.ContextAs<EthereumWorkerContext>();

            if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                return;
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.UnauthorizedWorker, "unauthorized worker");

            issuingWork = true;
            await connection.RespondAsync(CreateWorkResponse(context, request.Id));
        }
        catch(Exception ex) when(issuingWork || ex is not StratumException)
        {
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { assignmentGate.Release(); }
    }

    private JsonRpcResponse<object[]> CreateWorkResponse(EthereumWorkerContext context, object requestId)
    {
        // V1 carries its target in every work response, including polling.
        var ethereumJob = CreateWorkerJob(context, out _);
        var parameters = ethereumJob.GetWorkParamsForStratum(context);

        // Nicehash's stupid validator insists on "error" property present
        // in successful responses which is a violation of the JSON-RPC spec
        // [We miss you Oliver <3 We miss you so much <3 Respect the goddamn standards Nicehash :(]
        var response = new JsonRpcResponse<object[]>(parameters, requestId);

        if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
        {
            response.Extra = new Dictionary<string, object>();
            response.Extra["error"] = null;
        }

        return response;
    }

    #endregion // Protocol V1 handlers

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<EthereumCoinTemplate>();
        v1LoginMethod = coin.RpcMethodPrefix + EthereumStratumMethods.SubmitLogin;
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<EthereumPoolConfigExtra>();

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        manager = ctx.Resolve<EthereumJobManager>(
            new TypedParameter(typeof(IExtraNonceProvider), new EthereumExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId)));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(_ => Observable.FromAsync(() =>
                    Guard(OnNewJobAsync,
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "EthereumPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "EthereumPool.SetupJobManager", failure: ex);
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
        return new EthereumWorkerContext();
    }

    private static string GetWorkerNameFromV1Request(JsonRpcRequest request, EthereumWorkerContext context)
    {
        if(request.Extra?.TryGetValue(EthereumConstants.RpcRequestWorkerPropertyName, out var tmp) == true && tmp is string workerNameValue)
            return workerNameValue;

        return context.Worker;
    }

    protected virtual async Task OnNewJobAsync()
    {
        logger.Info(() => $"Broadcasting job {manager.CurrentJobId}");

        await Guard(() => ForEachMinerAssignmentAsync(async (connection, ct) =>
        {
            var context = connection.ContextAs<EthereumWorkerContext>();

            switch(context.ProtocolVersion)
            {
                case 1:
                    await connection.PushV1WorkAsync(CreateWorkResponse(context, 0));
                    break;

                case 2:
                    await SendJob(context, connection);
                    break;
            }
        }));
    }

    protected void EnsureProtocolVersion(EthereumWorkerContext context, int version)
    {
        if(context.ProtocolVersion != version)
            throw new StratumException(StratumError.MinusOne, $"protocol mismatch");
    }

    protected override async Task OnRequestAsync(StratumConnection connection,
        Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var prefix = coin?.RpcMethodPrefix ?? string.Empty;
        if(extraPoolConfig?.EnableEthashStratumV1 != true && (request.Method == v1LoginMethod ||
            request.Method?.StartsWith(prefix, StringComparison.Ordinal) == true &&
            request.Method.AsSpan(prefix.Length) is EthereumStratumMethods.GetWork or EthereumStratumMethods.SubmitWork))
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "EthereumPool.OnRequestAsync");
            await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
            return;
        }
        if(!await AdmitDifficultyRequestAsync(connection, request))
            return;

        var responseSequence = connection.ResponseSequence;
        var context = connection.ContextAs<EthereumWorkerContext>();
        var loginAttempt = false;

        try
        {
            switch(request.Method)
            {
                // V2/Nicehash Stratum Methods
                case EthereumStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest, ct);
                    break;

                case EthereumStratumMethods.Authorize:
                    EnsureProtocolVersion(context, 2);
                    loginAttempt = true;

                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case EthereumStratumMethods.SubmitShare:
                    EnsureProtocolVersion(context, 2);

                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case EthereumStratumMethods.ExtraNonceSubscribe:
                    EnsureProtocolVersion(context, 2);

                    // Pretend to support it even though we actually do not. Some miners drop the connection upon receiving an error from this

                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [We miss you Oliver <3 We miss you so much <3 Respect the goddamn standards Nicehash :(]
                    var responseSubscribe = new JsonRpcResponse<object>(true, request.Id);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        responseSubscribe.Extra = new Dictionary<string, object>();
                        responseSubscribe.Extra["error"] = null;
                    }

                    await connection.RespondAsync(responseSubscribe);
                    break;

                // V1 Stratum methods
                // There are several reports of bad actors taking advantage of the old "Ethash Stratum V1" protocol in order to perform multiple dangerous attacks like man-in-the-middle (MITM) attacks
                // https://braiins.com/blog/hashrate-robbery-stratum-v2-fixes-this-and-more
                // https://eips.ethereum.org/EIPS/eip-1571
                // https://github.com/AndreaLanfranchi/EthereumStratum-2.0.0/issues/10#issuecomment-595053258
                // Based on that critical fact, mining pool should be cautious of the risks of using a such deprecated and broken stratum protocol. Used it at your own risks.
                case var _ when request.Method == v1LoginMethod:
                    if(context.ProtocolVersion == 2)
                        throw new StratumException(StratumError.MinusOne, "protocol mismatch");
                    loginAttempt = true;
                    await OnSubmitLoginAsync(connection, tsRequest, ct);
                    break;

                case var _ when request.Method == coin.RpcMethodPrefix + EthereumStratumMethods.GetWork:
                    EnsureProtocolVersion(context, 1);
                    logger.Warn(() => $"Use of Ethash Stratum V1 method: {StratumDiagnostics.Method(request.Method)}");
                    await OnGetWorkAsync(connection, tsRequest, ct);
                    break;

                case var _ when request.Method == coin.RpcMethodPrefix + EthereumStratumMethods.SubmitWork:
                    EnsureProtocolVersion(context, 1);
                    logger.Warn(() => $"Use of Ethash Stratum V1 method: {StratumDiagnostics.Method(request.Method)}");
                    await OnSubmitAsync(connection, tsRequest, ct, true);
                    break;

                case var _ when request.Method == coin.RpcMethodPrefix + EthereumStratumMethods.SubmitHashrate:
                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [We miss you Oliver <3 We miss you so much <3 Respect the goddamn standards Nicehash :(]
                    var responseSubmitHashrate = new JsonRpcResponse<object>(true, request.Id);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        responseSubmitHashrate.Extra = new Dictionary<string, object>();
                        responseSubmitHashrate.Extra["error"] = null;
                    }

                    await connection.RespondAsync(responseSubmitHashrate);
                    break;

                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "EthereumPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await HandleRequestDenialAsync(connection, responseSequence, request.Id, ex,
                revokeAuthorization: loginAttempt, ct: ct);
        }
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var result = shares / interval;
        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => 1;

    protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken ct)
    {
        await base.OnVarDiffUpdateAsync(connection, newDiff, ct);

        var context = connection.ContextAs<EthereumWorkerContext>();

        if(context.HasPendingDifficulty)
        {
            switch(context.ProtocolVersion)
            {
                case 1:
                    await connection.PushV1WorkAsync(CreateWorkResponse(context, 0));
                    break;

                case 2:
                    await SendJob(context, connection);
                    break;
            }
        }
    }

    #endregion // Overrides
}
