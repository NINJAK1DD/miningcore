using Miningcore.Rpc;
using System.Globalization;
using System.Numerics;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Beam.StratumRequests;
using Miningcore.Blockchain.Beam.StratumResponses;
using Miningcore.Blockchain.Beam.Configuration;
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

namespace Miningcore.Blockchain.Beam;

[CoinFamily(CoinFamily.Beam)]
public class BeamPool : PoolBase
{
    public BeamPool(IComponentContext ctx,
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

    protected BeamJobManager manager;
    private BeamPoolConfigExtra extraPoolConfig;
    private BeamCoinTemplate coin;
    
    internal virtual Task<bool> ValidateLoginAddressAsync(string address, CancellationToken ct) =>
        manager.ValidateAddressAsync(address, ct);

    protected override double? GetStaticDiffFromPassparts(string[] parts)
    {
        if(parts == null)
            return null;
        foreach(var part in parts)
        {
            var token = part.AsSpan().Trim();
            if(token.StartsWith("d=", StringComparison.Ordinal) &&
                double.TryParse(token[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return value; // Check the whole number, not just the prefix before an exponent.
        }
        return null;
    }

    private async Task OnLoginAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        // Beam stratum API: https://github.com/BeamMW/beam/wiki/Beam-mining-protocol-API-(Stratum)
        var request = JsonConvert.DeserializeObject<BeamLoginRequest>(JsonConvert.SerializeObject(tsRequest.Value));
        var staticDiff = GetStaticDiffFromPassparts(request.Password?.Split(PasswordControlVarsSeparator));
        if(!await AdmitDifficultyRequestCoreAsync(connection, tsRequest.Value,
            loginRequestsDifficulty: staticDiff.HasValue || WorkerContextBase.IsNicehashAgent(request.UserAgent)))
            return;
        
        if(request.Login == null)
            throw new StratumException(StratumError.MinusOne, "Login failed: missing 'api_key'");
        
        var context = connection.ContextAs<BeamWorkerContext>();
        var workerValue = request?.Login;

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        // assumes that workerName is an address
        if(await ValidateLoginAddressAsync(minerName, ct))
        {
            context.UserAgent = request.UserAgent;
            // Nicehash support
            var nicehashDiff = await GetNicehashStaticMinDiff(context, coin.Name, coin.GetAlgorithmName(), ct);

            // A lower hint can be satisfied by the endpoint's minimum. An impossible
            // minimum cannot: revoke even on re-login and decline before the success ACK.
            static bool ImpossibleMinimum(double? hint) =>
                hint is double value && (!double.IsFinite(value) || value > BeamUtils.MaximumDifficulty);
            if(ImpossibleMinimum(staticDiff) || ImpossibleMinimum(nicehashDiff))
            {
                if(await SetWorkerUnauthorizedAsync(connection, ct))
                {
                    await connection.RespondNativeAsync(new BeamLoginResponse
                    {
                        Code = BeamConstants.BeamRpcLoginFailure, Description = "Difficulty outside Beam protocol range"
                    });
                    logger.Info(() => $"[{connection.ConnectionId}] Login difficulty outside Beam protocol range");
                }
                return;
            }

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
                if(staticDiff.HasValue &&
                   (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                       context.VarDiff == null && staticDiff.Value > context.Difficulty))
                {
                    context.SetDifficulty(BeamUtils.CeilingDifficulty(staticDiff.Value), DifficultyOrigin.Static);
                    context.VarDiff = null; // disable vardiff only after accepting the assignment

                    logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {context.Difficulty}");
                }

                // setup worker context
                context.IsSubscribed = true;

                // response
                var loginResponse = new BeamLoginResponse {
                    Code = BeamConstants.BeamRpcLoginSuccess,
                    Description = "Login successful",
                    Nonceprefix = manager.GetSubscriberData(connection),
                    Forkheight = manager?.Forkheight,
                    Forkheight2 = manager?.Forkheight2
                };

                // respond
                await connection.RespondNativeAsync(loginResponse);

                // A sweep that skips this worker precedes our template snapshot;
                // a later sweep queues behind the login and first job.
                context.AuthorizeIdentity(minerName, workerName);
                var minerJobParams = CreateWorkerJob(connection);
                logger.Info(() => $"Broadcasting job {minerJobParams[0]}");

                // response
                var jobResponse = new BeamJobResponse {
                    Id = (string) minerJobParams[0],
                    Height = (ulong) minerJobParams[1],
                    Difficulty = BeamUtils.PackedDifficulty(connection.Context.Difficulty),
                    Input = (string) minerJobParams[4],
                    Nonceprefix = context.ExtraNonce1
                };

                // respond
                await connection.NotifyAsync(jobResponse);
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
            // response
            var loginFailureResponse = new BeamLoginResponse {
                Code = BeamConstants.BeamRpcLoginFailure,
                Description = "Login failed"
            };
            
            // respond
            await connection.RespondNativeAsync(loginFailureResponse);

            if(TryClaimLoginFailureDisconnect(connection, ct))
            {
                // issue short-time ban if unauthorized to prevent DDos on daemon (validateaddress RPC)
                if(BanClient(connection, loginFailureBanTimeout))
                    logger.Info(() => $"[{connection.ConnectionId}] Banning unauthorized worker (identity withheld) for {loginFailureBanTimeout.TotalSeconds} sec");

                Disconnect(connection);
            }
        }
    }

    private object[] CreateWorkerJob(StratumConnection connection, bool onlyIfDifficultyChanged = false)
    {
        var context = connection.ContextAs<BeamWorkerContext>();
        var template = manager.GetJobForStratum();
        if(!context.ApplyPendingDifficultyForJob(template) && onlyIfDifficultyChanged)
            return null;

        var maxActiveJobs = extraPoolConfig?.MaxActiveJobs ?? 4;
        var job = template.ForWorker(context);

        // update context
        lock(context)
        {
            context.AddJob(job, maxActiveJobs);
        }

        return job.GetJobParamsForStratum();
    }

    protected virtual async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        // Beam stratum API: https://github.com/BeamMW/beam/wiki/Beam-mining-protocol-API-(Stratum)
        var request = JsonConvert.DeserializeObject<BeamSubmitRequest>(JsonConvert.SerializeObject(tsRequest.Value));
        var context = connection.ContextAs<BeamWorkerContext>();
        var responseSequence = connection.ResponseSequence;

        try
        {
            if(string.IsNullOrEmpty(request?.Id))
            {
                await RejectNativeAsync(BeamConstants.BeamRpcInvalidShare, "missing id", StratumError.Other);
                return;
            }

            // check age of submission (aged submissions are usually caused by high server load)
            var requestAge = clock.Now - tsRequest.Timestamp.UtcDateTime;

            if(requestAge > maxShareAge)
            {
                logger.Warn(() => $"[{connection.ConnectionId}] Dropping stale share submission request (server overloaded?)");
                return;
            }

            // check worker state
            context.LastActivity = clock.Now;

            if(!context.IsAuthorized)
            {
                await RejectNativeAsync(BeamConstants.BeamRpcUnauthorizedWorker, "Unauthorized worker, please login first", StratumError.UnauthorizedWorker);
                return;
            }

            if(!context.IsSubscribed)
            {
                await RejectNativeAsync(BeamConstants.BeamRpcNotSubscribed, "Worker not subscribed", StratumError.NotSubscribed);
                return;
            }

            if(string.IsNullOrEmpty(request.Nonce))
            {
                await RejectNativeAsync(BeamConstants.BeamRpcShareBadNonce, "missing nonce", StratumError.Other);
                return;
            }

            if(string.IsNullOrEmpty(request.Output))
            {
                await RejectNativeAsync(BeamConstants.BeamRpcShareBadSolution, "missing output", StratumError.Other);
                return;
            }

            var (share, code) = manager.SubmitShare(connection, request.Id, request.Nonce, request.Output, ct, out var rejection);
            if(code != BeamConstants.BeamRpcShareAccepted)
            {
                var description = code switch
                {
                    BeamConstants.BeamRpcJobNotFound when rejection == StratumError.JobNotFound => "job not found",
                    BeamConstants.BeamRpcInvalidShare => "Invalid Share",
                    BeamConstants.BeamRpcLowDifficultyShare => $"low difficulty share ({share.Difficulty})",
                    BeamConstants.BeamRpcShareBadNonce => $"incorrect size of nonce ({request.Nonce?.Length}), expected: {BeamConstants.NonceSize}",
                    BeamConstants.BeamRpcShareBadSolution => $"incorrect size of solution ({request.Output?.Length}), expected: {BeamConstants.SolutionSize}",
                    BeamConstants.BeamRpcDuplicateShare => "duplicate share",
                    _ => throw new InvalidOperationException("Unexpected Beam share status")
                };
                await RejectNativeAsync(code, description, rejection);
                return;
            }

            var accepted = new BeamSubmitResponse { Id = request.Id, Code = code, Description = "accepted" };
            await PublishShareAndAcknowledgeAsync(share, () => connection.RespondNativeAsync(accepted));

            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, true);
            logger.Info(() => $"[{connection.ConnectionId}] Share accepted: D={Math.Round(share.Difficulty, 3)}");
            if(share.IsBlockCandidate)
                poolStats.LastPoolBlockTime = clock.Now;
            context.Stats.ValidShares++;
            await UpdateVarDiffAsync(connection, false, ct);
        }
        catch(StratumException ex) when(connection.ResponseSequence == responseSequence)
        {
            RecordInvalidShare(ex);
            throw;
        }

        async Task RejectNativeAsync(short code, string description, StratumError error)
        {
            await connection.RespondNativeAsync(new BeamSubmitResponse { Id = request?.Id, Code = code, Description = description });
            RecordInvalidShare(new StratumException(error, description));
        }

        void RecordInvalidShare(StratumException failure)
        {
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, false);
            context.Stats.InvalidShares++;
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "BeamPool.OnSubmitAsync", failure: failure, connectionId: connection.ConnectionId);
            ConsiderBan(connection, context, poolConfig.Banning);
        }
    }

    protected async Task OnNewJobAsync(object[] jobParams)
    {
        logger.Info(() => $"Broadcasting job {jobParams[0]}");

        await Guard(() => ForEachMinerAssignmentAsync(async (connection, ct) =>
        {
            var context = connection.ContextAs<BeamWorkerContext>();
            var minerJobParams = CreateWorkerJob(connection);
            
            // response
            var jobResponse = new BeamJobResponse {
                Id = (string) minerJobParams[0],
                Height = (ulong) minerJobParams[1],
                Difficulty = BeamUtils.PackedDifficulty(context.Difficulty),
                Input = (string) minerJobParams[4],
                Nonceprefix = context.ExtraNonce1
            };
            
            // respond
            await connection.NotifyAsync(jobResponse);
        }));
    }
    
    #region Overrides
    
    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        if(pc.Ports != null)
        {
            foreach(var (port, endpoint) in pc.Ports)
            {
                if(!BeamUtils.IsInRange(endpoint.Difficulty))
                    throw new PoolStartupException($"Beam port {port}: difficulty is outside the packed range", pc.Id);
                if(endpoint.VarDiff is { } vd &&
                    (!BeamUtils.IsInRange(vd.MinDiff) || !BeamUtils.IsInRange(vd.MaxDiff ?? BeamUtils.MaximumDifficulty) ||
                     BeamUtils.CeilingDifficulty(vd.MinDiff) > (vd.MaxDiff ?? BeamUtils.MaximumDifficulty)))
                    throw new PoolStartupException($"Beam port {port}: VarDiff bounds must be in the packed range and contain a representable difficulty", pc.Id);
            }
        }

        coin = pc.Template.As<BeamCoinTemplate>();
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<BeamPoolConfigExtra>();

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        manager = ctx.Resolve<BeamJobManager>(
            new TypedParameter(typeof(IExtraNonceProvider), new BeamExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId)));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            disposables.Add(manager.Jobs
                .Select(job => Observable.FromAsync(() =>
                    Guard(()=> OnNewJobAsync(job),
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamPool.SetupJobManager", failure: ex);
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
    
    protected override async Task OnRequestAsync(StratumConnection connection,
        Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        // Login classifies the native envelope once, using the same fields as assignment.
        if(tsRequest.Value.Method != BeamStratumMethods.Login && !await AdmitDifficultyRequestAsync(connection, tsRequest.Value))
            return;

        var responseSequence = connection.ResponseSequence;
        var request = tsRequest.Value;

        try
        {
            switch(request.Method)
            {
                case BeamStratumMethods.Login:
                    await OnLoginAsync(connection, tsRequest, ct);
                    break;

                case BeamStratumMethods.Submit:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;
                
                default:
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamPool.OnRequestAsync");

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await HandleRequestDenialAsync(connection, responseSequence, request.Id, ex,
                revokeAuthorization: request.Method == BeamStratumMethods.Login, ct: ct);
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

        var context = connection.ContextAs<BeamWorkerContext>();

        var minerJobParams = CreateWorkerJob(connection, onlyIfDifficultyChanged: true);
        if(minerJobParams != null)
        {
            // response
            var jobResponse = new BeamJobResponse {
                Id = (string) minerJobParams[0],
                Height = (ulong) minerJobParams[1],
                Difficulty = BeamUtils.PackedDifficulty(context.Difficulty),
                Input = (string) minerJobParams[4],
                Nonceprefix = context.ExtraNonce1
            };
            
            // respond
            await connection.NotifyAsync(jobResponse);
        }
    }    

    protected override WorkerContextBase CreateWorkerContext()
    {
        return new BeamWorkerContext();
    }
    
    #endregion // Overrides
}
