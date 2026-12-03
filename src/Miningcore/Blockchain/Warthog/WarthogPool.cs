using Miningcore.Rpc;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Warthog;
using Miningcore.Blockchain.Warthog.Configuration;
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
using NLog;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Warthog;

[CoinFamily(CoinFamily.Warthog)]
public class WarthogPool : PoolBase
{
    public WarthogPool(IComponentContext ctx,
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

    private WarthogJobManager manager;
    private WarthogPoolConfigExtra extraPoolConfig;
    private WarthogCoinTemplate coin;

    protected virtual async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<WarthogWorkerContext>();
        ct.ThrowIfCancellationRequested();
        if(!CanCompleteWorkerRequest(connection))
            return;
        // Requests are serial per socket. Retained jobs still validate against
        // this subscription's extranonce; a repeat must not renegotiate it.
        if(context.IsSubscribed)
            throw new StratumException(StratumError.Other, "Already subscribed");

        var requestParams = request.ParamsAs<string[]>();

        if(requestParams?.Length < 1)
            throw new StratumException(StratumError.Other, "invalid params");

        context.UserAgent = requestParams.FirstOrDefault()?.Trim();

        var subscriberData = manager.GetSubscriberData(connection);
        var data = new object[]
        {
            new object[]
            {
                new object[] { BitcoinStratumMethods.MiningNotify, connection.ConnectionId }
            }
        }
        .Concat(subscriberData)
        .ToArray();

        // Nicehash's stupid validator insists on "error" property present
        // in successful responses which is a violation of the JSON-RPC spec
        // [Respect the goddamn standards Nicehack :(]
        var response = new JsonRpcResponse<object[]>(data, request.Id);

        if(context.IsNicehash || context.IsJanusMiner)
        {
            response.Extra = new Dictionary<string, object>();
            response.Extra["error"] = null;
        }

        await connection.RespondAsync(response);

        // setup worker context
        ct.ThrowIfCancellationRequested();
        if(!CanCompleteWorkerRequest(connection))
            return;
        context.IsSubscribed = true;

        // Nicehash support
        var nicehashDiff = await GetNicehashStaticMinDiff(context, coin.Name, coin.GetAlgorithmName(), ct);

        var assignmentGate = await EnterAssignmentAsync(connection, ct);
        try
        {
            assignmentGate.Activate();
            ct.ThrowIfCancellationRequested();
            if(!CanCompleteWorkerRequest(connection))
                return;
            if(nicehashDiff.HasValue)
            {
                logger.Info(() => $"[{connection.ConnectionId}] Nicehash detected. Using API supplied difficulty of {nicehashDiff.Value}");

                context.VarDiff = null; // disable vardiff
                context.SetDifficulty(nicehashDiff.Value, DifficultyOrigin.Static);
            }
        }
        catch(Exception ex)
        {
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { assignmentGate.Release(); }
    }
    
    protected virtual async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<WarthogWorkerContext>();
        if(!context.IsSubscribed)
            throw new StratumException(StratumError.NotSubscribed, "subscribe first please, we aren't savages");

        var requestParams = request.ParamsAs<string[]>();

        if(requestParams?.Length < 1)
        {
            if(!await SetWorkerUnauthorizedAsync(connection, ct))
                return;
            throw new StratumException(StratumError.Other, "invalid params");
        }

        var workerValue = requestParams?.Length > 0 ? requestParams[0] : null;
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        // assumes that minerName is an address
        var validAddress = await manager.ValidateAddressAsync(minerName, ct);

        if(validAddress)
        {
            // extract control vars from password
            var staticDiff = GetStaticDiffFromPassparts(passParts);

            var assignmentGate = await EnterAssignmentAsync(connection, ct);
            try
            {
                assignmentGate.Activate();
                ct.ThrowIfCancellationRequested();
                if(connection.IsDisconnectRequested)
                    return;

                context.AuthorizeIdentity(minerName, workerName);

                var response = new JsonRpcResponse<object>(true, request.Id);

                if(context.IsNicehash || context.IsJanusMiner)
                {
                    response.Extra = new Dictionary<string, object>();
                    response.Extra["error"] = null;
                }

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

                await PublishJobAsync(connection, announceInitialDifficulty: true);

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

    // Called with the assignment gate held. A later manager update cannot change
    // the ceiling between this selection and registration of the worker job.
    private async Task PublishJobAsync(StratumConnection connection, bool announceInitialDifficulty = false,
        bool onlyIfDifficultyChanged = false)
    {
        var context = connection.ContextAs<WarthogWorkerContext>();
        var source = manager.GetJobForStratum();
        var changed = context.ApplyPendingDifficultyForJob(source);
        if(onlyIfDifficultyChanged && !changed)
            return;
        var maxActiveJobs = extraPoolConfig?.MaxActiveJobs ?? 4;
        var job = source.ForWorker(context, () => manager.NextWorkerJobId());

        // update context
        lock(context)
        {
            context.AddJob(job, maxActiveJobs);
        }

        // The manager installs work on a changed header parent, not on height or job ID.
        var cleanJob = announceInitialDifficulty ||
            context.LastAssignedPrevHash is { } previous && previous != source.PrevHash;
        var jobParams = job.GetJobParams(cleanJob);
        if(changed || announceInitialDifficulty)
            await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
        await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, jobParams);
        context.LastAssignedPrevHash = source.PrevHash;
    }

    protected virtual async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<WarthogWorkerContext>();
        var responseSequence = connection.ResponseSequence;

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
            // [Respect the goddamn standards Nicehack :(]
            var response = new JsonRpcResponse<object>(true, request.Id);

            if(context.IsNicehash || context.IsJanusMiner)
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

        catch(StratumException ex) when(connection.ResponseSequence == responseSequence)
        {
            // telemetry
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, false);

            // update client stats
            context.Stats.InvalidShares++;
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "WarthogPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            if(!context.IsJanusMiner || connection.IsDisconnectRequested || connection.IsTransportStopping)
                throw;

            // JanusMiner expects a success-shaped rejection while the session is live.
            await connection.RespondAsync(new JsonRpcResponse<object>(true, request.Id)
            {
                Extra = new Dictionary<string, object> { ["error"] = null },
            });
        }
    }

    protected virtual async Task OnNewJobAsync(object jobParams)
    {
        logger.Info(() => $"Broadcasting job {((object[]) jobParams)[0]}");

        await Guard(() => ForEachMinerAssignmentAsync((connection, _) =>
            PublishJobAsync(connection)));
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var result = shares / interval;

        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => 1;

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<WarthogCoinTemplate>();
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<WarthogPoolConfigExtra>();

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        var extraNonce1Size = extraPoolConfig?.ExtraNonce1Size ?? 4;

        manager = ctx.Resolve<WarthogJobManager>(
            new TypedParameter(typeof(IExtraNonceProvider), new WarthogExtraNonceProvider(poolConfig.Id, extraNonce1Size, clusterConfig.InstanceId)));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(()=> OnNewJobAsync(job),
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "WarthogPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "WarthogPool.SetupJobManager", failure: ex);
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
        return new WarthogWorkerContext();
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
                case BitcoinStratumMethods.Authorize:
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.SubmitShare:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "WarthogPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await HandleRequestDenialAsync(connection, responseSequence, request.Id, ex);
        }
    }

    protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken ct)
    {
        await base.OnVarDiffUpdateAsync(connection, newDiff, ct);

        await PublishJobAsync(connection, onlyIfDifficultyChanged: true);
    }

    #endregion // Overrides
}
