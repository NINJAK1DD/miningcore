using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Autofac;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Zano.Configuration;
using Miningcore.Blockchain.Zano.DaemonRequests;
using Miningcore.Blockchain.Zano.DaemonResponses;
using Miningcore.Blockchain.Zano.StratumRequests;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Native;
using Miningcore.Notifications.Messages;
using Miningcore.Rpc;
using Miningcore.Stratum;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Zano;

public class ZanoJobManager : JobManagerBase<ZanoJob>
{
    public ZanoJobManager(
        IComponentContext ctx,
        IMasterClock clock,
        IMessageBus messageBus) :
        base(ctx, messageBus)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(messageBus);

        this.clock = clock;
    }

    private byte[] instanceId;
    // The local nonce registry cannot follow a restart or another manager.
    // Ask the daemon to commit a fresh domain in the coinbase, not the PoW
    // nonce field. Never patch the actual template returned for submission.
    private static string NewDomain() => "mc-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private string workDomain = NewDomain();
    private bool workWithdrawn;
    internal static readonly TimeSpan CandidateStageTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RefreshRpcTimeout = TimeSpan.FromSeconds(5);
    private static readonly Prometheus.Counter reservationFailures = Prometheus.Metrics.CreateCounter(
        "miningcore_zano_candidate_reservation_failures_total", "Unconfirmed Zano finder reservations", "pool");
    internal static double ReservationFailures(string poolId) => reservationFailures.WithLabels(poolId).Value;
    private static readonly Prometheus.Gauge issuedAt = Prometheus.Metrics.CreateGauge(
        "miningcore_zano_template_issued_seconds", "Current Zano work Unix timestamp, zero when withdrawn", "pool");
    private static readonly Prometheus.Gauge accepted = Prometheus.Metrics.CreateGauge(
        "miningcore_zano_template_nonces", "Accepted nonces on current work at last template poll", "pool");

    private void ObserveTemplate(bool changed)
    {
        try
        {
            var job = Volatile.Read(ref currentJob);
            if(changed)
                issuedAt.WithLabels(poolConfig.Id).Set(job == null ? 0 : DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            accepted.WithLabels(poolConfig.Id).Set(job?.AcceptedNonces.Count ?? 0);
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, LogLevel.Debug, "ZanoJobManager.ObserveTemplate", failure: ex);
        }
    }
    private DaemonEndpointConfig[] daemonEndpoints;
    private RpcClient rpc;
    private RpcClient walletRpc;
    private readonly IMasterClock clock;
    private ZanoNetworkType networkType;
    private ZanoPoolConfigExtra extraPoolConfig;
    private DaemonEndpointConfig[] walletDaemonEndpoints;
    private ZanoCoinTemplate coin;

    protected async Task<bool> UpdateJob(CancellationToken ct, string via = null, string json = null)
    {
        try
        {
            var response = await GetBlockTemplateAsync(ct, json);

            // Unavailable/undecodable replies cannot vouch for the current tip.
            if(response.Error != null)
                throw new InvalidDataException("Unable to verify Zano daemon template");

            var blockTemplate = response.Response;
            var job = GetJobForStratum();
            var parent = blockTemplate?.PreviousBlockhash;
            var newHash = parent.ToLowerInvariant();
            var isNew = job == null;

            if(isNew)
            {
                job = await BuildVerifiedJobAsync(blockTemplate, newHash, ct);
                // A -> B -> A (or withdrawal followed by recovery) must not
                // recreate an old header with a fresh accepted-nonce set.
                workDomain = NewDomain();
                messageBus.NotifyChainHeight(poolConfig.Id, blockTemplate.Height, poolConfig.Template);

                if(via != null)
                    logger.Info(() => $"Detected new block {blockTemplate.Height} [{via}]");
                else
                    logger.Info(() => $"Detected new block {blockTemplate.Height}");

                Volatile.Write(ref currentJob, job);
                workWithdrawn = false;

                // update stats
                BlockchainStats.LastNetworkBlockTime = clock.Now;
                BlockchainStats.BlockHeight = job.BlockTemplate.Height;
                BlockchainStats.NetworkDifficulty = job.BlockTemplate.Difficulty;
                BlockchainStats.NextNetworkTarget = "";
                BlockchainStats.NextNetworkBits = "";
            }

            else
            {
                // A stale or inconsistent RPC parent must not conceal a
                // transition. Verify even unchanged polls, retaining the
                // original nonce owner rather than issuing another job.
                VerifyUnchangedTemplate(blockTemplate, job);
                if(via != null)
                    logger.Debug(() => $"Template update {blockTemplate.Height} [{via}]");
                else
                    logger.Debug(() => $"Template update {blockTemplate.Height}");
            }

            ObserveTemplate(isNew);
            return isNew;
        }

        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {
            // ignored
        }

        catch(Exception ex)
        {
            Volatile.Write(ref currentJob, null);
            if(!workWithdrawn)
            {
                workWithdrawn = true;
                ObserveTemplate(true);
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Fatal, "ZanoJobManager.UpdateJob", failure: ex);
                try
                {
                    messageBus.SendMessage(new AdminNotification("Zano work withdrawn",
                        $"Pool {poolConfig.Id}: work paused. Check daemon parent, template and extra_text commitment (#334)."));
                }
                catch(Exception notification)
                {
                    // A broken alert sink must not terminate the recovery poll.
                    RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "ZanoJobManager.WithdrawalAlert", failure: notification);
                }
            }
        }

        return false;
    }

    internal virtual void VerifyUnchangedTemplate(GetBlockTemplateResponse template, ZanoJob current)
    {
        // This blob will never be issued. Verify its native tip and seed, but
        // reserve the two mining-header commitment hashes for new assignments.
        if(!string.Equals(template.SeedHash, current.BlockTemplate.SeedHash, StringComparison.OrdinalIgnoreCase) ||
            !ZanonoteBindings.VerifyTemplate(Convert.FromHexString(template.Blob),
                Convert.FromHexString(current.PrevHash), template.Height))
            throw new InvalidDataException("Inconsistent Zano refresh template");
    }

    internal virtual async Task<ZanoJob> BuildVerifiedJobAsync(GetBlockTemplateResponse template, string parent, CancellationToken ct)
    {
        var cache = await coin.ProgpowHasher.GetCacheAsync(logger, checked((int) template.Height), ct);
        var job = new ZanoJob(template, instanceId, coin, poolConfig, clusterConfig, parent, cache);
        VerifyWorkDomain(job);
        return job;
    }

    internal void VerifyWorkDomain(ZanoJob job) => job.ValidateWorkDomain(Encoding.ASCII.GetBytes(workDomain));

    internal async Task<RpcResponse<GetBlockTemplateResponse>> GetBlockTemplateAsync(CancellationToken ct, string json = null)
    {
        // Bound both RPCs together, independently of native cache generation.
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(ct);
        refresh.CancelAfter(RefreshRpcTimeout);
        var reply = string.IsNullOrEmpty(json)
            ? await FetchBlockTemplateAsync(refresh.Token)
            : GetBlockTemplateFromJson(json);
        if(reply.Error != null)
            return reply;

        var template = reply.Response;
        ZanoJob.ValidateMetadata(template);
        // Refreshes are serialized. Stop issuing obsolete work as soon as the
        // tip changes, even if the height-zero lookup is slow or unavailable.
        var issued = Volatile.Read(ref currentJob);
        if(issued != null && (issued.BlockTemplate.Height != template.Height ||
            !string.Equals(issued.PrevHash, template.PreviousBlockhash, StringComparison.OrdinalIgnoreCase) ||
            issued.BlockTemplate.Difficulty != template.Difficulty))
        {
            Volatile.Write(ref currentJob, null);
            ObserveTemplate(true);
        }

        await ZanoDeployment.VerifyChainAsync(poolConfig, rpc, logger, refresh.Token);
        refresh.Token.ThrowIfCancellationRequested();
        return reply;
    }

    internal virtual Task<RpcResponse<GetBlockTemplateResponse>> FetchBlockTemplateAsync(CancellationToken ct)
    {
        var request = new GetBlockTemplateRequest
        {
            WalletAddress = poolConfig.Address,
            ExtraData = workDomain,
            ReserveSize = ZanoConstants.ReserveSize
        };

        return rpc.ExecuteAsync<GetBlockTemplateResponse>(logger, ZanoCommands.GetBlockTemplate, ct, request);
    }

    private RpcResponse<GetBlockTemplateResponse> GetBlockTemplateFromJson(string json)
    {
        var result = JsonConvert.DeserializeObject<JsonRpcResponse>(json);

        return new RpcResponse<GetBlockTemplateResponse>(result.ResultAs<GetBlockTemplateResponse>());
    }

    private async Task ShowDaemonSyncProgressAsync(CancellationToken ct)
    {
        var response = await rpc.ExecuteAsync<GetInfoResponse>(logger, ZanoCommands.GetInfo, ct);
        var info = response.Response;

        if(info != null)
        {
            var lowestHeight = info.Height;

            var totalBlocks = info.TargetHeight;
            var percent = (double) lowestHeight / totalBlocks * 100;

            logger.Info(() => $"Daemon has downloaded {percent:0.00}% of blockchain from {info.OutgoingConnectionsCount} peers");
        }
    }

    private async Task UpdateNetworkStatsAsync(CancellationToken ct)
    {
        try
        {
            var response = await rpc.ExecuteAsync(logger, ZanoCommands.GetInfo, ct);

            if(response.Error != null)
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "ZanoJobManager.UpdateNetworkStatsAsync", code: response.Error?.Code);

            if(response.Response != null)
            {
                var info = response.Response.ToObject<GetInfoResponse>();

                BlockchainStats.NetworkHashrate = (double) info.Difficulty / coin.DifficultyTarget;
                BlockchainStats.ConnectedPeers = info.OutgoingConnectionsCount + info.IncomingConnectionsCount;
            }
        }

        catch(Exception e)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoJobManager.UpdateNetworkStatsAsync", failure: e);
        }
    }

    internal enum Submission { Accepted, Rejected, Unknown }

    internal static Submission Outcome(RpcResponse<SubmitResponse> response) => response switch
    {
        { Error: null, Response.Status: "OK" } => Submission.Accepted,
        // Zano core_rpc_server_error_codes.h: wrong blob / block not accepted.
        // In particular, "added as alternative" is NOT a definitive rejection.
        { Error.Code: -6 or -7, Response: null } => Submission.Rejected,
        _ => Submission.Unknown
    };

    internal static bool TryReadProof(Persistence.Model.Block row, out ulong nonce)
    {
        nonce = 0;
        return row.TransactionConfirmationData?.Split(':') is ["zano-v1", var header, var value, var hash] &&
            ProofHex.IsExact(header, 64) && ProofHex.IsExact(hash, 64) && hash == row.Hash &&
            ProofHex.IsExact(value, 16) && ulong.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out nonce);
    }

    private async Task<Submission> SubmitBlockAsync(string blobHex)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CandidateStageTimeout);
            // This template was chain-verified before publication and the finder
            // is durably reserved. Spend the entire send budget on the one
            // submitblock attempt. Settlement independently verifies genesis.
            return Outcome(await rpc.ExecuteAsync<SubmitResponse>(logger, ZanoCommands.SubmitBlock,
                timeout.Token, new[] { blobHex }));
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "ZanoJobManager.SubmitBlockAsync", failure: ex);
            return Submission.Unknown;
        }
    }

    public override ZanoJob GetJobForStratum() => Volatile.Read(ref currentJob);

    #region API-Surface

    public IObservable<Unit> Blocks { get; private set; }

    public ZanoCoinTemplate Coin => coin;

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);

        logger = LogUtil.GetPoolScopedLogger(typeof(JobManagerBase<ZanoJob>), pc);
        poolConfig = pc;
        clusterConfig = cc;
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<ZanoPoolConfigExtra>();
        coin = pc.Template.As<ZanoCoinTemplate>();

        // extract standard daemon endpoints
        daemonEndpoints = pc.Daemons
            .Where(x => string.IsNullOrEmpty(x.Category))
            .Select(x =>
            {
                if(string.IsNullOrEmpty(x.HttpPath))
                    x.HttpPath = ZanoConstants.DaemonRpcLocation;

                return x;
            })
            .ToArray();

        if(cc.PaymentProcessing?.Enabled == true && pc.PaymentProcessing?.Enabled == true)
        {
            // extract wallet daemon endpoints
            walletDaemonEndpoints = pc.Daemons
                .Where(x => x.Category?.ToLower() == ZanoConstants.WalletDaemonCategory)
                .Select(x =>
                {
                    if(string.IsNullOrEmpty(x.HttpPath))
                        x.HttpPath = ZanoConstants.DaemonRpcLocation;

                    return x;
                })
                .ToArray();

            if(walletDaemonEndpoints.Length == 0)
                throw new TrustedPoolStartupException("Wallet-RPC daemon is not configured (Daemon configuration for monero-pools require an additional entry of category \'wallet' pointing to the wallet daemon)", pc.Id);
        }

        ConfigureDaemons();
    }

    public bool ValidateAddress(string address) =>
        ValidateDestination(address);

    internal bool ValidateDestination(string destination) =>
        ZanoAddress.Destination(coin, networkType, destination, poolConfig.Address) != ZanoAddressKind.Invalid;

    internal void ValidateRewardRecipients()
    {
        foreach(var recipient in poolConfig.RewardRecipients ?? [])
            if(!ValidateDestination(recipient.Address))
                throw new TrustedPoolStartupException("Unsupported Zano reward destination; see docs/zano-solo.md (#334)", poolConfig.Id);
    }

    public BlockchainStats BlockchainStats { get; } = new();

    public async ValueTask<Share> SubmitShareAsync(StratumConnection worker,
        ZanoSubmitShareRequest request, ZanoWorkerJob workerJob, CancellationToken ct)
    {
        Contract.RequiresNonNull(worker);
        Contract.RequiresNonNull(request);

        var context = worker.ContextAs<ZanoWorkerContext>();

        var job = workerJob.DifficultyTemplate as ZanoJob;
        if(job == null || !ReferenceEquals(job, Volatile.Read(ref currentJob)) || workerJob.Height != job.Height)
            throw new StratumException(StratumError.JobNotFound, "block expired");

        if(!ReferenceEquals(context.GetJob(workerJob.Id), workerJob))
            throw new StratumException(StratumError.JobNotFound, "invalid jobid");
        if(!ProofHex.IsExact(request.Nonce, 16) ||
            !ulong.TryParse(request.Nonce, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var nonce))
            throw new StratumException(StratumError.MinusOne, "malformed nonce");
        if(job.AcceptedNonces.ContainsKey(nonce))
            throw new StratumException(StratumError.MinusOne, "duplicate share");

        // validate & process
        var (share, blobHex) = job.ProcessShare(logger, request.Nonce, workerJob.ExtraNonce, worker);
        if(!job.AcceptedNonces.TryAdd(nonce, 0))
            throw new StratumException(StratumError.MinusOne, "duplicate share");

        // enrich share with common data
        share.PoolId = poolConfig.Id;
        share.IpAddress = worker.RemoteEndpoint.Address.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Source = clusterConfig.ClusterName;
        share.NetworkDifficulty = job.BlockTemplate.Difficulty;
        share.Created = clock.Now;

        // if block candidate, submit & check if accepted by network
        if(share.IsBlockCandidate)
        {
            // Commit the finder and proof BEFORE the RPC. The ordinary share is
            // still published once; it must never insert another block row.
            share.TransactionConfirmationData = $"zano-v1:{workerJob.Id.StripHexPrefix()}:{nonce:x16}:{share.BlockHash}";
            Payments.OrdinaryRewardPolicy.StampCandidate(poolConfig, share);
            // From TryAdd onward the manager owns the proof. Keep both stages
            // awaited by the dispatch drain, independent of the peer's token.
            Persistence.Model.Block reservation;
            try
            {
                using var timeout = new CancellationTokenSource(CandidateStageTimeout);
                reservation = await ctx.Resolve<IBlockCandidateRecorder>().ReserveZanoCandidateAsync(share, timeout.Token)
                    ?? throw new InvalidDataException("Missing Zano reservation");
            }
            catch(Exception ex)
            {
                RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "ZanoJobManager.ReserveCandidate", failure: ex);
                try
                {
                    reservationFailures.WithLabels(poolConfig.Id).Inc();
                }
                catch(Exception metric)
                {
                    RpcConsumerDiagnostics.Write(logger, LogLevel.Debug, "ZanoJobManager.ReservationMetric", failure: metric);
                }
                try
                {
                    messageBus.SendMessage(new AdminNotification("Zano candidate not submitted",
                        $"Pool {poolConfig.Id}: reservation not confirmed at height {share.BlockHeight}. " +
                        "Check PostgreSQL and pending claims. Do not retry the proof."));
                }
                catch(Exception notification)
                {
                    RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "ZanoJobManager.ReservationAlert", failure: notification);
                }
                throw;
            }
            share.BlockRecordEmitted = true;

            var outcome = await SubmitBlockAsync(blobHex);
            if(outcome == Submission.Accepted)
            {
                logger.Info(() => $"Daemon accepted block {share.BlockHeight} [{share.BlockHash[..6]}] (miner identity withheld)");
                // Neither a refresh observer nor an alert subscriber owns the
                // already reserved proof. Try each independently before ack.
                NotifyCandidateSafely(OnBlockFound);
                NotifyCandidateSafely(() => messageBus.NotifyBlockFound(poolConfig.Id, reservation, poolConfig.Template));
            }
            else
            {
                // Even a negative reply must not erase the reservation. Only a
                // mature canonical header settles or orphans this finder claim.
                share.IsBlockCandidate = outcome != Submission.Rejected;
                var reason = outcome == Submission.Unknown ? "unconfirmed" : "rejected";
                logger.Warn(() => $"Zano block {share.BlockHeight} submission {reason}; retained for reconciliation");
                NotifyCandidateSafely(() => messageBus.SendMessage(new AdminNotification("Zano candidate awaiting reconciliation",
                    $"Pool {poolConfig.Id}: block {share.BlockHeight} submission {reason}. Check canonical history; do not resubmit.",
                    AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id)));
            }
        }

        return share;
    }

    private void NotifyCandidateSafely(Action notify)
    {
        try { notify(); }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "ZanoJobManager.CandidateNotification", failure: ex);
        }
    }

    #endregion // API-Surface

    private static JToken GetFrameAsJToken(byte[] frame)
    {
        var text = Encoding.UTF8.GetString(frame);

        // find end of message type indicator
        var index = text.IndexOf(":");

        if (index == -1)
            return null;

        var json = text.Substring(index + 1);

        return JToken.Parse(json);
    }

    #region Overrides

    protected override void ConfigureDaemons()
    {
        var jsonSerializerSettings = ctx.Resolve<JsonSerializerSettings>();

        rpc = new RpcClient(daemonEndpoints.First(), jsonSerializerSettings, messageBus, poolConfig.Id);

        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
        {
            // also setup wallet daemon
            walletRpc = new RpcClient(walletDaemonEndpoints.First(), jsonSerializerSettings, messageBus, poolConfig.Id);
        }
    }

    protected override async Task<bool> AreDaemonsHealthyAsync(CancellationToken ct)
    {
        // test daemons
        var response = await rpc.ExecuteAsync<GetInfoResponse>(logger, ZanoCommands.GetInfo, ct);

        if(response.Error != null)
            return false;

        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
        {
            // test wallet daemons
            var responses2 = await walletRpc.ExecuteAsync<object>(logger, ZanoWalletCommands.GetAddress, ct);

            return responses2.Error == null;
        }

        return true;
    }

    protected override async Task<bool> AreDaemonsConnectedAsync(CancellationToken ct)
    {
        var response = await rpc.ExecuteAsync<GetInfoResponse>(logger, ZanoCommands.GetInfo, ct);

        return response.Error == null && response.Response != null &&
            (response.Response.OutgoingConnectionsCount + response.Response.IncomingConnectionsCount) > 0;
    }

    protected override async Task EnsureDaemonsSynchedAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        var syncPendingNotificationShown = false;

        do
        {
            var request = new GetBlockTemplateRequest
            {
                WalletAddress = poolConfig.Address,
                ReserveSize = ZanoConstants.ReserveSize
            };

            var response = await rpc.ExecuteAsync<GetBlockTemplateResponse>(logger,
                ZanoCommands.GetBlockTemplate, ct, request);

            var isSynched = response.Error is not {Code: -9};

            if(isSynched)
            {
                logger.Info(() => "All daemons synched with blockchain");
                break;
            }

            if(!syncPendingNotificationShown)
            {
                logger.Info(() => "Daemon is still syncing with network. Manager will be started once synced.");
                syncPendingNotificationShown = true;
            }

            await ShowDaemonSyncProgressAsync(ct);
        } while(await timer.WaitForNextTickAsync(ct));
    }

    internal void VerifyStartupFee(JToken info)
    {
        var fee = ZanoDeployment.WalletTerms(poolConfig).MaxFee.Value;
        try
        {
            ZanoDeployment.VerifyNetworkFee(poolConfig, info, fee);
        }
        catch(PoolStartupException)
        {
            // Do not commission a ledger whose bound terms cannot be paid.
            logger.Error(() => "Zano startup held: verify daemon minimum_fee and bound maxFee");
            try
            {
                messageBus.SendMessage(new AdminNotification("Zano startup held",
                    $"Pool {poolConfig.Id}: check minimum_fee and maxFee. Preserve and reconcile existing terms."));
            }
            catch(Exception notification)
            {
                RpcConsumerDiagnostics.Write(logger, LogLevel.Error, "ZanoJobManager.StartupFeeAlert", failure: notification);
            }
            throw;
        }
    }

    protected override async Task PostStartInitAsync(CancellationToken ct)
    {
        SetInstanceId();

        // coin config
        var coin = poolConfig.Template.As<ZanoCoinTemplate>();
        var infoResponse = await rpc.ExecuteAsync(logger, ZanoCommands.GetInfo, ct);

        if(infoResponse.Error != null)
            throw new PoolStartupException($"Init RPC failed: {infoResponse.Error.Message} (Code {infoResponse.Error.Code})", poolConfig.Id);

        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
        {
            var addressResponse = await walletRpc.ExecuteAsync<GetAddressResponse>(logger, ZanoWalletCommands.GetAddress, ct);

            // ensure pool owns wallet
            if(clusterConfig.PaymentProcessing?.Enabled == true && addressResponse.Response?.Address != poolConfig.Address)
                throw new TrustedPoolStartupException("Wallet daemon does not own the configured pool address", poolConfig.Id);
        }

        VerifyStartupFee(infoResponse.Response);
        networkType = await ZanoDeployment.VerifyChainAsync(poolConfig, rpc, logger, ct, infoResponse.Response);

        // address validation
        if(ZanoAddress.Classify(coin, networkType, poolConfig.Address) != ZanoAddressKind.Standard)
            throw new TrustedPoolStartupException("Zano requires a classic standard pool address (#334)", poolConfig.Id);
        ValidateRewardRecipients();

        // update stats
        BlockchainStats.RewardType = "POW";
        BlockchainStats.NetworkType = networkType.ToString();

        await UpdateNetworkStatsAsync(ct);

        // Periodically update network stats
        Observable.Interval(TimeSpan.FromMinutes(1))
            .Select(via => Observable.FromAsync(() =>
                Guard(()=> UpdateNetworkStatsAsync(ct),
                    ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoJobManager.PostStartInitAsync", failure: ex))))
            .Concat()
            .Subscribe();

        if(poolConfig.EnableInternalStratum == true)
        {
            // make sure we have a current light cache
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

            do
            {
                var blockTemplate = await GetBlockTemplateAsync(ct);

                if(blockTemplate?.Response != null)
                {
                    logger.Info(() => "Loading current light cache ...");

                    var template = blockTemplate.Response;
                    try
                    {
                        ZanoJob.ValidateMetadata(template);
                        await BuildVerifiedJobAsync(template, template.PreviousBlockhash, ct);
                    }
                    catch(InvalidDataException ex)
                    {
                        throw new TrustedPoolStartupException(
                            "Zano requires a valid daemon template committing to extra_text (#334). See docs/zano-solo.md.",
                            poolConfig.Id, ex);
                    }

                    logger.Info(() => "Loaded current light cache");
                    break;
                }

                logger.Info(() => "Waiting for first valid block template");
            } while(await timer.WaitForNextTickAsync(ct));
        }

        SetupJobUpdates(ct);
    }

    private void SetInstanceId()
    {
        instanceId = new byte[ZanoConstants.InstanceIdSize];

        using(var rng = RandomNumberGenerator.Create())
        {
            rng.GetNonZeroBytes(instanceId);
        }

        if(clusterConfig.InstanceId.HasValue)
            instanceId[0] = clusterConfig.InstanceId.Value;
    }

    private static string NotificationKey(ZeroMQ.ZMessage message)
    {
        // A multipart publisher repeats the topic in frame zero. Ignore an
        // optional sequence frame; the payload, not the topic, identifies work.
        using(message)
        {
            if(message.Count == 0)
                return null;
            var payload = message[message.Count > 1 ? 1 : 0];
            payload.Position = 0;
            return payload.Read().ToHexString();
        }
    }

    internal IObservable<(string Via, string Data)> BlockNotifications(IObservable<ZeroMQ.ZMessage> source) =>
        source.Select(NotificationKey)
            .Where(key => !string.IsNullOrEmpty(key))
            .DistinctUntilChanged()
            .Select(_ => (JobRefreshBy.PubSub, (string) null))
            .Catch<(string, string), Exception>(ex =>
            {
                RpcConsumerDiagnostics.Write(logger, LogLevel.Warn, "ZanoJobManager.BlockNotification", failure: ex);
                return Observable.Empty<(string, string)>();
            });

    protected virtual void SetupJobUpdates(CancellationToken ct)
    {
        var blockSubmission = blockFoundSubject.Synchronize();

        var triggers = new List<IObservable<(string Via, string Data)>>
        {
            blockSubmission.Select(x => (JobRefreshBy.BlockFound, (string) null))
        };

        if(extraPoolConfig?.BtStream == null)
        {
            // collect ports
            var zmq = poolConfig.Daemons
                .Where(x => !string.IsNullOrEmpty(x.Extra.SafeExtensionDataAs<ZanoDaemonEndpointConfigExtra>()?.ZmqBlockNotifySocket))
                .ToDictionary(x => x, x =>
                {
                    var extra = x.Extra.SafeExtensionDataAs<ZanoDaemonEndpointConfigExtra>();
                    var topic = !string.IsNullOrEmpty(extra.ZmqBlockNotifyTopic?.Trim()) ? extra.ZmqBlockNotifyTopic.Trim() : BitcoinConstants.ZmqPublisherTopicBlockHash;

                    return (Socket: extra.ZmqBlockNotifySocket, Topic: topic);
                });

            if(zmq.Count > 0)
            {
                foreach(var endpoint in zmq.Keys)
                {
                    var endpointIndex = RpcDiagnostics.EndpointIndex(poolConfig.Daemons, endpoint);
                    logger.Info(() => $"Subscribing to ZMQ daemon endpoint {endpointIndex?.ToString() ?? "unknown"}");
                }

                triggers.Add(BlockNotifications(Observable.Defer(() =>
                    rpc.ZmqSubscribe(logger, ct, zmq, poolConfig.Daemons))));
            }

            // Notifications are hints only. Keep an independent poll even
            // while work is available; neither repeated topics nor a lost
            // publisher must prevent the next direct daemon read.
            var interval = poolConfig.BlockRefreshInterval > 0 ? poolConfig.BlockRefreshInterval : 1000;
            triggers.Add(Observable.Interval(TimeSpan.FromMilliseconds(interval))
                .Select(_ => (JobRefreshBy.Poll, (string) null)));
        }

        else
        {
            triggers.Add(BtStreamSubscribe(extraPoolConfig.BtStream)
                .Select(json => (JobRefreshBy.BlockTemplateStream, json))
                .Publish()
                .RefCount());

            // get initial blocktemplate
            triggers.Add(Observable.Interval(TimeSpan.FromMilliseconds(1000))
                .Select(_ => (JobRefreshBy.Initial, (string) null))
                .Where(_ => Volatile.Read(ref currentJob) == null));
        }

        Blocks = RefreshLatest(triggers.Merge(), ct).Publish().RefCount();
    }

    internal IObservable<Unit> RefreshLatest(IObservable<(string Via, string Data)> triggers, CancellationToken ct) =>
        Observable.Create<Unit>(async (observer, disposed) =>
        {
            // Each direct refresh asks for the latest tip. A slow daemon needs
            // at most one pending re-read, not a backlog of historical ticks.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, disposed);
            var pending = Channel.CreateBounded<(string Via, string Data)>(new BoundedChannelOptions(1)
            {
                SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
            });
            using var subscription = triggers.Subscribe(x => pending.Writer.TryWrite(x),
                ex => pending.Writer.TryComplete(ex), () => pending.Writer.TryComplete());
            try
            {
                await foreach(var trigger in pending.Reader.ReadAllAsync(stop.Token))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if(await UpdateJob(stop.Token, trigger.Via, trigger.Data))
                        observer.OnNext(Unit.Default);
                }
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
        });

    #endregion // Overrides
}
