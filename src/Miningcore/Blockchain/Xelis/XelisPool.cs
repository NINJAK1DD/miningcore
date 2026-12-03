using Miningcore.Rpc;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Xelis;
using Miningcore.Blockchain.Xelis.Configuration;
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

namespace Miningcore.Blockchain.Xelis;

[CoinFamily(CoinFamily.Xelis)]
public class XelisPool : PoolBase
{
    public XelisPool(IComponentContext ctx,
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

    private XelisJobManager manager;
    private XelisPoolConfigExtra extraPoolConfig;
    private XelisCoinTemplate coin;

    protected override bool IsConnectionAdmissionOpen =>
        base.IsConnectionAdmissionOpen && manager is { IsWorkSuspended: false };

    protected override void OnConnect(StratumConnection connection, System.Net.IPEndPoint endpoint)
    {
        // Accept checks admission before registering; close the race if suspension
        // began before registration made this connection visible to the sweep.
        if(!IsConnectionAdmissionOpen) throw new XelisWorkUnavailableException();
        base.OnConnect(connection, endpoint);
    }

    internal void ObserveWorkSuspension()
    {
        var observedManager = manager;
        observedManager.WorkSuspended += DisconnectSuspendedMiners;
        disposables.Add(System.Reactive.Disposables.Disposable.Create(() =>
            observedManager.WorkSuspended -= DisconnectSuspendedMiners));
    }

    private void DisconnectSuspendedMiners()
    {
        // No IP ban: closing sessions lets miners try their configured failover.
        foreach(var connection in connections.Values)
            Guard(() => Disconnect(connection), ex =>
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "XelisPool.SetupJobManager", failure: ex));
    }

    protected virtual async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        if(manager.IsWorkSuspended) { Disconnect(connection); return; }
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<XelisWorkerContext>();
        ct.ThrowIfCancellationRequested();
        if(!CanCompleteWorkerRequest(connection))
            return;
        // Requests are serial per socket. Retained jobs still validate against
        // this subscription's extranonce; a repeat must not renegotiate it.
        if(context.IsSubscribed)
            throw new StratumException(StratumError.Other, "Already subscribed");

        var requestParams = request.ParamsAs<object[]>();

        if(requestParams?.Length < 1)
            throw new StratumException(StratumError.Other, "invalid params");

        context.UserAgent = requestParams.FirstOrDefault()?.ToString().Trim();

        var subscriberData = manager.GetSubscriberData(connection);
        var data = new object[]
        {
            connection.ConnectionId
        }
        .Concat(subscriberData)
        .Concat(new object[]
        {
            manager.poolPublicKey
        })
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
    
    // Xelis sends [address, worker, password]; admission and authorization must inspect the same field.
    protected override int AuthorizationPasswordIndex => 2;

    protected virtual async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        if(manager.IsWorkSuspended) { Disconnect(connection); return; }
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.ContextAs<XelisWorkerContext>();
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
        var workerName = requestParams?.Length > 1 ? requestParams[1] : string.Empty;
        var password = requestParams?.ElementAtOrDefault(AuthorizationPasswordIndex);
        var passParts = password?.Split(PasswordControlVarsSeparator);

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? workerName;

        // assumes that minerName is an address
        minerName = await manager.NormalizeAddressAsync(minerName, ct);
        if(manager.IsWorkSuspended || connection.IsDisconnectRequested) { Disconnect(connection); return; }
        var validAddress = await manager.ValidateAddressAsync(minerName, ct);

        if(manager.IsWorkSuspended || connection.IsDisconnectRequested)
        {
            if(!await SetWorkerUnauthorizedAsync(connection, ct))
                return;
            Disconnect(connection);
            return;
        }

        if(validAddress)
        {
            // extract control vars from password
            var staticDiff = GetStaticDiffFromPassparts(passParts);

            var assignmentGate = await EnterAssignmentAsync(connection, ct);
            try
            {
                assignmentGate.Activate();
                ct.ThrowIfCancellationRequested();
                if(manager.IsWorkSuspended || connection.IsDisconnectRequested)
                    throw new XelisWorkUnavailableException();

                context.AuthorizeIdentity(minerName, workerName);

                var response = new JsonRpcResponse<object>(true, request.Id);

                if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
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

                var minerJobParams = CreateWorkerJob(connection, cleanJob: true);
                if(minerJobParams == null)
                    throw new XelisWorkUnavailableException();

                // send intial update
                await connection.NotifyAsync(XelisStratumMethods.SetDifficulty, new object[] { context.Difficulty });
                await connection.NotifyAsync(XelisStratumMethods.MiningNotify, minerJobParams);

                logger.Info(() => $"[{connection.ConnectionId}] Authorized worker (identity withheld)");
            }
            catch(XelisWorkUnavailableException)
            {
                // Expected retirement can race the last check or assignment
                // creation after authorization succeeded. Close quietly while
                // retaining the same terminal assignment cleanup and gate release.
                Guard(() => context.CloseDifficultyAssignments());
                Guard(() => Disconnect(connection));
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

    private object CreateWorkerJob(StratumConnection connection, bool cleanJob) =>
        PrepareWorkerJob(connection, cleanJob, onlyIfDifficultyChanged: false, out _);

    private object PrepareWorkerJob(StratumConnection connection, bool cleanJob, bool onlyIfDifficultyChanged,
        out bool difficultyChanged)
    {
        difficultyChanged = false;
        var source = manager.GetJobForStratum();
        if(source == null)
        {
            if(manager.IsWorkSuspended) return null;
            throw new InvalidOperationException("No Xelis work is available");
        }
        try
        {
            var context = connection.ContextAs<XelisWorkerContext>();
            source.EnsureActive();
            difficultyChanged = context.ApplyPendingDifficultyForJob(source);
            if(onlyIfDifficultyChanged && !difficultyChanged)
                return null;
            var maxActiveJobs = extraPoolConfig?.MaxActiveJobs ?? 8;
            var job = source.ForWorker(context, () => manager.NextWorkerJobId());

            // update context
            lock(context)
            {
                context.AddJob(job, maxActiveJobs);
            }

            // A VarDiff reissue may be the first assignment for a different
            // work hash, target, algorithm or recovered epoch.
            var jobParams = job.GetJobParams(cleanJob ||
                context.LastAssignedJob is { } previous && !job.HasSameWorkAs(previous));
            context.LastAssignedJob = job;
            return jobParams;
        }
        catch(XelisWorkUnavailableException) { return null; }
    }

    protected virtual async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<XelisWorkerContext>();

        try
        {
            if(manager.IsWorkSuspended) throw new XelisWorkUnavailableException();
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

            // Validate through the manager without casts/coercions that can
            // throw ordinary exceptions for malformed miner-controlled JSON.
            var requestParams = request.Params switch
            {
                Newtonsoft.Json.Linq.JArray values => values.ToObject<object[]>(),
                object[] values => values,
                _ => null,
            };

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

        catch(XelisWorkUnavailableException)
        {
            // Retired assignments, including the recovery tail, never count
            // against the miner's invalid-share ratio or trigger an IP ban.
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, false);
            throw;
        }
        catch(StratumException ex)
        {
            // telemetry
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, false);

            // update client stats
            context.Stats.InvalidShares++;
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "XelisPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    protected virtual async Task OnNewJobAsync(object jobParams)
    {
        logger.Info(() => $"Broadcasting job {((object[]) jobParams)[0]}");

        await Guard(() => ForEachMinerAssignmentAsync((connection, _) =>
            PublishJobUpdateAsync(connection)));
    }

    private async Task PublishJobUpdateAsync(StratumConnection connection, bool onlyIfDifficultyChanged = false)
    {
        var jobParams = PrepareWorkerJob(connection, cleanJob: false, onlyIfDifficultyChanged, out var changed);
        if(jobParams == null)
            return;
        if(changed)
            await connection.NotifyAsync(XelisStratumMethods.SetDifficulty, new object[] { connection.Context.Difficulty });
        await connection.NotifyAsync(XelisStratumMethods.MiningNotify, jobParams);
    }

    public override double HashrateFromShares(double shares, double interval)
    {
        var result = shares / interval;

        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    // During suspension the null job gives an unbounded ceiling; admission is
    // closed and no accepted shares can drive VarDiff until fresh work returns.
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    public override double ShareMultiplier => coin.ShareMultiplier;

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<XelisCoinTemplate>();
        if(coin.ShareMultiplier != 1d)
            throw new PoolStartupException("Xelis requires shareMultiplier=1 for coherent wire targets and accounting", pc.Id);
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<XelisPoolConfigExtra>();

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        var extraNonce1Size = extraPoolConfig?.ExtraNonce1Size ?? 32;

        manager = ctx.Resolve<XelisJobManager>(
            new TypedParameter(typeof(IExtraNonceProvider), new XelisExtraNonceProvider(poolConfig.Id, extraNonce1Size, clusterConfig.InstanceId)));

        manager.Configure(poolConfig, clusterConfig);
        ObserveWorkSuspension();

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(()=> OnNewJobAsync(job),
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "XelisPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "XelisPool.SetupJobManager", failure: ex);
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
        return new XelisWorkerContext();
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
                case XelisStratumMethods.Authorize:
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case XelisStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest, ct);
                    break;

                case XelisStratumMethods.SubmitShare:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case XelisStratumMethods.Pong:
                    var context = connection.ContextAs<XelisWorkerContext>();

                    // recognize activity
                    context.LastActivity = clock.Now;
                    break;

                case XelisStratumMethods.SubmitHashrate:
                    // we do nothing
                    break;

                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "XelisPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await HandleRequestDenialAsync(connection, responseSequence, request.Id, ex,
                revokeAuthorization: request.Method == XelisStratumMethods.Authorize, ct: ct);
        }
    }

    protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken ct)
    {
        await base.OnVarDiffUpdateAsync(connection, newDiff, ct);

        await PublishJobUpdateAsync(connection, onlyIfDifficultyChanged: true);
    }

    #endregion // Overrides
}
