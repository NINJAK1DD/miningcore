using Miningcore.Rpc;
using System.Globalization;
using System.Numerics;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Autofac;
using Dapper;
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
using Miningcore.Persistence.Postgres.Repositories;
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
    private readonly object intakeGate = new();
    private long? firstRefusal, lastProbe, lastResume;
    private int probeDelaySeconds = 10, consecutiveProbes;
    private volatile bool intakePaused;
    private string approvedIntakeOrigin;
    internal string ApprovedIntakeOrigin => Volatile.Read(ref approvedIntakeOrigin);
    private bool probing;
    private Type lastProbeFailure;
    private bool HasPayoutWitness => Persistence.Postgres.PgConnectionFactory.ForLocalAccounting(cf)
        is Persistence.Postgres.PgConnectionFactory { RequiresWalletBinding: true };

    private void ReportProbeFailure(Exception failure)
    {
        lock(intakeGate)
        {
            if(lastProbeFailure == failure.GetType()) return;
            lastProbeFailure = failure.GetType();
        }
        var changed = failure is BeamIntakeLedgerChangedException;
        var unbound = ApprovedIntakeOrigin == null && !HasPayoutWitness;
        var message = changed ? "Beam intake reached a different ledger than the one approved at startup. Verify the payout ledger and restart Miningcore." :
            unbound ? "Beam intake could not establish its startup ledger. Verify the original payout database, writer permissions and routing, then restart Miningcore. Intake stays paused." :
            "Beam durable reservation check failed. Verify the original ledger, connectivity and writer permissions. Intake will retry.";
        logger.Warn(message + " Failure category: " + failure.GetType().Name);
        if(!changed && !unbound) return;
        try { messageBus.SendMessage(new AdminNotification("Beam intake paused",message,
            AdminNotificationImportance.FinancialOrSecurity,poolConfig.Id)); }
        catch(Exception) { logger.Warn("Beam intake pause notification unavailable"); }
    }

    internal bool ObserveIntake(bool success,bool ledgerChanged=false)
    {
        lock(intakeGate)
        {
            if(intakePaused) return false; // only a fresh database probe reopens admission
            if(success) { firstRefusal=null; return false; }
            var now=VarDiffTimeProvider.GetTimestamp();
            firstRefusal ??= now;
            if(!ledgerChanged && VarDiffTimeProvider.GetElapsedTime(firstRefusal.Value,now)<TimeSpan.FromSeconds(30)) return false;
            intakePaused=true;
            probeDelaySeconds = lastResume.HasValue && VarDiffTimeProvider.GetElapsedTime(lastResume.Value,now)<TimeSpan.FromMinutes(10)
                ? Math.Min(120, probeDelaySeconds * 2) : 10;
            consecutiveProbes=0;
            lastProbe=now;
            return true;
        }
    }

    internal async Task<bool> IntakeAvailableAsync(CancellationToken ct)
    {
        if(!intakePaused) return true;
        // A successful write proves writability, not that a remote payout writer
        // uses this ledger. A retry may verify an identity, never choose one.
        if(ApprovedIntakeOrigin == null && !HasPayoutWitness) return false;
        lock(intakeGate)
        {
            if(!intakePaused) return true;
            var now=VarDiffTimeProvider.GetTimestamp();
            if(probing || (lastProbe.HasValue && VarDiffTimeProvider.GetElapsedTime(lastProbe.Value,now)<TimeSpan.FromSeconds(probeDelaySeconds)))
                return false;
            lastProbe=now;
            probing=true;
        }
        try
        {
            // Exercise the runtime role, routing and insert/update paths, not just
            // an already-existing gate row. No observer can see the probe share.
            await ProbeReservationAsync(ct);
            lock(intakeGate)
            {
                lastProbeFailure=null;
                if(++consecutiveProbes<3) return false;
                firstRefusal=null; lastResume=VarDiffTimeProvider.GetTimestamp(); intakePaused=false;
            }
            logger.Info("Beam durable intake available; resuming work");
            return true;
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            lock(intakeGate) consecutiveProbes=0;
            ReportProbeFailure(ex);
            return false;
        }
        finally { lock(intakeGate) probing=false; }
    }

    private async Task ProbeReservationAsync(CancellationToken ct)
    {
        var intake=Persistence.Postgres.PgConnectionFactory.ForBeamReservation(Persistence.Postgres.PgConnectionFactory.ForLocalAccounting(cf));
        var origin = await intake.RunTx(async (c,t) =>
        {
            var current=await ShareRecorder.CaptureBeamOriginAsync(intake,ctx.Resolve<IShareRepository>(),c,t,ct);
            ShareRecorder.RequireBeamIntakeOrigin(ApprovedIntakeOrigin,current);
            await Persistence.Postgres.Repositories.BlockRepository.RequireBeamStorageAsync(c,t);
            await c.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO beam_receipt_gate(poolid) VALUES(@Id) ON CONFLICT(poolid) DO NOTHING;
              SAVEPOINT beam_probe; SET LOCAL statement_timeout='5s'; SET LOCAL lock_timeout='5s'", new {poolConfig.Id},t,commandTimeout:5,cancellationToken:ct));
            var blocks=ctx.Resolve<IBlockRepository>();
            var receipt="intake-probe-"+Guid.NewGuid().ToString("N");
            var claim=new Persistence.Model.Block { PoolId=poolConfig.Id, BlockHeight=int.MaxValue, Created=clock.Now,
                Miner="intake-probe", NetworkDifficulty=1, TransactionConfirmationData=BeamDeferredCredit.Encode(1),
                Hash=new string('0',BeamConstants.SolutionSize+BeamConstants.NonceSize) };
            await blocks.FenceBeamJournalAsync(c,t,poolConfig.Id,receipt,"",claim);
            await blocks.SetBeamOutcomePendingAsync(c,t,poolConfig.Id,receipt,true);
            if(!await c.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@Id AND receipt=@receipt AND outcomepending AND accepted IS NULL)",
                new {poolConfig.Id,receipt},t,cancellationToken:ct)))
                throw new InvalidDataException("Beam reservation probe did not create an outcome-pending receipt");
            await c.ExecuteAsync(new CommandDefinition(@"
              UPDATE beam_journal_receipts SET accepted=false WHERE poolid=@Id AND receipt=@receipt;
              DELETE FROM beam_journal_receipts WHERE poolid=@Id AND receipt=@receipt;
              INSERT INTO beam_proof_claims(poolid,proofkey,claimkey) VALUES(@Id,'probe','probe');
              UPDATE beam_proof_claims SET outcomes=1 WHERE poolid=@Id AND proofkey='probe' AND claimkey='probe';
              INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,ipaddress,created,beamproof)
                VALUES(@Id,0,'intake-probe',1,1,'',now(),NULL);
              ROLLBACK TO SAVEPOINT beam_probe; RELEASE SAVEPOINT beam_probe",
            new {poolConfig.Id,receipt},t,commandTimeout:5,cancellationToken:ct));
            return current;
        },ct:ct);
        ShareRecorder.RequireBeamIntakeOrigin(Interlocked.CompareExchange(ref approvedIntakeOrigin,origin,null),origin);
    }

    internal async Task CheckStartupIntakeAsync(CancellationToken ct)
    {
        try { await ProbeReservationAsync(ct); }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            lock(intakeGate) { intakePaused=true; consecutiveProbes=0; lastProbe=VarDiffTimeProvider.GetTimestamp(); }
            ReportProbeFailure(ex);
        }
    }
    
    internal virtual Task<bool?> ValidateLoginAddressAsync(string address, CancellationToken ct) =>
        manager.CheckLoginAddressAsync(address, ct);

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

    protected override Task RespondDifficultyBudgetRefusalAsync(StratumConnection connection, JsonRpcRequest request) =>
        request.Method == BeamStratumMethods.Login
            ? connection.RespondNativeAsync(new BeamLoginResponse { Id = request.Id, Code = BeamConstants.BeamRpcLoginFailure,
                Description = "Too many difficulty requests; retry later" })
            : base.RespondDifficultyBudgetRefusalAsync(connection, request);

    private async Task OnLoginAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        // Beam stratum API: https://github.com/BeamMW/beam/wiki/Beam-mining-protocol-API-(Stratum)
        var request = JsonConvert.DeserializeObject<BeamLoginRequest>(JsonConvert.SerializeObject(tsRequest.Value));
        if(string.IsNullOrWhiteSpace(request.Login))
        {
            if(await SetWorkerUnauthorizedAsync(connection,ct))
                await connection.RespondNativeAsync(new BeamLoginResponse { Id=tsRequest.Value.Id,
                    Code=BeamConstants.BeamRpcLoginFailure,Description="Login failed: missing 'api_key'" });
            return;
        }
        var staticDiff = GetStaticDiffFromPassparts(request.Password?.Split(PasswordControlVarsSeparator));
        if(!await AdmitDifficultyRequestCoreAsync(connection, tsRequest.Value,
            loginRequestsDifficulty: staticDiff.HasValue || WorkerContextBase.IsNicehashAgent(request.UserAgent)))
            return;
        
        var context = connection.ContextAs<BeamWorkerContext>();
        var workerValue = request?.Login;
        if(!await IntakeAvailableAsync(ct))
        {
            await connection.RespondNativeAsync(new BeamLoginResponse { Id=tsRequest.Value.Id,
                Code=BeamConstants.BeamRpcLoginFailure,Description="Durable intake paused; use backup pool" });
            Disconnect(connection);
            return;
        }
        if(!manager.HasUsableWork)
        {
            if(await SetWorkerUnauthorizedAsync(connection, ct))
                await connection.RespondNativeAsync(new BeamLoginResponse { Id = tsRequest.Value.Id,
                    Code = BeamConstants.BeamRpcLoginFailure, Description = "No current daemon work; retry login" });
            return;
        }

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        // assumes that workerName is an address
        var valid = await ValidateLoginAddressAsync(minerName, ct);
        if(valid == null)
        {
            if(await SetWorkerUnauthorizedAsync(connection, ct))
                await connection.RespondNativeAsync(new BeamLoginResponse { Id = tsRequest.Value.Id,
                    Code = BeamConstants.BeamRpcLoginFailure, Description = "Address validator unavailable; retry login" });
            return;
        }
        if(valid.Value)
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
                        Id = tsRequest.Value.Id, Code = BeamConstants.BeamRpcLoginFailure, Description = "Difficulty outside Beam protocol range"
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

                var prefix = manager.GetSubscriberData(connection);
                if(prefix == null)
                {
                    context.IsAuthorized = context.IsSubscribed = false;
                    await connection.RespondNativeAsync(new BeamLoginResponse { Id = tsRequest.Value.Id,
                        Code = BeamConstants.BeamRpcLoginFailure, Description = "No current daemon work; retry login" });
                    return;
                }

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
                    Id = tsRequest.Value.Id,
                    Code = BeamConstants.BeamRpcLoginSuccess,
                    Description = "Login successful",
                    Nonceprefix = prefix,
                    Forkheight = manager?.Forkheight,
                    Forkheight2 = manager?.Forkheight2
                };

                // respond
                await connection.RespondNativeAsync(loginResponse);

                // A sweep that skips this worker precedes our template snapshot;
                // a later sweep queues behind the login and first job.
                context.AuthorizeIdentity(minerName, workerName);
                var jobResponse = CreateWorkerJob(connection);
                if(jobResponse == null)
                {
                    // Login was acknowledged, but the upstream session retired before
                    // its first job. Do not send a second reply or leave a ready worker.
                    context.IsAuthorized = context.IsSubscribed = false;
                    Disconnect(connection);
                    return;
                }
                logger.Info(() => $"Broadcasting job {jobResponse.Id}");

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
                Id = tsRequest.Value.Id,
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

    private BeamJobResponse CreateWorkerJob(StratumConnection connection, bool onlyIfDifficultyChanged = false)
    {
        if(intakePaused || connection.IsBufferedDisconnectPending) return null;
        var context = connection.ContextAs<BeamWorkerContext>();
        var template = manager.GetJobForStratum();
        if(template == null) return null;
        var prefix = template.DaemonSession?.WorkerPrefix(context.ExtraNonce1) ?? context.ExtraNonce1;
        if(context.AnnouncedPrefix != null && context.AnnouncedPrefix != prefix)
        {
            // Some miners read nonceprefix only at login. Reconnect instead of
            // silently assigning them work outside their advertised search space.
            connection.DisconnectAfterBufferedFrames();
            return null;
        }
        if(!context.ApplyPendingDifficultyForJob(template) && onlyIfDifficultyChanged)
            return null;

        var maxActiveJobs = extraPoolConfig?.MaxActiveJobs ?? 4;
        var job = template.ForWorker(context, prefix, () => manager.NextWorkerJobId("D"));

        // update context
        lock(context)
        {
            context.AddJob(job, maxActiveJobs);
        }

        return new BeamJobResponse {
            Id = job.JobId, Height = job.BlockTemplate.Height, Input = job.BlockTemplate.Input,
            Difficulty = BeamUtils.PackedDifficulty(context.Difficulty),
            Nonceprefix = prefix
        };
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

            var (share, code, rejection) = await manager.SubmitShareAsync(connection, request.Id, request.Nonce, request.Output, ct,
                ApprovedIntakeOrigin);
            if(code == BeamProofHistory.CandidateCapacityRejected)
            {
                await connection.RespondNativeAsync(new BeamSubmitResponse { Id = request.Id, Code = BeamConstants.BeamRpcCapacityRejected,
                    Description = "candidate overflow capacity reached for this height; wait for fresh work" });
                return; // Local capacity refusal: no credit, retarget or ban.
            }
            if(code == BeamConstants.BeamRpcCapacityRejected)
            {
                await connection.RespondNativeAsync(new BeamSubmitResponse { Id = request.Id, Code = code,
                    Description = "ordinary share capacity reached; job remains active for block solutions" });
                if(context.TrySampleCapacity(share.BlockHeight))
                    await UpdateVarDiffAsync(connection, false, ct);
                return;
            }
            if(code == BeamConstants.BeamRpcExpired)
            {
                if(share.BlockOnly)
                    await PublishShareAndAcknowledgeAsync(share, () => connection.RespondNativeAsync(new BeamSubmitResponse {
                        Id = request.Id, Code = code, Description = "late block outcome unknown; proof retained, do not resubmit" }),
                        publishShare: false);
                else
                    await connection.RespondNativeAsync(new BeamSubmitResponse { Id = request.Id, Code = code, Description = "work expired" });
                return; // Pool-side retirement must not count toward miner bans.
            }
            if(code != BeamConstants.BeamRpcShareAccepted)
            {
                var description = code switch
                {
                    BeamConstants.BeamRpcJobNotFound when rejection == StratumError.JobNotFound => "job not found",
                    BeamConstants.BeamRpcInvalidShare => "Invalid Share",
                    BeamConstants.BeamRpcLowDifficultyShare => $"low difficulty share ({share.Difficulty})",
                    BeamConstants.BeamRpcShareBadNonce => "invalid nonce encoding or outside assigned nonce range",
                    BeamConstants.BeamRpcShareBadSolution => $"incorrect size of solution ({request.Output?.Length}), expected: {BeamConstants.SolutionSize}",
                    BeamConstants.BeamRpcDuplicateShare => "duplicate share",
                    _ => throw new InvalidOperationException("Unexpected Beam share status")
                };
                await RejectNativeAsync(code, description, rejection);
                return;
            }

            var accepted = new BeamSubmitResponse { Id = request.Id, Code = code, Description = "accepted" };
            if(!share.BlockOnly && !share.BeamReceiptPublished)
            {
                share.BeamOriginReceipt = true; // never forward ordinary credit over an unacknowledged PUB relay
                messageBus.SendMessage(share);
                try
                {
                    if(!share.HasPersistenceAdmission) throw new BeamAdmissionRefusedException();
                    await share.PersistenceAdmission;
                }
                catch(BeamAdmissionRefusedException)
                {
                    Interlocked.Exchange(ref share.ReleaseUnadmittedBeamProof, null)?.Invoke();
                    throw;
                }
            }
            ObserveIntake(true);
            await PublishShareAndAcknowledgeAsync(share, () => connection.RespondNativeAsync(accepted),
                publishShare: false);

            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, true);
            logger.Info(() => $"[{connection.ConnectionId}] Share accepted: D={Math.Round(share.Difficulty, 3)}");
            if(share.IsBlockCandidate && share.BlockType != BeamConstants.UncertainBlockType)
                poolStats.LastPoolBlockTime = clock.Now;
            context.Stats.ValidShares++;
            await UpdateVarDiffAsync(connection, false, ct);
        }
        catch(BeamAdmissionRefusedException ex) when(connection.ResponseSequence == responseSequence)
        {
            if(ObserveIntake(false,ex.LedgerChanged))
            {
                logger.Warn("Beam durable intake paused; disconnecting miners for failover");
                try { messageBus.SendMessage(new AdminNotification("Beam intake paused",
                    "Durable share admission failed. Check the original database identity, connectivity and capacity; miners may fail over.",
                    AdminNotificationImportance.FinancialOrSecurity,poolConfig.Id)); }
                catch(Exception) { logger.Warn("Beam intake pause notification unavailable"); }
                foreach(var miner in connections.Values) Disconnect(miner);
                return;
            }
            await connection.RespondNativeAsync(new BeamSubmitResponse { Id = request?.Id,
                Code = BeamConstants.BeamRpcCapacityRejected, Description = "durable intake unavailable; retry while job remains active" });
        }
        catch(Exception ex) when(connection.ResponseSequence == responseSequence &&
            ex is TransactionCommitOutcomeUncertainException or TransactionCommittedCleanupException)
        {
            logger.Warn("Beam credit commit was not acknowledged cleanly; reconcile the payout database before replay");
            await connection.RespondNativeAsync(new BeamSubmitResponse { Id=request?.Id, Code=BeamConstants.BeamRpcExpired,
                Description="credit outcome uncertain; do not resubmit" });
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
        if(!await IntakeAvailableAsync(CancellationToken.None)) return;
        logger.Info(() => $"Broadcasting job {jobParams[0]}");

        await Guard(() => ForEachMinerAssignmentAsync(async (connection, ct) =>
        {
            var job = CreateWorkerJob(connection);
            if(job != null)
                await connection.NotifyAsync(job);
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
            await CheckStartupIntakeAsync(ct);
            // A paused pool may have no miners left to trigger the next probe.
            disposables.Add(Observable.Interval(TimeSpan.FromSeconds(10))
                .SelectMany(_ => Observable.FromAsync(IntakeAvailableAsync))
                .Subscribe(_ => { }, ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug,
                    "BeamPool.SetupJobManager",failure:ex)));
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
        if(connection.IsBufferedDisconnectPending && tsRequest.Value.Method != BeamStratumMethods.Submit)
            return;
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

        var jobResponse = CreateWorkerJob(connection, onlyIfDifficultyChanged: true);
        if(jobResponse != null)
            await connection.NotifyAsync(jobResponse);
    }    

    protected override void OnConnect(StratumConnection connection, System.Net.IPEndPoint ipEndPoint)
    {
        connection.TrackBufferedDisconnect = true;
        base.OnConnect(connection, ipEndPoint);
    }

    protected override WorkerContextBase CreateWorkerContext()
    {
        return new BeamWorkerContext();
    }
    
    #endregion // Overrides
}
