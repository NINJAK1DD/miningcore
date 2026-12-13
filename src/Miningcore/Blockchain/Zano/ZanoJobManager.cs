using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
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
    private static readonly Prometheus.Counter reservationFailures = Prometheus.Metrics.CreateCounter(
        "miningcore_zano_candidate_reservation_failures_total", "Unconfirmed Zano finder reservations", "pool");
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
    private ulong poolAddressBase58Prefix;
    private DaemonEndpointConfig[] walletDaemonEndpoints;
    private ZanoCoinTemplate coin;

    protected async Task<bool> UpdateJob(CancellationToken ct, string via = null, string json = null)
    {
        try
        {
            var response = string.IsNullOrEmpty(json) ? await GetBlockTemplateAsync(ct) : GetBlockTemplateFromJson(json);

            // may happen if daemon is currently not connected to peers
            if(response.Error != null)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "ZanoJobManager.UpdateJob", code: response.Error?.Code);
                return false;
            }

            var blockTemplate = response.Response;
            var job = GetJobForStratum();
            var parent = blockTemplate?.PreviousBlockhash;
            if(!ProofHex.IsExact(parent, 64) || blockTemplate.Height is 0 or > int.MaxValue ||
                blockTemplate.Status != "OK" || blockTemplate.Difficulty <= 0 ||
                !ProofHex.IsExact(blockTemplate.SeedHash, 64) ||
                !ProofHex.IsHex(blockTemplate.Blob) || blockTemplate.Blob.Length % 2 != 0)
                throw new InvalidDataException("Invalid Zano template metadata");
            var newHash = parent.ToLowerInvariant();
            var isNew = job == null || job.BlockTemplate.Height != blockTemplate.Height || newHash != job.PrevHash;

            if(isNew)
            {
                // Withdraw stale work before waiting on a cache or native checks.
                // UpdateJob calls are serialized by Concat in SetupJobUpdates.
                Volatile.Write(ref currentJob, null);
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
                await BuildVerifiedJobAsync(blockTemplate, newHash, ct);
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
                messageBus.SendMessage(new AdminNotification("Zano work withdrawn",
                    $"Pool {poolConfig.Id}: work paused. Check daemon parent, template and extra_text commitment (#334)."));
            }
        }

        return false;
    }

    internal virtual async Task<ZanoJob> BuildVerifiedJobAsync(GetBlockTemplateResponse template, string parent, CancellationToken ct)
    {
        var cache = await coin.ProgpowHasher.GetCacheAsync(logger, checked((int) template.Height), ct);
        var job = new ZanoJob(template, instanceId, coin, poolConfig, clusterConfig, parent, cache);
        VerifyWorkDomain(job);
        return job;
    }

    internal void VerifyWorkDomain(ZanoJob job) => job.ValidateWorkDomain(Encoding.ASCII.GetBytes(workDomain));

    internal async Task<RpcResponse<GetBlockTemplateResponse>> GetBlockTemplateAsync(CancellationToken ct)
    {
        var request = new GetBlockTemplateRequest
        {
            WalletAddress = poolConfig.Address,
            ExtraData = workDomain,
            ReserveSize = ZanoConstants.ReserveSize
        };

        return await rpc.ExecuteAsync<GetBlockTemplateResponse>(logger, ZanoCommands.GetBlockTemplate, ct, request);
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
        ZanoAddress.Classify(poolConfig.Template.As<ZanoCoinTemplate>(), networkType, address) != ZanoAddressKind.Invalid;

    public BlockchainStats BlockchainStats { get; } = new();

    public async ValueTask<Share> SubmitShareAsync(StratumConnection worker,
        ZanoSubmitShareRequest request, ZanoWorkerJob workerJob, CancellationToken ct)
    {
        Contract.RequiresNonNull(worker);
        Contract.RequiresNonNull(request);

        var context = worker.ContextAs<ZanoWorkerContext>();

        var job = workerJob.DifficultyTemplate as ZanoJob;
        if(job == null || !ReferenceEquals(job, Volatile.Read(ref currentJob)) || workerJob.Height != job.Height)
            throw new StratumException(StratumError.MinusOne, "block expired");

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
                    messageBus.SendMessage(new AdminNotification("Zano candidate not submitted",
                        $"Pool {poolConfig.Id}: reservation not confirmed at height {share.BlockHeight}. " +
                        "Check PostgreSQL and pending claims. Do not retry the proof."));
                    reservationFailures.WithLabels(poolConfig.Id).Inc();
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
                OnBlockFound();
                messageBus.NotifyBlockFound(poolConfig.Id, reservation, poolConfig.Template);
            }
            else
            {
                // Even a negative reply must not erase the reservation. Only a
                // mature canonical header settles or orphans this finder claim.
                share.IsBlockCandidate = outcome != Submission.Rejected;
                var reason = outcome == Submission.Unknown ? "unconfirmed" : "rejected";
                logger.Warn(() => $"Zano block {share.BlockHeight} submission {reason}; retained for reconciliation");
                messageBus.SendMessage(new AdminNotification("Zano candidate awaiting reconciliation",
                    $"Pool {poolConfig.Id}: block {share.BlockHeight} submission {reason}. Check canonical history; do not resubmit."));
            }
        }

        return share;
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

        var info = infoResponse.Response.ToObject<GetInfoResponse>();

        // chain detection
        if(!string.IsNullOrEmpty(info.NetType))
        {
            switch(info.NetType.ToLower())
            {
                case "mainnet":
                    networkType = ZanoNetworkType.Main;
                    break;
                case "testnet":
                    networkType = ZanoNetworkType.Test;
                    break;
                default:
                    throw new TrustedPoolStartupException("Unsupported network type; verify daemon network and coin configuration", poolConfig.Id);
            }
        }

        else
            networkType = info.IsTestnet ? ZanoNetworkType.Test : ZanoNetworkType.Main;

        // address validation
        poolAddressBase58Prefix = CryptonoteBindings.DecodeAddress(poolConfig.Address);
        if(poolAddressBase58Prefix == 0)
            throw new TrustedPoolStartupException("Unable to decode pool-address", poolConfig.Id);

        switch(networkType)
        {
            case ZanoNetworkType.Main:
                if(poolAddressBase58Prefix != coin.AddressPrefix && poolAddressBase58Prefix != coin.AuditableAddressPrefix)
                    throw new TrustedPoolStartupException($"Invalid pool address prefix. Expected {coin.AddressPrefix} or {coin.AuditableAddressPrefix}, got {poolAddressBase58Prefix}", poolConfig.Id);
                break;

            case ZanoNetworkType.Test:
                if(poolAddressBase58Prefix != coin.AddressPrefixTestnet && poolAddressBase58Prefix != coin.AuditableAddressPrefixTestnet)
                    throw new TrustedPoolStartupException($"Invalid pool address prefix. Expected {coin.AddressPrefixTestnet} or {coin.AuditableAddressPrefixTestnet}, got {poolAddressBase58Prefix}", poolConfig.Id);
                break;
        }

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

    protected virtual void SetupJobUpdates(CancellationToken ct)
    {
        var blockSubmission = blockFoundSubject.Synchronize();
        var pollTimerRestart = blockFoundSubject.Synchronize();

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
                    var topic = !string.IsNullOrEmpty(extra.ZmqBlockNotifyTopic.Trim()) ? extra.ZmqBlockNotifyTopic.Trim() : BitcoinConstants.ZmqPublisherTopicBlockHash;

                    return (Socket: extra.ZmqBlockNotifySocket, Topic: topic);
                });

            if(zmq.Count > 0)
            {
                foreach(var endpoint in zmq.Keys)
                {
                    var endpointIndex = RpcDiagnostics.EndpointIndex(poolConfig.Daemons, endpoint);
                    logger.Info(() => $"Subscribing to ZMQ daemon endpoint {endpointIndex?.ToString() ?? "unknown"}");
                }

                var blockNotify = rpc.ZmqSubscribe(logger, ct, zmq, poolConfig.Daemons)
                    .Select(msg =>
                    {
                        using(msg)
                        {
                            // We just take the second frame's raw data and turn it into a hex string.
                            // If that string changes, we got an update (DistinctUntilChanged)
                            var result = msg[0].Read().ToHexString();
                            return result;
                        }
                    })
                    .DistinctUntilChanged()
                    .Select(_ => (JobRefreshBy.PubSub, (string) null))
                    .Publish()
                    .RefCount();

                pollTimerRestart = Observable.Merge(
                        blockSubmission,
                        blockNotify.Select(_ => Unit.Default))
                    .Publish()
                    .RefCount();

                triggers.Add(blockNotify);
            }

            if(poolConfig.BlockRefreshInterval > 0)
            {
                // periodically update block-template
                var pollingInterval = poolConfig.BlockRefreshInterval > 0 ? poolConfig.BlockRefreshInterval : 1000;

                triggers.Add(Observable.Timer(TimeSpan.FromMilliseconds(pollingInterval))
                    .TakeUntil(pollTimerRestart)
                    .Select(_ => (JobRefreshBy.Poll, (string) null))
                    .Repeat());
            }

            else
            {
                // get initial blocktemplate
                triggers.Add(Observable.Interval(TimeSpan.FromMilliseconds(1000))
                    .Select(_ => (JobRefreshBy.Initial, (string) null))
                    .TakeWhile(_ => !hasInitialBlockTemplate));
            }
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
                .TakeWhile(_ => !hasInitialBlockTemplate));
        }

        Blocks = triggers.Merge()
            .Select(x => Observable.FromAsync(() => UpdateJob(ct, x.Via, x.Data)))
            .Concat()
            .Where(isNew => isNew)
            .Do(_ => hasInitialBlockTemplate = true)
            .Select(_ => Unit.Default)
            .Publish()
            .RefCount();
    }

    #endregion // Overrides
}
