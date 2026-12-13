using Miningcore.Rpc;
using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Zano.StratumRequests;
using Miningcore.Blockchain.Zano.StratumResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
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

namespace Miningcore.Blockchain.Zano;

[CoinFamily(CoinFamily.Zano)]
public class ZanoPool : PoolBase
{
    public ZanoPool(IComponentContext ctx,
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

    private ZanoJobManager manager;
    private string minerAlgo;
    private ZanoCoinTemplate coin;

    #region // Protocol V2 handlers - https://github.com/nicehash/Specifications/blob/master/EthereumStratum_NiceHash_v1.0.0.txt

    private async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ZanoWorkerContext>();

        if(request.Id == null)
            throw new StratumException(StratumError.Other, "missing request id");

        var requestParams = request.ParamsAs<string[]>();

        if(requestParams == null || requestParams.Length < 2 || requestParams.Any(string.IsNullOrEmpty))
            throw new StratumException(StratumError.MinusOne, "invalid request");

        if(context.ProtocolVersion == 1)
            throw new StratumException(StratumError.MinusOne, "protocol mismatch");
        await RunAssignmentAsync(connection, () => CommitSubscriptionAsync(connection, context, request, requestParams), ct);
    }

    private async Task CommitSubscriptionAsync(StratumConnection connection, ZanoWorkerContext context, JsonRpcRequest request, string[] requestParams)
    {
        if(!CanCompleteWorkerRequest(connection))
            return;
        var agent = context.IsSubscribed ? context.UserAgent : requestParams[0].Trim();

        var data = new object[]
        {
            new object[]
            {
                ZanoStratumMethods.MiningNotify,
                connection.ConnectionId,
                requestParams[1]
            },
            "0000000000000000"
        }
        .ToArray();

        // Nicehash's stupid validator insists on "error" property present
        // in successful responses which is a violation of the JSON-RPC spec
        var response = new JsonRpcResponse<object[]>(data, request.Id);

        if(WorkerContextBase.IsNicehashAgent(agent) || poolConfig.EnableAsicBoost == true)
        {
            response.Extra = new Dictionary<string, object>();
            response.Extra["error"] = null;
        }

        await connection.RespondAsync(response);

        context.UserAgent = agent;
        context.ProtocolVersion = 2;
        context.IsSubscribed = true;
    }

    private async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ZanoWorkerContext>();

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var requestParams = request.ParamsAs<string[]>();
        var workerValue = requestParams?.Length > 0 ? requestParams[0] : "0";
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        // extract worker/miner
        var workerParts = workerValue?.Split('.');
        var miner = workerParts?.FirstOrDefault()?.Trim() ?? string.Empty;
        var worker = workerParts?.Length > 1 ? workerParts[1].Trim() : "0";

        var addressToValidate = miner;

        // extract paymentid
        var index = miner.IndexOf('#');
        if(index != -1)
        {
            var paymentId = miner[(index + 1)..].Trim();

            // validate
            if(!string.IsNullOrEmpty(paymentId) && paymentId.Length != ZanoConstants.PaymentIdHexLength)
                throw new StratumException(StratumError.MinusOne, "invalid payment id");

            // re-append to address
            addressToValidate = miner[..index].Trim();
            miner = addressToValidate + PayoutConstants.PayoutInfoSeperator + paymentId;
        }

        // validate login
        var result = manager.ValidateAddress(addressToValidate);

        if(result)
        {
            // extract control vars from password
            var staticDiff = GetStaticDiffFromPassparts(passParts);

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

                    logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {staticDiff.Value}");
                }

                // Let newer templates queue behind the complete authorization batch.
                context.AuthorizeIdentity(miner, worker);
                var job = CreateWorkerJob(connection) ?? throw new InvalidOperationException("No job available for login");
                await RespondAuthorizationAsync(connection, request.Id, true);

                await connection.NotifyAsync(ZanoStratumMethods.SetDifficulty, new object[] { context.Difficulty });
                await connection.NotifyAsync(ZanoStratumMethods.MiningNotify, job);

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
            await RespondAuthorizationAsync(connection, request.Id, false);
            if(TryClaimLoginFailureDisconnect(connection, ct))
            {
                if(BanClient(connection, loginFailureBanTimeout))
                    logger.Info(() => $"[{connection.ConnectionId}] Banning unauthorized worker (identity withheld) for {loginFailureBanTimeout.TotalSeconds} sec");

                Disconnect(connection);
            }
        }
    }

    private Task RespondAuthorizationAsync(StratumConnection connection, object requestId, bool authorized)
    {
        var response = new JsonRpcResponse<object>(authorized, requestId);
        if(connection.Context.IsNicehash || poolConfig.EnableAsicBoost == true)
        {
            response.Extra = new Dictionary<string, object> { ["error"] = null };
        }
        return connection.RespondAsync(response);
    }

    private async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ZanoWorkerContext>();

        try
        {
            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            // validate worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.MinusOne, "unauthorized");

            // check age of submission (aged submissions are usually caused by high server load)
            var requestAge = clock.Now - tsRequest.Timestamp.UtcDateTime;

            if(requestAge > maxShareAge)
            {
                logger.Warn(() => $"[{connection.ConnectionId}] Dropping stale share submission request (server overloaded?)");
                return;
            }

            var requestParams = request.ParamsAs<string[]>();

            if(requestParams == null || requestParams.Length < 3 || requestParams.Any(string.IsNullOrEmpty))
                throw new StratumException(StratumError.MinusOne, "invalid request");

            // recognize activity
            context.LastActivity = clock.Now;

            ZanoWorkerJob job;

            lock(context)
            {
                var jobId = requestParams[1];

                if((job = context.GetJob(jobId)) == null)
                    throw new StratumException(StratumError.MinusOne, "invalid jobid");
            }

            var submitRequest = new ZanoSubmitShareRequest
            {
                JobId = requestParams[1].StripHexPrefix(),
                Nonce = requestParams[2].StripHexPrefix(),
                Hash = requestParams[4].StripHexPrefix()
            };

            // submit
            var share = await manager.SubmitShareAsync(connection, submitRequest, job, ct);

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [Respect the goddamn standards Nicehack :(]
            var response = new JsonRpcResponse<object>(new ZanoResponseBase(), request.Id);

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
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "ZanoPool.OnSubmitAsync", failure: ex, connectionId: connection.ConnectionId);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    #endregion // Protocol V2 handlers

    #region // Protocol V1 handlers - https://github.com/sammy007/open-ethereum-pool/blob/master/docs/STRATUM.md

    private async Task OnLoginAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ZanoWorkerContext>();

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var loginRequest = request.ParamsAs<ZanoLoginRequest>();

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
            if(!string.IsNullOrEmpty(paymentId) && paymentId.Length != ZanoConstants.PaymentIdHexLength)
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

                    logger.Info(() => $"[{connection.ConnectionId}] Static difficulty set to {staticDiff.Value}");
                }

                // Nicehash's stupid validator insists on "error" property present
                // in successful responses which is a violation of the JSON-RPC spec
                // [Respect the goddamn standards Nicehack :(]
                context.ProtocolVersion = 1;
                context.IsSubscribed = true;
                context.AuthorizeIdentity(miner, worker);
                var response = new JsonRpcResponse<object>(true, request.Id);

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

    private async Task OnSubmitLoginAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ZanoWorkerContext>();

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var requestParams = request.ParamsAs<string[]>();

        if(requestParams == null || requestParams.Length < 2 || requestParams.Any(string.IsNullOrEmpty))
            throw new StratumException(StratumError.MinusOne, "invalid request");

        // extract worker/miner/paymentid
        var workerValue = requestParams?.Length > 0 ? requestParams[0] : null;
        
        if(string.IsNullOrEmpty(workerValue))
            throw new StratumException(StratumError.MinusOne, "missing login");

        var split = workerValue.Split('.');
        var miner = split[0].Trim();
        var worker = split.Length > 1 ? split[1].Trim() : null;
        var agent = requestParams.Length > 2 ? requestParams[2].Trim() : null;
        var staticDiff = GetStaticDiffFromPassparts(requestParams[1].Split(PasswordControlVarsSeparator));
        if(!await AdmitDifficultyRequestCoreAsync(connection, request,
            loginRequestsDifficulty: staticDiff.HasValue || WorkerContextBase.IsNicehashAgent(agent)))
            return;

        var addressToValidate = miner;

        // extract paymentid
        var index = miner.IndexOf('#');
        if(index != -1)
        {
            var paymentId = miner[(index + 1)..].Trim();

            // validate
            if(!string.IsNullOrEmpty(paymentId) && paymentId.Length != ZanoConstants.PaymentIdHexLength)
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

                    logger.Info(() => $"[{connection.ConnectionId}] Static difficulty set to {staticDiff.Value}");
                }

                // Nicehash's stupid validator insists on "error" property present
                // in successful responses which is a violation of the JSON-RPC spec
                // [Respect the goddamn standards Nicehack :(]
                context.ProtocolVersion = 1;
                context.IsSubscribed = true;
                context.AuthorizeIdentity(miner, worker);
                var response = new JsonRpcResponse<object>(true, request.Id);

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
            var context = connection.ContextAs<ZanoWorkerContext>();

            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            // authorized worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.MinusOne, "unauthorized");

            issuingWork = true;
            var job = CreateWorkerJob(connection, out var changedDifficulty);
            if(changedDifficulty && context.ProtocolVersion == 2)
                await connection.NotifyAsync(ZanoStratumMethods.SetDifficulty, new object[] { context.Difficulty });

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [Respect the goddamn standards Nicehack :(]
            var response = new JsonRpcResponse<object[]>(job, request.Id);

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

    private async Task OnSubmitWorkAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.ContextAs<ZanoWorkerContext>();

        try
        {
            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            // validate worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.MinusOne, "unauthorized");

            // check age of submission (aged submissions are usually caused by high server load)
            var requestAge = clock.Now - tsRequest.Timestamp.UtcDateTime;

            if(requestAge > maxShareAge)
            {
                logger.Warn(() => $"[{connection.ConnectionId}] Dropping stale share submission request (server overloaded?)");
                return;
            }

            var requestParams = request.ParamsAs<string[]>();

            if(requestParams == null || requestParams.Length < 3 || requestParams.Any(string.IsNullOrEmpty))
                throw new StratumException(StratumError.MinusOne, "invalid request");

            // recognize activity
            context.LastActivity = clock.Now;

            ZanoWorkerJob job;

            lock(context)
            {
                var jobId = requestParams[1];

                if((job = context.GetJob(jobId)) == null)
                    throw new StratumException(StratumError.MinusOne, "invalid jobid");
            }

            var submitRequest = new ZanoSubmitShareRequest
            {
                JobId = requestParams[1].StripHexPrefix(),
                Nonce = requestParams[0].StripHexPrefix(),
                Hash = requestParams[2].StripHexPrefix()
            };

            // dupe check
            if(!job.Submissions.TryAdd(submitRequest.Nonce, true))
                throw new StratumException(StratumError.MinusOne, "duplicate share");

            // submit
            var share = await manager.SubmitShareAsync(connection, submitRequest, job, ct);

            // Nicehash's stupid validator insists on "error" property present
            // in successful responses which is a violation of the JSON-RPC spec
            // [Respect the goddamn standards Nicehack :(]
            var response = new JsonRpcResponse<object>(new ZanoResponseBase(), request.Id);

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
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "ZanoPool.OnSubmitWorkAsync", failure: ex);

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    #endregion // Protocol V1 handlers

    private object[] CreateWorkerJob(StratumConnection connection) => CreateWorkerJob(connection, out _);

    private object[] CreateWorkerJob(StratumConnection connection, out bool changedDifficulty)
    {
        changedDifficulty = connection.Context.ApplyPendingDifficulty();
        return CreateWorkerJobForCurrentAssignment(connection);
    }

    // The caller owns the assignment gate and has already applied its deferred
    // assignment once. Template updates cannot silently apply another retarget.
    private object[] CreateWorkerJobForCurrentAssignment(StratumConnection connection)
    {
        var context = connection.ContextAs<ZanoWorkerContext>();
        WarnAboveCandidateTarget(connection);
        var job = manager.PrepareWorkerJob(context.Difficulty);

        logger.Debug(() => $"JobId: {job.Id} - Target: {job.Target} - Height: {job.Height} - SeedHash: {job.SeedHash}");

        // should never happen
        if(string.IsNullOrEmpty(job.Id) || string.IsNullOrEmpty(job.Target))
            return null;

        var result = new object[]
        {
            job.Id,
            job.SeedHash,
            job.Target,
            job.Height
        };

        // update context
        lock(context)
        {
            context.AddJob(job, 4);
        }

        return result;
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
            var context = connection.ContextAs<ZanoWorkerContext>();

            var job = CreateWorkerJob(connection, out var changedDifficulty);

            switch(context.ProtocolVersion)
            {
                case 1:
                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [Respect the goddamn standards Nicehack :(]
                    var response = new JsonRpcResponse<object[]>(job);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        response.Extra = new Dictionary<string, object>();
                        response.Extra["error"] = null;
                    }

                    // notify
                    await connection.PushV1WorkAsync(response);
                    break;

                case 2:
                    // varDiff: if the client has a pending difficulty change, apply it now
                    if(changedDifficulty)
                        await connection.NotifyAsync(ZanoStratumMethods.SetDifficulty, new object[] { context.Difficulty });

                    // notify
                    await connection.NotifyAsync(ZanoStratumMethods.MiningNotify, job);
                    break;
            }
        }));
    }

    #region Overrides

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Cryptonote.CryptonoteDifficulty.ValidateFullTargetPool(pc);
        coin = pc.Template.As<ZanoCoinTemplate>();
        if(coin.ShareMultiplier != 1d)
            throw new PoolStartupException("Zano requires shareMultiplier=1 for coherent wire targets and accounting", pc.Id);

        base.Configure(pc, cc);
    }

    protected override async Task SetupJobManager(CancellationToken ct)
    {
        manager = ctx.Resolve<ZanoJobManager>();
        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        if(poolConfig.EnableInternalStratum == true)
        {
            minerAlgo = GetMinerAlgo();

            disposables.Add(manager.Blocks
                .Select(_ => Observable.FromAsync(() =>
                    Guard(OnNewJobAsync,
                        ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ZanoPool.SetupJobManager", failure: ex))))
                .Concat()
                .Subscribe(_ => { }, ex =>
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ZanoPool.SetupJobManager", failure: ex);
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
            case CryptonightHashType.ProgPowZ:
                return "cn/wow"; // wownero specific change to include algo in job to miner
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
        return new ZanoWorkerContext();
    }

    protected void EnsureProtocolVersion(ZanoWorkerContext context, int version)
    {
        if(context.ProtocolVersion != version)
            throw new StratumException(StratumError.MinusOne, $"protocol mismatch");
    }

    protected override async Task OnRequestAsync(StratumConnection connection,
        Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        if(tsRequest.Value.Method is not (ZanoStratumMethods.Login or ZanoStratumMethods.SubmitLogin) &&
            !await AdmitDifficultyRequestAsync(connection, tsRequest.Value))
            return;

        var responseSequence = connection.ResponseSequence;
        var request = tsRequest.Value;
        var context = connection.ContextAs<ZanoWorkerContext>();
        var loginAttempt = false;

        try
        {
            switch(request.Method)
            {
                // V2/Nicehash Stratum Methods
                case ZanoStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.Authorize:
                    EnsureProtocolVersion(context, 2);
                    loginAttempt = true;
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.SubmitShare:
                    EnsureProtocolVersion(context, 2);

                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.ExtraNonceSubscribe:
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

                case ZanoStratumMethods.Login:
                    if(context.ProtocolVersion == 2)
                        throw new StratumException(StratumError.MinusOne, "protocol mismatch");
                    loginAttempt = true;
                    await OnLoginAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.SubmitLogin:
                    if(context.ProtocolVersion == 2)
                        throw new StratumException(StratumError.MinusOne, "protocol mismatch");
                    loginAttempt = true;
                    await OnSubmitLoginAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.GetWork:
                case ZanoStratumMethods.GetJob:
                    EnsureProtocolVersion(context, 1);

                    await OnGetJobAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.Submit:
                    EnsureProtocolVersion(context, 2);

                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.SubmitWork:
                    EnsureProtocolVersion(context, 1);

                    await OnSubmitWorkAsync(connection, tsRequest, ct);
                    break;

                case ZanoStratumMethods.KeepAlive:
                    // recognize activity
                    context.LastActivity = clock.Now;
                    
                    // For some reasons, we would never send a reply here :/
                    // But the official XMRig documentation is explicit, we should reply: https://xmrig.com/docs/extensions/keepalive
                    // XMRig is such a gift, i wish more mining pool operators were like them and valued open-source, the same way the XMRig devs do

                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [Respect the goddamn standards Nicehack :(]
                    var responseKeepAlive = new JsonRpcResponse<object>(new ZanoKeepAliveResponse(), request.Id);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        responseKeepAlive.Extra = new Dictionary<string, object>();
                        responseKeepAlive.Extra["error"] = null;
                    }

                    await connection.RespondAsync(responseKeepAlive);
                    break;

                case ZanoStratumMethods.SubmitHashrate:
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
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ZanoPool.OnRequestAsync");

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

        if(coin.HashrateMultiplier.HasValue)
            result *= coin.HashrateMultiplier.Value;

        return result;
    }

    protected override bool UsesCandidateDifficultyPolicy => true;
    protected override double CandidateAssignmentLimit => manager?.CandidateDifficultyLimit ?? double.MaxValue;

    protected override bool IsDifficultyLogin(string method) =>
        base.IsDifficultyLogin(method) || method == ZanoStratumMethods.SubmitLogin;

    public override double ShareMultiplier => coin.ShareMultiplier;

    protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken ct)
    {
        await base.OnVarDiffUpdateAsync(connection, newDiff, ct);

        if(connection.Context.ApplyPendingDifficulty())
        {
            var context = connection.ContextAs<ZanoWorkerContext>();

            var job = CreateWorkerJobForCurrentAssignment(connection);

            switch(context.ProtocolVersion)
            {
                case 1:
                    // Nicehash's stupid validator insists on "error" property present
                    // in successful responses which is a violation of the JSON-RPC spec
                    // [Respect the goddamn standards Nicehack :(]
                    var response = new JsonRpcResponse<object[]>(job);

                    if(context.IsNicehash || poolConfig.EnableAsicBoost == true)
                    {
                        response.Extra = new Dictionary<string, object>();
                        response.Extra["error"] = null;
                    }

                    // re-send job
                    await connection.PushV1WorkAsync(response);
                    break;

                case 2:
                    await connection.NotifyAsync(ZanoStratumMethods.SetDifficulty, new object[] { context.Difficulty });

                    // re-send job
                    await connection.NotifyAsync(ZanoStratumMethods.MiningNotify, job);
                    break;
            }
        }
    }

    #endregion // Overrides
}
