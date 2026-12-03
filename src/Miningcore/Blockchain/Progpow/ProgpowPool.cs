using Miningcore.Rpc;
using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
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
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Progpow;

[CoinFamily(CoinFamily.Progpow)]
public class ProgpowPool : PoolBase
{
    public ProgpowPool(IComponentContext ctx,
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

    private long currentJobId;
    private ProgpowJobManager manager;
    private ProgpowCoinTemplate coin;
    
    private string createEncodeTarget(double difficulty)
    {
        switch(coin.Symbol)
        {
            case "FIRO":
                return ProgpowUtils.FiroEncodeTarget(difficulty);
            
            default:
                return ProgpowUtils.RavencoinEncodeTarget(difficulty);
        }
    }

    protected virtual async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<ProgpowWorkerContext>();
        var requestParams = request.ParamsAs<string[]>();

        var assignmentGate = await EnterAssignmentAsync(connection, ct);
        try
        {
            assignmentGate.Activate();
            ct.ThrowIfCancellationRequested();
            if(connection.IsDisconnectRequested || connection.IsTransportStopping)
                return;

            // A repeated subscription replaces the extranonce of the prior session.
            context.IsSubscribed = false;
            var data = new object[]
            {
                new object[]
                {
                    new object[] { ProgpowStratumMethods.SetDifficulty, connection.ConnectionId },
                    new object[] { ProgpowStratumMethods.MiningNotify, connection.ConnectionId }
                }
            }
            .Concat(manager.GetSubscriberData(connection))
            .ToArray();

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

    protected virtual async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<ProgpowWorkerContext>();
        var requestParams = request.ParamsAs<string[]>();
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
            if(await RejectUnrepresentableLoginDifficultyAsync(connection, request.Id, staticDiff, ct))
                return;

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

                    await connection.NotifyAsync(ProgpowStratumMethods.SetDifficulty, new object[] { createEncodeTarget(context.Difficulty) });
                }

                if(context.IsSubscribed)
                {
                    // A broadcast between subscription and authorization may have skipped this worker.
                    var template = manager.GetJobForStratum();
                    var catchUp = context.LastAssignedTemplate?.JobId != template.JobId;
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

    private object CreateWorkerJob(StratumConnection connection, bool update, ProgpowJob template)
    {
        var context = connection.ContextAs<ProgpowWorkerContext>();
        var job = new ProgpowWorkerJob(NextJobId(), context.ExtraNonce1);

        template.PrepareWorkerJob(job, out var headerHash);
        // This snapshot's ID is pool-local; the worker job carries the wire identity.
        job.Job = (ProgpowJob) job.Job.ForWorker(context, preserveId: true);

        var result = new object[]
        {
             job.Id,
             headerHash,
             job.SeedHash,
             createEncodeTarget(context.Difficulty),
             update || template.RequiresCleanJobsAfter(context.LastAssignedTemplate),
             job.Height,
             job.Bits
        };

        // update context
        lock(context)
        {
            context.AddJob(job, manager.maxActiveJobs);
            context.LastAssignedTemplate = template;
        }

        return result;
    }

    private string NextJobId()
    {
        return Interlocked.Increment(ref currentJobId).ToString(CultureInfo.InvariantCulture);
    }

    protected virtual async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ProgpowWorkerContext>();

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

            // submit
            var share = await manager.SubmitShareAsync(connection, request.Params, ct);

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
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "ProgpowPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    protected virtual async Task OnNewJobAsync(object job)
    {
        logger.Info(() => $"Broadcasting jobs");

        await Guard(() => ForEachMinerAssignmentAsync((connection, _) =>
            PublishJobUpdateAsync(connection, cleanJob: false)));
    }

    // Select once under the assignment gate: policy, wire target and retained job share this source.
    private async Task PublishJobUpdateAsync(StratumConnection connection, bool cleanJob, ProgpowJob template = null,
        bool announceInitialDifficulty = false)
    {
        var context = connection.ContextAs<ProgpowWorkerContext>();
        template ??= manager.GetJobForStratum();
        if(context.ApplyPendingDifficultyForJob(template) || announceInitialDifficulty)
            await connection.NotifyAsync(ProgpowStratumMethods.SetDifficulty, new object[] { createEncodeTarget(context.Difficulty) });

        await connection.NotifyAsync(ProgpowStratumMethods.MiningNotify, CreateWorkerJob(connection, cleanJob, template));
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
    
    private ProgpowJobManager createProgpowExtraNonceProvider()
    {
        switch(coin.Symbol)
        {
            case "FIRO":
                return ctx.Resolve<ProgpowJobManager>(new TypedParameter(typeof(IExtraNonceProvider), new FiroExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId)));
            
            default:
                return ctx.Resolve<ProgpowJobManager>(new TypedParameter(typeof(IExtraNonceProvider), new RavencoinExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId)));
        }
    }

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<ProgpowCoinTemplate>();

        base.Configure(pc, cc);
    }
    
    protected override async Task SetupJobManager(CancellationToken ct)
    {
        manager = createProgpowExtraNonceProvider();

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(() => OnNewJobAsync(job),
                        ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ProgpowPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ProgpowPool.SetupJobManager", failure: ex);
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
        return new ProgpowWorkerContext
        {
            WireTargetMaximumDifficulty = UInt256ShareTarget.MaximumDifficulty(coin.Symbol == "FIRO" ? FiroConstants.Diff1B : RavencoinConstants.Diff1B)
        };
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
                case ProgpowStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest, ct);
                    break;

                case ProgpowStratumMethods.Authorize:
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;
                
                case ProgpowStratumMethods.SubmitShare:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.MiningMultiVersion:
                    // ignored
                    break;
                
                case BitcoinStratumMethods.ExtraNonceSubscribe:
                case BitcoinStratumMethods.GetTransactions:
                case ProgpowStratumMethods.SubmitHashrate:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ProgpowPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
                
                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ProgpowPool.OnRequestAsync");

                    await connection.NotifyAsync(ProgpowStratumMethods.UnknownMethod, request);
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
            // A difficulty change preserves work from the current block.
            var minerJobParams = CreateWorkerJob(connection, false, template);
            await connection.NotifyAsync(ProgpowStratumMethods.SetDifficulty, new object[] { createEncodeTarget(connection.Context.Difficulty) });
            await connection.NotifyAsync(ProgpowStratumMethods.MiningNotify, minerJobParams);
        }
    }

    #endregion // Overrides
}
