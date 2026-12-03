using Miningcore.Rpc;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Handshake;
using Miningcore.Configuration;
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

namespace Miningcore.Blockchain.Handshake;

[CoinFamily(CoinFamily.Handshake)]
public class HandshakePool : PoolBase
{
    public HandshakePool(IComponentContext ctx,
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

    private HandshakeJobManager manager;
    private BitcoinTemplate coin;
    
    protected virtual async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<HandshakeWorkerContext>();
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

                if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                {
                    response.Extra = new Dictionary<string, object>();
                    response.Extra["error"] = null;
                }

                await connection.RespondAsync(response);

                // Static diff
                var changeDifficulty = staticDiff.HasValue &&
                   (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                       context.VarDiff == null && staticDiff.Value > context.Difficulty);
                if(changeDifficulty)
                {
                    context.VarDiff = null; // disable vardiff
                    context.SetDifficulty(staticDiff.Value, DifficultyOrigin.Static);

                    logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {staticDiff.Value}");

                    await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
                }

                if(context.IsSubscribed)
                {
                    // A broadcast between subscription and authorization may have skipped this worker.
                    var template = manager.GetJobForStratum();
                    var catchUp = context.LastAssignedTemplateId != template.JobId;
                    if(changeDifficulty || catchUp)
                        await PublishJobUpdateAsync(connection, catchUp, template);
                }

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

    protected virtual async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<HandshakeWorkerContext>();
        
        var requestParams = request.ParamsAs<string[]>();

        if(requestParams?.Length < 1)
            throw new StratumException(StratumError.Other, "invalid params");

        var assignmentGate = await EnterAssignmentAsync(connection, ct);
        try
        {
            assignmentGate.Activate();
            ct.ThrowIfCancellationRequested();
            if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                return;

            // A repeated subscription replaces the extranonce of the prior session.
            context.IsSubscribed = false;
            // The following is weird but for some unknown reason all the other pools do the same in order to carry all these Goldshell miners with their own vision of JSON-RPC
            var subscriberData = manager.GetSubscriberData(connection);

            var data = new object[]
            {
                new object[]
                {
                    new object[] { BitcoinStratumMethods.MiningNotify, subscriberData[0] },
                    new object[] { BitcoinStratumMethods.SetDifficulty, subscriberData[0] }
                }
            }
            .Concat(subscriberData)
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

            // setup worker context
            context.UserAgent = requestParams.FirstOrDefault()?.Trim();

            // Socket requests are serial. Sweeps may run during the lookup, but
            // this worker is ineligible until the first assignment is ready.
            assignmentGate.Release();
            assignmentGate = null;
            var nicehashDiff = await GetNicehashStaticMinDiff(context, coin.Name, coin.GetAlgorithmName(), ct);
            assignmentGate = await EnterAssignmentAsync(connection, ct);
            assignmentGate.Activate();
            ct.ThrowIfCancellationRequested();
            if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                return;

            if(nicehashDiff.HasValue)
            {
                logger.Info(() => $"[{connection.ConnectionId}] Nicehash detected. Using API supplied difficulty of {nicehashDiff.Value}");

                context.VarDiff = null; // disable vardiff
                context.SetDifficulty(nicehashDiff.Value, DifficultyOrigin.Static);
            }

            context.IsSubscribed = true;
            await PublishJobUpdateAsync(connection, true, announceInitialDifficulty: true);
        }
        catch(Exception ex)
        {
            context.IsSubscribed = false;
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { assignmentGate?.Release(); }
    }

    private object CreateWorkerJob(StratumConnection connection, bool cleanJob, HandshakeJob template)
    {
        var context = connection.ContextAs<HandshakeWorkerContext>();
        var job = (HandshakeJob) template.ForWorker(context, () => manager.NextWorkerJobId());

        // update context
        lock(context)
        {
            context.AddJob(job, manager.maxActiveJobs);
            context.LastAssignedTemplateId = template.JobId;
        }

        return job.GetJobParams();
    }

    protected virtual async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<HandshakeWorkerContext>();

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
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "HandshakePool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    protected virtual async Task OnGetTransactionsAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<HandshakeWorkerContext>();

        try
        {
            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");
            
            // check worker state
            context.LastActivity = clock.Now;

            // validate worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.UnauthorizedWorker, "unauthorized worker");
            else if(!context.IsSubscribed)
                throw new StratumException(StratumError.NotSubscribed, "not subscribed");

            var requestParams = request.ParamsAs<string[]>();

            // get transactions
            var transactions = manager.GetTransactions(connection, requestParams);

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [We miss you Oliver <3 We miss you so much <3 Respect the goddamn standards Nicehash :(]
            var response = new JsonRpcResponse<object[]>(transactions, request.Id);

            if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
            {
                response.Extra = new Dictionary<string, object>();
                response.Extra["error"] = null;
            }

            await connection.RespondAsync(response);
        }

        catch(StratumException ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "HandshakePool.OnGetTransactionsAsync", failure: ex);

            throw;
        }
    }

    protected virtual async Task OnNewJobAsync(object jobParams)
    {
        logger.Info(() => $"Broadcasting job {((object[]) jobParams)[0]}");

        await Guard(() => ForEachMinerAssignmentAsync((connection, _) =>
            PublishJobUpdateAsync(connection, true)));
    }

    // Select once under the assignment gate: policy, wire target and retained job share this source.
    private async Task PublishJobUpdateAsync(StratumConnection connection, bool cleanJob, HandshakeJob template = null,
        bool announceInitialDifficulty = false)
    {
        var context = connection.ContextAs<HandshakeWorkerContext>();
        template ??= manager.GetJobForStratum();
        if(context.ApplyPendingDifficultyForJob(template) || announceInitialDifficulty)
            await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });

        await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, CreateWorkerJob(connection, cleanJob, template));
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var multiplier = BitcoinConstants.Pow2x32;
        var result = shares * multiplier / interval;

        if(coin.HashrateMultiplier.HasValue)
            result *= coin.HashrateMultiplier.Value;

        return result;
    }

    protected override bool IsWorkerReadyForSweep(StratumConnection connection) =>
        base.IsWorkerReadyForSweep(connection) && connection.Context.IsSubscribed;

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => coin.ShareMultiplier;

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<BitcoinTemplate>();

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        manager = ctx.Resolve<HandshakeJobManager>(
            new TypedParameter(typeof(IExtraNonceProvider), new BitcoinExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId)));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(()=> OnNewJobAsync(job),
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "HandshakePool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "HandshakePool.SetupJobManager", failure: ex);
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
        return new HandshakeWorkerContext();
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

                case BitcoinStratumMethods.GetTransactions:
                    await OnGetTransactionsAsync(connection, tsRequest, ct);
                    break;

                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "HandshakePool.OnRequestAsync");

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

        var template = manager.GetJobForStratum();
        if(connection.Context.ApplyPendingDifficultyForJob(template))
        {
            var minerJobParams = CreateWorkerJob(connection, false, template);

            await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { connection.Context.Difficulty });
            await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, minerJobParams);
        }
    }

    #endregion // Overrides
}
