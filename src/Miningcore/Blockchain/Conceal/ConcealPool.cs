using Miningcore.Rpc;
using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Conceal.StratumRequests;
using Miningcore.Blockchain.Conceal.StratumResponses;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Time;
using Newtonsoft.Json;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Conceal;

[CoinFamily(CoinFamily.Conceal)]
public class ConcealPool : PoolBase
{
    public ConcealPool(IComponentContext ctx,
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

    private ConcealJobManager manager;
    private string minerAlgo;

    private async Task OnLoginAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ConcealWorkerContext>();

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var loginRequest = request.ParamsAs<ConcealLoginRequest>();

        if(string.IsNullOrEmpty(loginRequest?.Login))
            throw new StratumException(StratumError.MinusOne, "missing login");

        var agent = loginRequest.UserAgent?.Trim();
        var staticDiff = GetStaticDiffFromPassparts(loginRequest.Password?.Split(PasswordControlVarsSeparator));
        if(!await AdmitDifficultyRequestCoreAsync(connection, request,
            loginRequestsDifficulty: staticDiff.HasValue || WorkerContextBase.IsNicehashAgent(agent)))
            return;

        // extract worker/miner/paymentid
        var split = loginRequest.Login.Split('.');
        var miner = split[0].Trim();
        var worker = split.Length > 1 ? split[1].Trim() : null;

        var addressToValidate = miner;

        // extract paymentid
        var index = miner.IndexOf('#');
        if(index != -1)
        {
            var paymentId = miner[(index + 1)..].Trim();

            // validate
            if(!string.IsNullOrEmpty(paymentId) && paymentId.Length != ConcealConstants.PaymentIdHexLength)
                throw new StratumException(StratumError.MinusOne, "invalid payment id");

            // re-append to address
            addressToValidate = miner[..index].Trim();
            miner = addressToValidate + PayoutConstants.PayoutInfoSeperator + paymentId;
        }

        // validate login
        var result = manager.ValidateAddress(addressToValidate);

        if(result)
        {
            context.UserAgent = agent;

            // Nicehash support
            var nicehashDiff = await GetNicehashStaticMinDiff(context, manager.Coin.Name, manager.Coin.GetAlgorithmName(), ct);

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

            var assignmentGate = await EnterAssignmentAsync(connection, ct);
            try
            {
                assignmentGate.Activate();
                ct.ThrowIfCancellationRequested();
                if(connection.IsDisconnectRequested)
                    return;

                // Static diff
                if(staticDiff.HasValue && Cryptonote.CryptonoteDifficulty.TryApplyStaticHint(context, staticDiff.Value, logger))
                {

                    logger.Info(() => $"[{connection.ConnectionId}] Static difficulty set to {context.Difficulty}");
                }

                // Advertise readiness before selecting the template. A concurrent
                // sweep then waits for the login response under the same gate.
                context.IsSubscribed = true;
                context.AuthorizeIdentity(miner, worker);
                var loginResponse = new ConcealLoginResponse
                {
                    Id = connection.ConnectionId,
                    Job = CreateWorkerJob(connection) ?? throw new InvalidOperationException("No job available for login")
                };

                // Nicehash's stupid validator insists on "error" property present
                // in successful responses which is a violation of the JSON-RPC spec
                // [Respect the goddamn standards Nicehack :(]
                var response = new JsonRpcResponse<object>(loginResponse, request.Id);

                if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                {
                    response.Extra = new Dictionary<string, object>();
                    response.Extra["error"] = null;
                }

                await connection.RespondAsync(response);

                // log association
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
            context.IsSubscribed = false;
            await connection.RespondErrorAsync(StratumError.MinusOne, "invalid login", request.Id);

            if(TryClaimLoginFailureDisconnect(connection, ct))
            {
                if(BanClient(connection, loginFailureBanTimeout))
                    logger.Info(() => $"[{connection.ConnectionId}] Banning unauthorized worker (identity withheld) for {loginFailureBanTimeout.TotalSeconds} sec");

                Disconnect(connection);
            }
        }
    }

    private async Task OnGetJobAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var issuingWork = false;
        var assignmentGate = await EnterAssignmentAsync(connection, ct);
        try
        {
            assignmentGate.Activate();
            ct.ThrowIfCancellationRequested();
            var request = tsRequest.Value;
            var context = connection.ContextAs<ConcealWorkerContext>();

            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            var getJobRequest = request.ParamsAs<ConcealGetJobRequest>();

            // validate worker
            if(connection.ConnectionId != getJobRequest?.WorkerId || !context.IsAuthorized)
                throw new StratumException(StratumError.MinusOne, "unauthorized");

            issuingWork = true;
            var job = CreateWorkerJob(connection);
            if(job == null)
            {
                await connection.RespondErrorAsync(StratumError.MinusOne, "work temporarily unavailable", request.Id);
                return;
            }

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [Respect the goddamn standards Nicehack :(]
            var response = new JsonRpcResponse<object>(job, request.Id);

            if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
            {
                response.Extra = new Dictionary<string, object>();
                response.Extra["error"] = null;
            }

            // respond
            await connection.RespondAsync(response);
        }
        catch(Exception ex) when(issuingWork || ex is not StratumException)
        {
            FailAssignmentPublication(connection, ex, ct);
            throw;
        }
        finally { assignmentGate.Release(); }
    }

    private ConcealJobParams CreateWorkerJob(StratumConnection connection)
    {
        var source = manager.GetJobForStratum();
        if(source == null)
            return null;
        connection.Context.ApplyPendingDifficultyForJob(source);
        return PrepareWorkerJob(connection, source);
    }

    private ConcealJobParams PrepareWorkerJob(StratumConnection connection, ConcealJob source)
    {
        var context = connection.ContextAs<ConcealWorkerContext>();
        var job = new ConcealWorkerJob(NextJobId(), context.Difficulty);

        source.PrepareWorkerJob(job, out var blob, out var target);

        if(string.IsNullOrEmpty(blob) || string.IsNullOrEmpty(target))
            throw new InvalidOperationException("Failed to prepare Conceal work");

        var result = new ConcealJobParams
        {
            JobId = job.Id,
            Blob = blob,
            Target = target,
            Height = job.Height
        };

        if(!string.IsNullOrEmpty(minerAlgo))
            result.Algorithm = minerAlgo;

        // update context
        lock(context)
        {
            context.AddJob(job, 4);
        }

        return result;
    }

    private async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ConcealWorkerContext>();

        try
        {
            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            // authorized worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.MinusOne, "unauthorized");

            // check age of submission (aged submissions are usually caused by high server load)
            var requestAge = clock.Now - tsRequest.Timestamp.UtcDateTime;

            if(requestAge > maxShareAge)
            {
                logger.Warn(() => $"[{connection.ConnectionId}] Dropping stale share submission request (server overloaded?)");
                return;
            }

            // check request
            var submitRequest = request.ParamsAs<ConcealSubmitShareRequest>();

            // validate worker
            if(connection.ConnectionId != submitRequest?.WorkerId)
                throw new StratumException(StratumError.MinusOne, "cheater");

            // recognize activity
            context.LastActivity = clock.Now;

            ConcealWorkerJob job;

            lock(context)
            {
                var jobId = submitRequest?.JobId;

                if((job = context.GetJob(jobId)) == null)
                    throw new StratumException(StratumError.MinusOne, "invalid jobid");
            }

            // submit
            var share = await manager.SubmitShareAsync(connection, submitRequest, job, ct);

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [Respect the goddamn standards Nicehack :(]
            var response = new JsonRpcResponse<object>(new ConcealResponseBase(), request.Id);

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
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "ConcealPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    private string NextJobId()
    {
        return Interlocked.Increment(ref currentJobId).ToString(CultureInfo.InvariantCulture);
    }

    private async Task OnNewJobAsync()
    {
        logger.Info(() => "Broadcasting jobs");

        await Guard(() => ForEachMinerAssignmentAsync(async (connection, ct) =>
        {
            // send job
            var job = CreateWorkerJob(connection);
            if(job != null)
                await connection.NotifyAsync(ConcealStratumMethods.JobNotify, job);
        }));
    }

    #region Overrides

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        manager = ctx.Resolve<ConcealJobManager>();
        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            minerAlgo = GetMinerAlgo();

            disposables.Add(manager.Blocks
                .Select(_ => Observable.FromAsync(() =>
                    Guard(OnNewJobAsync,
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ConcealPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ConcealPool.SetupJobManager", failure: ex);
                }));

            // start with initial blocktemplate
            await manager.Blocks.Take(1).ToTask(ct);
        }

        else
        {
            // keep updating NetworkStats
            disposables.Add(manager.Blocks.Subscribe());
        }
    }

    private string GetMinerAlgo()
    {
        switch(manager.Coin.Hash)
        {
            case CryptonightHashType.CryptonightCCX:
                return $"cn-ccx";
            
            case CryptonightHashType.CryptonightGPU:
                return $"cn-gpu";
        }

        return null;
    }

    protected override async Task InitStatsAsync(CancellationToken ct)
    {
        await base.InitStatsAsync(ct);

        blockchainStats = manager.BlockchainStats;
    }

    protected override WorkerContextBase CreateWorkerContext()
    {
        return new ConcealWorkerContext();
    }

    protected override async Task OnRequestAsync(StratumConnection connection,
        Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        if(tsRequest.Value.Method != ConcealStratumMethods.Login && !await AdmitDifficultyRequestAsync(connection, tsRequest.Value))
            return;

        var responseSequence = connection.ResponseSequence;
        var request = tsRequest.Value;
        var context = connection.ContextAs<ConcealWorkerContext>();

        try
        {
            switch(request.Method)
            {
                case ConcealStratumMethods.Login:
                    await OnLoginAsync(connection, tsRequest, ct);
                    break;

                case ConcealStratumMethods.GetJob:
                    await OnGetJobAsync(connection, tsRequest, ct);
                    break;

                case ConcealStratumMethods.Submit:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case ConcealStratumMethods.KeepAlive:
                    // recognize activity
                    context.LastActivity = clock.Now;

                    // For some reasons, we would never send a reply here :/
                    // But the official XMRig documentation is explicit, we should reply: https://xmrig.com/docs/extensions/keepalive
                    // XMRig is such a gift, i wish more mining pool operators value open-source, the same way the XMRig devs do

                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [Respect the goddamn standards Nicehack :(]
                    var response = new JsonRpcResponse<object>(new ConcealKeepAliveResponse(), request.Id);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        response.Extra = new Dictionary<string, object>();
                        response.Extra["error"] = null;
                    }

                    await connection.RespondAsync(response);
                    break;

                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ConcealPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await HandleRequestDenialAsync(connection, responseSequence, request.Id, ex,
                revokeAuthorization: request.Method == ConcealStratumMethods.Login, ct: ct);
        }
    }

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Cryptonote.CryptonoteDifficulty.ValidateShortTargetPool(pc);
        base.Configure(pc, cc);
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var result = shares / interval;
        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => 1;

    private protected override async Task RetargetWorkerAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        var source = manager.GetJobForStratum();
        if(TryRetargetForJob(connection, source, idle, ct))
            await connection.NotifyAsync(ConcealStratumMethods.JobNotify, PrepareWorkerJob(connection, source));
    }

    #endregion // Overrides
}
