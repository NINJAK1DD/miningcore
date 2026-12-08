using System.Globalization;
using System.IO;
using System.Reactive.Linq;
using System.Net.Sockets;
using Autofac;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Beam.Configuration;
using Miningcore.Blockchain.Beam.DaemonRequests;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Native;
using Miningcore.Notifications.Messages;
using Miningcore.Rest;
using Miningcore.Rpc;
using Miningcore.Stratum;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using NLog;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Beam;

public class BeamJobManager : JobManagerBase<BeamJob>, IDisposable
{
    public BeamJobManager(
        IComponentContext ctx,
        IMasterClock clock,
        IHttpClientFactory httpClientFactory,
        IMessageBus messageBus,
        IExtraNonceProvider extraNonceProvider) : this(ctx, clock, httpClientFactory, messageBus, extraNonceProvider, 65536) { }

    internal BeamJobManager(IComponentContext ctx, IMasterClock clock, IHttpClientFactory httpClientFactory,
        IMessageBus messageBus, IExtraNonceProvider extraNonceProvider, int historyCapacity) : base(ctx, messageBus)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(messageBus);
        Contract.RequiresNonNull(extraNonceProvider);

        this.clock = clock;
        this.httpClientFactory = httpClientFactory;
        this.extraNonceProvider = extraNonceProvider;
        proofHistory = new BeamProofHistory(historyCapacity, height =>
            logger.Warn(() => $"Beam ordinary share history approaching capacity at height {height}; check pool difficulty and share rate. Network candidates remain eligible."),
            height => logger.Warn(() => $"Beam worker prefix reached its ordinary share allowance at height {height}; check worker difficulty. Network candidates remain eligible."),
            archivePressure: () => logger.Warn("Beam retired-input archive at or approaching capacity; verify explorer progress and template churn."),
            candidatePressure: height => logger.Warn(() => $"Beam candidate overflow capacity reached at height {height}; further overflow candidates are suspended for this height."));
    }

    private DaemonEndpointConfig[] daemonEndpoints;
    private DaemonEndpointConfig[] explorerDaemonEndpoints;
    private DaemonEndpointConfig[] walletDaemonEndpoints;
    private RpcClient walletRpc;
    private IHttpClientFactory httpClientFactory;
    private SimpleRestClient explorerRestClient;
    private BeamHash solver = new BeamHash();
    private readonly BeamProofHistory proofHistory;
    private readonly CancellationTokenSource shutdown = new();
    private readonly System.Reactive.Disposables.SerialDisposable statsPoll = new();
    private int disposed;
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { shutdown.Cancel(); }
        finally
        {
            statsPoll.Dispose();
            proofHistory.Dispose();
            shutdown.Dispose();
        }
    }
    private readonly IMasterClock clock;
    private readonly IExtraNonceProvider extraNonceProvider;
    protected int maxActiveJobs = 4;
    private BeamPoolConfigExtra extraPoolConfig;
    public ulong? Forkheight;
    public ulong? Forkheight2;
    private BeamCoinTemplate coin;
    private sealed record Work(string Json, BeamDaemonSession Session);
    private readonly object workGate = new();
    private ulong explorerTip;
    private BeamDaemonSession waitingForFreshWork;
    private readonly Dictionary<ulong, BeamJob.Eligibility> issuedHeights = new();

    protected IObservable<string> BeamSubscribeStratumApiSocketClient(CancellationToken ct,
        DaemonEndpointConfig endpoint, object request) =>
        SubscribeWork(ct, endpoint, request, rawSubscriber: true).Select(work => work.Json);

    private IObservable<Work> SubscribeWork(CancellationToken ct, DaemonEndpointConfig endpoint, object request, bool rawSubscriber = false) =>
        Observable.Create<Work>(async (observer, stop) =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, stop, shutdown.Token);
            var token = lifetime.Token;
            long? lastFastRetry = null;
            var warnedNoWork = false;
            while(!token.IsCancellationRequested)
            {
                BeamDaemonSession attempted = null;
                try
                {
                    if(!KnownForkSchedule(BlockchainStats.NetworkType).HasValue)
                        await RefreshNetworkAsync(token);
                    using var client = new TcpClient { NoDelay = true };
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    await client.ConnectAsync(endpoint.Host, endpoint.Port, token);
                    using var session = attempted = new BeamDaemonSession(client, RetireSession);
                    // Extension subscribers consume raw frames and maintain their own job state.
                    bool DeliveredWork() => !session.IsClosed && (rawSubscriber || UsableJob?.DaemonSession == session);
                    await session.RunAsync(request, json =>
                    {
                        observer.OnNext(new Work(json, session));
                        if(DeliveredWork()) warnedNoWork = false;
                    }, token, StartupTimeout, DeliveredWork);
                }
                catch(OperationCanceledException) when(token.IsCancellationRequested) { break; }
                catch(OperationCanceledException) when(attempted != null)
                {
                    if(!warnedNoWork) logger.Warn("Beam upstream did not supply login and usable work before the deadline; it may be syncing. Reconnecting.");
                    warnedNoWork = true;
                }
                catch(Exception ex)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BeamJobManager.BeamSubscribeStratumApiSocketClient", failure: ex);
                }
                var backoff = TimeSpan.FromSeconds(10);
                if(CanFastRetry(attempted?.Login != null, lastFastRetry.HasValue ?
                    System.Diagnostics.Stopwatch.GetElapsedTime(lastFastRetry.Value) : null, backoff))
                    lastFastRetry = System.Diagnostics.Stopwatch.GetTimestamp();
                else
                    await Task.Delay(backoff, token);
            }
        });

    internal static bool CanFastRetry(bool loggedIn, TimeSpan? sinceRetry, TimeSpan backoff) =>
        loggedIn && (!sinceRetry.HasValue || sinceRetry >= backoff);

    internal TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(15);

    private bool warnedNetwork;
    protected virtual async Task<GetVersionResponse> ReadWalletVersionAsync(CancellationToken ct)
    {
        if(walletRpc == null) return null;
        var result = await walletRpc.ExecuteAsync<GetVersionResponse>(logger, BeamWalletCommands.GetVersion, ct, new {});
        return result.Error == null ? result.Response : null;
    }

    private async Task RefreshNetworkAsync(CancellationToken ct)
    {
        var version = await ReadWalletVersionAsync(ct);
        BlockchainStats.NetworkType = version?.Network;
        if(!string.IsNullOrEmpty(version?.BeamVersion)) BlockchainStats.NodeVersion = version.BeamVersion;
        if(!KnownForkSchedule(version?.Network).HasValue && !warnedNetwork)
        {
            logger.Warn("Beam work requires a recognized wallet network (wallet API 6.1 or later) or both node fork heights; network discovery will retry on reconnect");
            warnedNetwork = true;
        }
    }
    
    private void RetireSession(BeamDaemonSession session)
    {
        var job = Volatile.Read(ref currentJob);
        if(job?.DaemonSession == session)
            Interlocked.CompareExchange(ref currentJob, null, job);
    }

    private static (ulong, ulong)? KnownForkSchedule(string network) =>
        network?.Trim().ToLowerInvariant() switch
        {
            "mainnet" => (321321, 777777), "testnet" => (270910, 690000),
            "masternet" => (30, 30), _ => null
        };
    internal static (ulong Second, ulong Third) ForkSchedule(string network, ulong? second, ulong? third)
    {
        var known = KnownForkSchedule(network);
        if(known is { } schedule && ((second.HasValue && second != schedule.Item1) ||
            (third.HasValue && third != schedule.Item2)))
            throw new InvalidDataException("Conflicting Beam fork schedule");
        if(known.HasValue) return known.Value;
        if(second is > 0 && third >= second) return (second.Value, third.Value);
        throw new InvalidDataException("Unknown Beam fork schedule");
    }

    private BeamJob UpdateJob(string via, Work work)
    {
        try
        {
            var blockTemplate = GetBlockTemplateFromJson(work.Json);
            var login = work.Session.Login;
            var (second, third) = ForkSchedule(BlockchainStats.NetworkType, login.Forkheight, login.Forkheight2);
            if(blockTemplate.Height == 0 || !ProofHex.IsExact(blockTemplate.Input, 64))
                throw new InvalidDataException("Incomplete Beam work");
            blockTemplate.PowType = blockTemplate.Height >= third ? 2 : blockTemplate.Height >= second ? 1 : 0;

            logger.Debug(() => $"POW applied: BEAMHASH{blockTemplate.PowType+1}");

            var job = currentJob;

            var isNew = blockTemplate.Input != null && (job == null || job.DaemonSession != work.Session ||
                blockTemplate.JobId != job.BlockTemplate.JobId || blockTemplate.Height != job.BlockTemplate.Height ||
                blockTemplate.PackedDifficulty != job.BlockTemplate.PackedDifficulty ||
                !string.Equals(blockTemplate.Input, job.BlockTemplate.Input, StringComparison.OrdinalIgnoreCase));

            if(isNew)
            {
                // init job
                lock(workGate)
                {
                    if(work.Session.IsClosed || blockTemplate.Height <= explorerTip) return null;
                    if(!issuedHeights.TryGetValue(blockTemplate.Height, out var admission))
                        admission = new BeamJob.Eligibility();
                    job = new BeamJob { DaemonSession = work.Session, ProofHistory = proofHistory, Admission = admission };
                    job.Init(blockTemplate, NextJobId("D"), poolConfig, clusterConfig, clock, solver);
                    // ProofHistory has already expired these rounds.
                    foreach(var h in issuedHeights.Keys.Where(h => h > blockTemplate.Height || blockTemplate.Height - h >= 8).ToArray())
                        issuedHeights.Remove(h);
                    issuedHeights[blockTemplate.Height] = admission;
                    waitingForFreshWork = null;
                    Volatile.Write(ref currentJob, job);
                }
                if(work.Session.IsClosed) { RetireSession(work.Session); return null; }
                // Only advertise work that passed validation and session retirement checks.
                Forkheight = second;
                Forkheight2 = third;
                messageBus.NotifyChainHeight(poolConfig.Id, blockTemplate.Height, poolConfig.Template);

                if(via != null)
                    logger.Info(() => $"Detected new block {blockTemplate.Height} [{via}]");
                else
                    logger.Info(() => $"Detected new block {blockTemplate.Height}");

                // update stats
                if (blockTemplate.Height > BlockchainStats.BlockHeight)
                {
                    BlockchainStats.LastNetworkBlockTime = clock.Now;
                    BlockchainStats.BlockHeight = blockTemplate.Height;
                }
                BlockchainStats.NetworkDifficulty = (double) job.BlockTemplate.Difficulty;
            }

            else
            {
                if(via != null)
                    logger.Debug(() => $"Template update {blockTemplate.Height} [{via}]");
                else
                    logger.Debug(() => $"Template update {blockTemplate.Height}");
            }

            return isNew ? job : null;
        }

        catch(OperationCanceledException)
        {
            // ignored
        }

        catch(BeamArchiveFullException ex)
        {
            work.Session.Dispose();
            if(ex.FirstRefusal)
            {
                const string message = "Beam replay archive is full; new work cannot be admitted. Check explorer progress and template churn. Do not clear the replay history.";
                logger.Error(message);
                Guard(() => messageBus.SendMessage(new AdminNotification("Beam work admission suspended",
                    message, AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id)));
            }
        }
        catch(RetiredBeamPuzzleException)
        {
            logger.Warn("Beam daemon repeated previously retired credited work; waiting for a fresh template.");
            work.Session.Dispose();
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BeamJobManager.UpdateJob", failure: ex);
            work.Session.Dispose();
        }

        return null;
    }

    private BeamBlockTemplate GetBlockTemplateFromJson(string json)
    {
        return JsonConvert.DeserializeObject<BeamBlockTemplate>(json);
    }

    private async Task ShowDaemonSyncProgressAsync(CancellationToken ct)
    {
        var responseExplorerRestClient = await explorerRestClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);
        var responseWalletRpc = await walletRpc.ExecuteAsync<GetBalanceResponse>(logger, BeamWalletCommands.GetBalance, ct);

        if(responseWalletRpc.Error == null)
        {
            var lowestHeight = (responseExplorerRestClient.Height > responseWalletRpc.Response.Height) ? responseWalletRpc.Response.Height : responseExplorerRestClient.Height;

            var higherHeight = (responseExplorerRestClient.Height > responseWalletRpc.Response.Height) ? responseExplorerRestClient.Height : responseWalletRpc.Response.Height;
            var blocksPercent = (double) lowestHeight / (higherHeight > 0 ? higherHeight : 1 ) * 100;

            logger.Info(() => $"Daemon has downloaded {blocksPercent:0.00}% of blocks from {responseExplorerRestClient.PeersCount} peer(s)");
        }
    }

    internal void RetireStaleWork(BeamJob observed, ulong confirmedTip)
    {
        lock(workGate)
        {
            explorerTip = confirmedTip; // A subsequent independent observation can establish a rollback.
            foreach(var h in issuedHeights.Keys.Where(h => h <= confirmedTip).ToArray())
            {
                issuedHeights[h].Retire();
                issuedHeights.Remove(h);
            }
            var current = Volatile.Read(ref currentJob);
            if(current == null && waitingForFreshWork != null)
            {
                // A whole independently polled interval without usable work: reconnect.
                waitingForFreshWork.Dispose();
                waitingForFreshWork = null;
            }
            if(current == null || current.BlockTemplate.Height > confirmedTip) return;
            Interlocked.CompareExchange(ref currentJob, null, current);
            // At equality the explorer may have beaten a healthy node by milliseconds.
            // Keep listening for H+1 without advertising or crediting H on any socket.
            if(confirmedTip > current.BlockTemplate.Height && ReferenceEquals(observed, current))
                current.DaemonSession?.Dispose();
            else waitingForFreshWork = current.DaemonSession;
        }
        logger.Warn("Beam upstream work was overtaken by the explorer tip; waiting for a fresh template.");
    }

    internal async Task UpdateNetworkStatsAsync(CancellationToken ct)
    {
        double estimate = 0;
        try
        {
            var observed = UsableJob;
            var latestBlock = await explorerRestClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);
            RetireStaleWork(observed, latestBlock.Height);
            BlockchainStats.BlockHeight = latestBlock.Height;
            BlockchainStats.ConnectedPeers = latestBlock.PeersCount;
            if(latestBlock.Height <= 1)
            {
                return; // No previous block from which to estimate a rate.
            }
            if(walletRpc == null) return;
            
            var latestBlockHeaderRequest = new GetBlockHeaderRequest
            {
                Height = latestBlock.Height
            };

            var responseWalletRpc = await walletRpc.ExecuteAsync<GetBlockHeaderResponse>(logger, BeamWalletCommands.GetBlockHeaders, ct, latestBlockHeaderRequest);

            // extract results
            var latestBlockHeight = latestBlock.Height;
            if(responseWalletRpc.Error != null || responseWalletRpc.Response is not {} latest ||
                latest.Height != latestBlockHeight || !double.IsFinite(latest.Difficulty) || latest.Difficulty <= 0) return;
            // Stale jobs can be suspended immediately; forgetting a credited puzzle
            // is irreversible. Ignore delayed wallet replies for a superseded tip.
            lock(workGate)
                if(explorerTip == latestBlockHeight) proofHistory.ObserveExplorerTip(latestBlockHeight);

            var sampleSize = Math.Min(300UL, latestBlockHeight - 1);
            var sampleBlockNumber = latestBlockHeight - sampleSize;
            
            var sampleBlockHeaderRequest = new GetBlockHeaderRequest
            {
                Height = sampleBlockNumber
            };
            
            var responseSampleBlocks = await walletRpc.ExecuteAsync<GetBlockHeaderResponse>(logger, BeamWalletCommands.GetBlockHeaders, ct, sampleBlockHeaderRequest);
            if(responseSampleBlocks.Error != null || responseSampleBlocks.Response is not {} sample ||
                sample.Height != sampleBlockNumber || sample.Timestamp == 0 || latest.Timestamp <= sample.Timestamp) return;
            var rate = latest.Difficulty / ((double)(latest.Timestamp - sample.Timestamp) / sampleSize);
            estimate = double.IsFinite(rate) ? rate : 0;
        }

        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BeamJobManager.UpdateNetworkStatsAsync", failure: ex);
        }
        finally { BlockchainStats.NetworkHashrate = estimate; }
    }
    
    public string GetSubscriberData(StratumConnection worker)
    {
        Contract.RequiresNonNull(worker);

        var context = worker.ContextAs<BeamWorkerContext>();

        // assign unique ExtraNonce1 to worker (miner)
        var job = UsableJob;
        if(job == null) return null;
        context.ExtraNonce1 ??= extraNonceProvider.Next();
        
        return context.AnnouncedPrefix = job.DaemonSession?.WorkerPrefix(context.ExtraNonce1) ?? context.ExtraNonce1;
    }

    internal async Task<BeamDaemonSession.Outcome> SubmitCandidateAsync(BeamJob job, Share share, string nonce, string solution,
        Func<bool> admitWrite = null, Func<bool> stillWritable = null)
    {
        var session = job.DaemonSession;
        var outcome = session == null ? BeamDaemonSession.Outcome.NotSent : admitWrite == null
            ? await session.SubmitCurrentAsync(job.BlockTemplate.JobId, nonce, solution, TimeSpan.FromSeconds(10),
                workGate, () => ReferenceEquals(session, UsableJob?.DaemonSession) &&
                    ReferenceEquals(job.BlockTemplate, UsableJob?.BlockTemplate), messageBus, share)
            : await session.SubmitLateAsync(job.BlockTemplate.JobId, nonce, solution, TimeSpan.FromSeconds(10),
                workGate, admitWrite, stillWritable, messageBus, share);
        RpcConsumerDiagnostics.Write(logger, LogLevel.Debug, "BeamJobManager.SubmitBlock", stage: outcome switch
        {
            BeamDaemonSession.Outcome.Accepted => RpcConsumerDiagnostics.Stage.Response,
            BeamDaemonSession.Outcome.Rejected => RpcConsumerDiagnostics.Stage.Rejected,
            _ => RpcConsumerDiagnostics.Stage.Unavailable,
        });
        if(share.RecordBeamOutcome != null)
        {
            await share.PersistenceAdmission;
            await share.RecordBeamOutcome(outcome == BeamDaemonSession.Outcome.Unknown ? null : outcome == BeamDaemonSession.Outcome.Accepted);
        }
        if(admitWrite != null)
        {
            // The immutable private record is the sole accounting owner, even
            // if the node replies positively. Never publish a second share.
            if(outcome == BeamDaemonSession.Outcome.Accepted) OnBlockFound();
            return outcome;
        }
        if(outcome is BeamDaemonSession.Outcome.NotSent or BeamDaemonSession.Outcome.Rejected)
        {
            // The local proof remains a creditable share. No unacknowledged
            // candidate may enter block rewards or produce a block-found event.
            share.IsBlockCandidate = false;
            logger.Warn(() => $"Beam block {share.BlockHeight} submission {outcome}; proof digest {share.BlockHash}");
            share.BlockHash = null;
            return outcome;
        }

        // Match the exact PoW against the wallet header, irrespective of how
        // the nonce range was allocated. A prefix is not a block identifier.
        share.TransactionConfirmationData = share.BlockHeight.ToString(CultureInfo.InvariantCulture);
        share.BlockHash = solution.ToLowerInvariant() + nonce.ToLowerInvariant();
        share.PreserveCreated = true; // stable ordinary-candidate identity across relay retries
        if(outcome == BeamDaemonSession.Outcome.Unknown)
        {
            share.BlockType = BeamConstants.UncertainBlockType;
            logger.Warn(() => $"Beam block {share.BlockHeight} submission unknown; retaining proof for reconciliation");
            return outcome;
        }
        logger.Info(() => $"Daemon accepted block {share.BlockHeight} (miner identity withheld)");
        OnBlockFound();
        return outcome;
    }
    
    public object[] GetJobParamsForStratum()
    {
        var job = UsableJob;

        return job?.GetJobParamsForStratum() ?? Array.Empty<object>();
    }

    private BeamJob UsableJob
    {
        get
        {
            var job = Volatile.Read(ref currentJob);
            return Volatile.Read(ref disposed) != 0 || job?.DaemonSession?.IsClosed == true ? null : job;
        }
    }

    public override BeamJob GetJobForStratum() => UsableJob;
    internal bool HasUsableWork => UsableJob != null;

    #region API-Surface
    
    public IObservable<object[]> Jobs { get; private set; }

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);

        logger = LogUtil.GetPoolScopedLogger(typeof(JobManagerBase<BeamJob>), pc);
        poolConfig = pc;
        clusterConfig = cc;
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<BeamPoolConfigExtra>();
        
        if(extraPoolConfig?.MaxActiveJobs.HasValue == true)
            maxActiveJobs = extraPoolConfig.MaxActiveJobs.Value;
        
        coin = pc.Template.As<BeamCoinTemplate>();
        
        // extract standard daemon endpoints
        daemonEndpoints = pc.Daemons
            .Where(x => string.IsNullOrEmpty(x.Category))
            .ToArray();
        
        // extract explorer daemon endpoints
        explorerDaemonEndpoints = pc.Daemons
            .Where(x => x.Category?.ToLower() == BeamConstants.ExplorerDaemonCategory)
            .ToArray();

        if(explorerDaemonEndpoints.Length == 0)
            throw new TrustedPoolStartupException("Explorer-RPC daemon is not configured (Daemon configuration for beam-pools require an additional entry of category \'" + BeamConstants.ExplorerDaemonCategory + "' pointing to the explorer daemon)", pc.Id);
        
        walletDaemonEndpoints = pc.Daemons.Where(x =>
            string.Equals(x.Category, BeamConstants.WalletDaemonCategory, StringComparison.OrdinalIgnoreCase)).ToArray();
        if(walletDaemonEndpoints.Length == 0)
            throw new TrustedPoolStartupException("Beam requires a wallet RPC endpoint for address validation, even when payouts are disabled", pc.Id);
        foreach(var endpoint in walletDaemonEndpoints)
            if(string.IsNullOrEmpty(endpoint.HttpPath)) endpoint.HttpPath = BeamConstants.WalletDaemonRpcLocation;

        ConfigureDaemons();
    }

    public async Task<bool> ValidateAddressAsync(string address, CancellationToken ct) =>
        await CheckLoginAddressAsync(address, ct) == true;

    internal async Task<bool?> CheckLoginAddressAsync(string address, CancellationToken ct)
    {
        if(string.IsNullOrEmpty(address))
            return false;

        var request = new ValidateAddressRequest
        {
            Address = address
        };
        
        // address validation
        var responseWalletRpc = await walletRpc.ExecuteAsync<ValidateAddressResponse>(logger, BeamWalletCommands.ValidateAddress, ct, request);
        
        // Beam wallets come with a lot of flavors
        // I tried to enable payments for most of them but there could be some margin for errors
        // https://github.com/BeamMW/beam/wiki/Beam-wallet-protocol-API-v7.1#create_address
        ct.ThrowIfCancellationRequested();
        if(responseWalletRpc.Error != null || responseWalletRpc.Response == null)
            return null;
        if(!responseWalletRpc.Response.IsValid)
            return false;
        
        if (string.Equals(responseWalletRpc.Response.Type, "max_privacy", StringComparison.OrdinalIgnoreCase))
        {
            logger.Warn(() => $"Worker (identity withheld) uses a 'Max Privacy' wallet, intended to be used only one time");
        }
        
        else if (string.Equals(responseWalletRpc.Response.Type, "offline", StringComparison.OrdinalIgnoreCase))
        {
            logger.Info(() => $"Worker (identity withheld) uses an 'Offline' wallet. Number of offline payments left: {responseWalletRpc.Response?.Payments}");
            return (responseWalletRpc.Response?.Payments > 0);
        }

        return responseWalletRpc.Response?.IsValid == true;
    }

    [Obsolete("Use SubmitShareAsync to await the daemon result without blocking a thread.")]
    public (Share share, short stratumError) SubmitShare(StratumConnection worker,
        string JobId, string nonce, string solution, CancellationToken ct)
    {
        var (share, code, _) = SubmitShareAsync(worker, JobId, nonce, solution, ct).GetAwaiter().GetResult();
        return (share, code);
    }

    public Task<(Share share, short stratumError, StratumError rejection)> SubmitShareAsync(StratumConnection worker,
        string JobId, string nonce, string solution, CancellationToken ct) =>
        SubmitShareAsync(worker,JobId,nonce,solution,ct,null);

    internal async Task<(Share share, short stratumError, StratumError rejection)> SubmitShareAsync(StratumConnection worker,
        string JobId, string nonce, string solution, CancellationToken ct, string intakeOrigin)
    {
        Contract.RequiresNonNull(worker);
        Contract.RequiresNonNull(JobId);
        Contract.RequiresNonNull(nonce);
        Contract.RequiresNonNull(solution);

        var context = worker.ContextAs<BeamWorkerContext>();
        
        BeamJob job;

        lock(context)
        {
            job = context.GetReceivedJob(JobId);
            if(job == null && context.RecentlyExpired(JobId))
                return (new Share {}, BeamConstants.BeamRpcExpired, StratumError.JobNotFound);
        }

        // Beam uses -32008 for both a missing job and an invalid proof.
        if(job == null)
        {
            return (new Share {}, BeamConstants.BeamRpcJobNotFound, StratumError.JobNotFound);
        }

        // Only the pool supplies a trusted receipt time. Retirement cannot take
        // credit away from an already received proof; later arrivals are stale.
        if(job.DaemonSession?.Admits(context.TransportShareReceipt) == false)
            return (new Share {}, BeamConstants.BeamRpcExpired, StratumError.JobNotFound);

        var candidatesOnly = job.Admission?.Admits(context.TransportShareReceipt) == false;
        bool CanRaceTip()
        {
            lock(workGate)
                return job.BlockTemplate.Height == explorerTip && job.DaemonSession is { IsClosed: false } issuing &&
                    ReferenceEquals(waitingForFreshWork, issuing);
        }
        // A PUB relay cannot acknowledge durable receiver storage. Do not send a
        // late candidate whose attribution we cannot promise to retain locally.
        if(candidatesOnly && (clusterConfig.ShareRelay != null || !CanRaceTip()))
            return (new Share {}, BeamConstants.BeamRpcExpired, StratumError.JobNotFound);

        // validate & process
        var (share, blockHex, stratumError) = job.ProcessShare(worker, nonce, solution, candidatesOnly);
        
        if (stratumError != BeamConstants.BeamRpcShareAccepted)
            return (share, stratumError, StratumError.Other);
        
        // enrich share with common data
        share.PoolId = poolConfig.Id;
        share.BeamIntakeOrigin = intakeOrigin;
        share.IpAddress = worker.RemoteEndpoint.Address.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Source = clusterConfig.ClusterName;
        share.Created = clock.Now;
        share.TransactionConfirmationData = null;

        // if block candidate, submit & check if accepted by network
        if(share.IsBlockCandidate)
        {
            short admission = BeamConstants.BeamRpcExpired;
            bool AdmitLateWrite()
            {
                if(!CanRaceTip() || (admission = job.AdmitLateWrite(nonce, solution)) != BeamConstants.BeamRpcShareAccepted)
                    return false;
                share.ReleaseUnadmittedBeamProof = job.ReleaseUnadmitted(nonce,solution);
                return true;
            }
            BeamDaemonSession.Outcome outcome;
            try
            {
                outcome = await SubmitCandidateAsync(job, share, nonce, solution, candidatesOnly ? AdmitLateWrite : null, CanRaceTip);
            }
            catch(BeamAdmissionRefusedException)
            {
                share.ReleaseUnadmittedBeamProof?.Invoke();
                throw;
            }
            if(candidatesOnly && outcome == BeamDaemonSession.Outcome.Unknown)
            {
                return (share, BeamConstants.BeamRpcExpired, StratumError.JobNotFound);
            }
            if(candidatesOnly && outcome != BeamDaemonSession.Outcome.Accepted)
                return (new Share {}, admission == BeamConstants.BeamRpcShareAccepted ? BeamConstants.BeamRpcExpired : admission, StratumError.JobNotFound);
        }

        return (share, stratumError, StratumError.Other);
    }
    
    public BlockchainStats BlockchainStats { get; } = new();

    #endregion // API-Surface

    #region Overrides

    protected override void ConfigureDaemons()
    {
        var jsonSerializerSettings = ctx.Resolve<JsonSerializerSettings>();
        
        var explorerEndpoint = explorerDaemonEndpoints.First();
        explorerRestClient = DaemonRestClient.Create(httpClientFactory, explorerEndpoint,
            poolConfig.Id, RpcDiagnostics.EndpointIndex(poolConfig.Daemons, explorerEndpoint));
        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamJobManager.ConfigureDaemons");
        
        walletRpc = new RpcClient(walletDaemonEndpoints.First(), jsonSerializerSettings, messageBus, poolConfig.Id);
    }

    protected override async Task<bool> AreDaemonsHealthyAsync(CancellationToken ct)
    {
        try
        {
            var responseExplorerRestClient = await explorerRestClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);
            
            if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
            {
                var responseWalletRpc = await walletRpc.ExecuteAsync<GetBalanceResponse>(logger, BeamWalletCommands.GetBalance, ct);
                if(responseWalletRpc.Error != null)
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamJobManager.AreDaemonsHealthyAsync", code: responseWalletRpc.Error.Code, stage: RpcConsumerDiagnostics.Stage.Rejected);
                return responseWalletRpc.Error == null;
            }
            
            return true;
        }
        
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamJobManager.AreDaemonsHealthyAsync", failure: ex);
            return false;
        }
    }

    protected override async Task<bool> AreDaemonsConnectedAsync(CancellationToken ct)
    {
        try
        {
            var responseExplorerRestClient = await explorerRestClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);
            logger.Debug("Daemon peer count: {0}", responseExplorerRestClient?.PeersCount ?? 0);
            
            return (responseExplorerRestClient?.PeersCount > 0);
        }
        
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamJobManager.AreDaemonsConnectedAsync", failure: ex);
            return false;
        }
    }

    protected override async Task EnsureDaemonsSynchedAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        var syncPendingNotificationShown = false;

        do
        {
            var responseExplorerRestClient = await explorerRestClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);
            
            // It's only possible to know if the node is synchronized when using both daemons
            if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
            {
                var responseWalletRpc = await walletRpc.ExecuteAsync<GetBalanceResponse>(logger, BeamWalletCommands.GetBalance, ct);

                if(responseWalletRpc.Error != null)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamJobManager.EnsureDaemonsSynchedAsync", code: responseWalletRpc.Error?.Code);
                }

                else
                {
                    var isSynched = (responseExplorerRestClient.Height == responseWalletRpc.Response.Height);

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
                }
            }
            else
                break;
            
            await ShowDaemonSyncProgressAsync(ct);
        } while(await timer.WaitForNextTickAsync(ct));
    }

    protected override async Task PostStartInitAsync(CancellationToken ct)
    {
        // coin config
        var coin = poolConfig.Template.As<BeamCoinTemplate>();
        
        try
        {
            var responseExplorerRestClient = await explorerRestClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);
        }
        
        catch(Exception)
        {
            throw new TrustedPoolStartupException($"Init RPC failed...", poolConfig.Id);
        }
        
        
        var request = new ValidateAddressRequest
        {
            Address = poolConfig.Address
        };
        
        // address validation
        var responseWalletRpc = await walletRpc.ExecuteAsync<ValidateAddressResponse>(logger, BeamWalletCommands.ValidateAddress, ct, request);
        if(responseWalletRpc.Error != null || responseWalletRpc.Response?.IsValid != true)
            throw new TrustedPoolStartupException("Invalid pool address", poolConfig.Id);
        
        if(!string.Equals(responseWalletRpc.Response.Type, "regular", StringComparison.OrdinalIgnoreCase))
            throw new TrustedPoolStartupException("Pool address must be {'type': 'regular', 'expiration': 'never'}", poolConfig.Id);

        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
        {
            // ensure pool owns wallet
            if(!responseWalletRpc.Response.IsMine)
                throw new TrustedPoolStartupException("Wallet daemon does not own the configured pool address", poolConfig.Id);
        }

        // update stats
        BlockchainStats.RewardType = "POW";
        
        // method available only since wallet API v6.1, so upgrade your node in order to enjoy that feature
        // https://github.com/BeamMW/beam/wiki/Beam-wallet-protocol-API-v6.1
        await RefreshNetworkAsync(ct);
        
        await UpdateNetworkStatsAsync(ct);

        // Periodically update network stats
        statsPoll.Disposable = Observable.Interval(TimeSpan.FromMinutes(1))
            .Select(via => Observable.FromAsync(() =>
                Guard(()=> UpdateNetworkStatsAsync(ct),
                    ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BeamJobManager.PostStartInitAsync", failure: ex))))
            .Concat()
            .Subscribe();

        SetupJobUpdates(ct);
    }

    protected virtual void SetupJobUpdates(CancellationToken ct)
    {
        // Prepare data for the stratum API socket
        var daemonEndpoint = daemonEndpoints.First();
        var extraDaemonEndpoint = daemonEndpoint.Extra.SafeExtensionDataAs<BeamDaemonEndpointConfigExtra>();
        
        if(string.IsNullOrEmpty(extraDaemonEndpoint?.ApiKey))
            throw new TrustedPoolStartupException("Beam-node daemon `apiKey` not provided", poolConfig.Id);

        var loginRequest = new GetLoginRequest
        {
            ApiKey = extraDaemonEndpoint.ApiKey
        };
        
        // Listen to the stratum API socket
        Jobs = ObserveJobs(ct, daemonEndpoint, loginRequest);
    }

    internal IObservable<object[]> ObserveJobs(CancellationToken ct, DaemonEndpointConfig daemonEndpoint, GetLoginRequest loginRequest) =>
        SubscribeWork(ct, daemonEndpoint, loginRequest)
            .Select(work => UpdateJob(JobRefreshBy.Socket, work))
            .Where(job => job != null)
            .Do(_ => hasInitialBlockTemplate = true)
            .Select(job => job.GetJobParamsForStratum())
            .Publish()
            .RefCount();

    #endregion // Overrides
}
