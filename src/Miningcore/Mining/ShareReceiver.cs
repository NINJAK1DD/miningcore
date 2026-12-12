using System.Collections.Concurrent;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text;
using System.Threading.Tasks.Dataflow;
using Microsoft.Extensions.Hosting;
using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Notifications.Messages;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using NLog;
using ProtoBuf;
using ZeroMQ;

namespace Miningcore.Mining;

/// <summary>
/// Receives external shares from relays and re-publishes for consumption
/// </summary>
public class ShareReceiver : BackgroundService
{
    public ShareReceiver(
        ClusterConfig clusterConfig,
        IMasterClock clock,
        IMessageBus messageBus, ShareRecorder recorder=null, Persistence.IConnectionFactory connectionFactory=null) : this(clusterConfig, clock, messageBus,
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),recorder,connectionFactory)
    {
    }

    internal ShareReceiver(
        ClusterConfig clusterConfig,
        IMasterClock clock,
        IMessageBus messageBus,
        TimeSpan receiveTimeout,
        TimeSpan reconnectTimeout, ShareRecorder recorder=null, Persistence.IConnectionFactory connectionFactory=null)
    {
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(messageBus);

        this.clusterConfig = clusterConfig;
        this.recorder=recorder;
        this.connectionFactory=connectionFactory;
        mergedTopics=ShareRelay.GetPooledMergedTopics(clusterConfig);
        routes=new(clusterConfig);
        foreach(var endpoint in clusterConfig.ShareRelays ?? [])
        {
            if(endpoint.RecoveryMaxOrigins is <1 or >256 || endpoint.RecoveryMaxMiB is <1 or >4096)
                throw new ArgumentException("Relay recoveryMaxOrigins must be 1–256 and recoveryMaxMiB must be 1–4096");
            if(endpoint.Url!=null)
            {
                endpoints[endpoint.Url]=endpoint;
                if(recorder?.RelayPaused(endpoint.Url)==true) paused.TryAdd(endpoint.Url,0);
            }
        }
        this.clock = clock;
        this.messageBus = messageBus;
        accountingPools = (clusterConfig.Pools ?? Array.Empty<PoolConfig>())
            .ToDictionary(x => x.Id, StringComparer.Ordinal);
        this.receiveTimeout = receiveTimeout;
        this.reconnectTimeout = reconnectTimeout;
    }

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();
    private readonly IMasterClock clock;
    private readonly IMessageBus messageBus;
    private readonly ClusterConfig clusterConfig;
    private readonly HashSet<string> mergedTopics;
    private readonly ShareRelay.MergedRoutes routes;
    private readonly Dictionary<string,ShareRelayEndpointConfig> endpoints=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,byte> paused=new(StringComparer.Ordinal);
    private readonly ShareRecorder recorder;
    private readonly Persistence.IConnectionFactory connectionFactory;
    private readonly ConcurrentDictionary<string,long> refusalAlerts=new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, PoolConfig> accountingPools;
    private readonly TimeSpan receiveTimeout;
    private readonly TimeSpan reconnectTimeout;
    private readonly CompositeDisposable disposables = new();
    private readonly ConcurrentDictionary<string, PoolContext> pools = new();
    private readonly ConcurrentDictionary<string, byte> offlineAccountingWarnings =
        new(StringComparer.Ordinal);
    private readonly BufferBlock<(string Url, ZMessage Message)> queue = new(
        new DataflowBlockOptions { BoundedCapacity = 128 });
    internal int AttachedPoolCount => pools.Count;

    readonly JsonSerializer serializer = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver()
    };

    private class PoolContext
    {
        public PoolContext(IMiningPool pool, ILogger logger)
        {
            Pool = pool;
            Logger = logger;
        }

        public IMiningPool Pool { get; }
        public ILogger Logger { get; }
        public DateTime? LastBlock { get; set; }
        public long BlockHeight { get; set; }
    }

    private void AttachPool(IMiningPool pool)
    {
        var ctx = new PoolContext(pool, LogUtil.GetPoolScopedLogger(typeof(ShareRecorder), pool.Config));
        pools.TryAdd(pool.Config.Id, ctx);
    }

    private void OnPoolStatusNotification(PoolStatusNotification notification)
    {
        if(notification.Status == PoolStatus.Online)
            AttachPool(notification.Pool);
    }

    public override async Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ShareRelaySecurity.Validate(clusterConfig, message => logger.Warn(message));

        if(clusterConfig.ShareRelays != null)
        {
            foreach(var endpoint in paused.Keys)
                NotifyPaused(endpoint,"Retained pause marker found at startup",null);
            if(clusterConfig.ShareRelays.Length>0 && mergedTopics.Count!=0)
                await ShareRelay.VerifyBindingBeforeStartAsync(clusterConfig,connectionFactory,ct);
            // .NET 10 runs BackgroundService.ExecuteAsync entirely on a background thread.
            // Subscribe before StartAsync returns so pool-online notifications cannot be lost
            // while the socket and message-processing loops are being scheduled.
            disposables.Add(messageBus.Listen<PoolStatusNotification>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Subscribe(OnPoolStatusNotification));
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            await base.StartAsync(ct);
        }

        catch
        {
            disposables.Dispose();
            throw;
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        try
        {
            await base.StopAsync(ct);
        }

        finally
        {
            disposables.Dispose();
        }
    }

    private Task StartMessageReceiver(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            Thread.CurrentThread.Name = "ShareReceiver Socket Poller";
            var relays = clusterConfig.ShareRelays
                .DistinctBy(x => $"{x.Url}:{x.SharedEncryptionKey}")
                .ToArray();

            while(!ct.IsCancellationRequested)
            {
                // track last message received per endpoint
                var lastMessageReceived = relays.Select(_ => clock.Now).ToArray();

                try
                {
                    // setup sockets
                    var sockets = relays.Select(x=> SetupSubSocket(x)).ToArray();

                    try
                    {
                        var pollItems = sockets.Select(_ => ZPollItem.CreateReceiver()).ToArray();

                        while(!ct.IsCancellationRequested)
                        {
                            if(sockets.PollIn(pollItems, out var messages, out var error, receiveTimeout))
                            {
                                for(var i = 0; i < messages.Length; i++)
                                {
                                    var msg = messages[i];

                                    if(msg != null)
                                    {
                                        lastMessageReceived[i] = clock.Now;

                                        // Bound retained native messages too. Block this socket
                                        // poller, never a Stratum admission thread, when full.
                                        try
                                        {
                                            if(!queue.SendAsync((relays[i].Url, msg), ct).GetAwaiter().GetResult())
                                                msg.Dispose();
                                        }
                                        catch
                                        {
                                            msg.Dispose();
                                            // PollIn transferred all returned native messages to us.
                                            // Cancellation while waiting for queue space must also
                                            // release messages from endpoints not yet visited.
                                            for(var pending = i + 1; pending < messages.Length; pending++)
                                                messages[pending]?.Dispose();
                                            throw;
                                        }
                                    }

                                    else if(clock.Now - lastMessageReceived[i] > reconnectTimeout)
                                    {
                                        // re-create socket
                                        sockets[i].Dispose();
                                        sockets[i] = SetupSubSocket(relays[i], true);

                                        // reset clock
                                        lastMessageReceived[i] = clock.Now;

                                        logger.Info(() => $"Receive timeout of {reconnectTimeout.TotalSeconds} seconds exceeded. Re-connecting to {relays[i].Url} ...");
                                    }
                                }

                                if(error != null)
                                    logger.Error(() => $"{nameof(ShareReceiver)}: {error.Name} [{error.Name}] during receive");
                            }

                            else
                            {
                                // check for timeouts
                                for(var i = 0; i < messages.Length; i++)
                                {
                                    if(clock.Now - lastMessageReceived[i] > reconnectTimeout)
                                    {
                                        // re-create socket
                                        sockets[i].Dispose();
                                        sockets[i] = SetupSubSocket(relays[i], true);

                                        // reset clock
                                        lastMessageReceived[i] = clock.Now;

                                        logger.Info(() => $"Receive timeout of {reconnectTimeout.TotalSeconds} seconds exceeded. Re-connecting to {relays[i].Url} ...");
                                    }
                                }
                            }
                        }
                    }

                    finally
                    {
                        foreach(var socket in sockets)
                            socket?.Dispose();
                    }
                }

                catch(Exception ex)
                {
                    logger.Error(() => $"{nameof(ShareReceiver)}: {ex}");

                    if(!ct.IsCancellationRequested)
                        Thread.Sleep(5000);
                }
            }
        }, ct);
    }

    private static ZSocket SetupSubSocket(ShareRelayEndpointConfig relay, bool silent = false)
    {
        var subSocket = new ZSocket(ZSocketType.SUB);
        subSocket.ReceiveHighWatermark = 128;
        subSocket.MaxMessageSize = ShareRelay.MaximumPayloadBytes;
        subSocket.Linger = TimeSpan.Zero;
        subSocket.SetupCurveTlsClient(relay.SharedEncryptionKey, logger);
        subSocket.Connect(relay.Url);
        subSocket.SubscribeAll();

        if(!silent)
        {
            if(!string.IsNullOrWhiteSpace(relay.SharedEncryptionKey))
                logger.Info($"Monitoring external stratum {relay.Url} using CURVE");
            else
                logger.Info($"Monitoring external stratum {relay.Url}");
        }

        return subSocket;
    }

    private Task StartMessageProcessors(CancellationToken ct) => ProcessMessages(ct);

    private async Task ProcessMessages(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                var frame = await queue.ReceiveAsync(ct);
                await ProcessReadyFramesAsync(frame,queue);
            }

            catch(Exception ex)
            {
                logger.Error(ex);
            }
        }
    }

    internal async Task ProcessMessageAsync(string url, ZMessage msg)
    {
        var pending=new List<(string Url,Share Receipt)>();
        DecodeFrame(url,msg,pending);
        await FlushRefusalsAsync(pending);
    }

    internal async Task ProcessReadyFramesAsync((string Url,ZMessage Message) frame,
        IReceivableSourceBlock<(string Url,ZMessage Message)> source)
    {
        var pending=new List<(string Url,Share Receipt)>();
        for(var i=1;;i++)
        {
            using(frame.Message)
            {
                try { DecodeFrame(frame.Url,frame.Message,pending); }
                catch(Exception ex) { logger.Error(ex); }
            }
            if(i>=16 || !source.TryReceive(out frame)) break;
        }
        await FlushRefusalsAsync(pending);
    }

    private async Task FlushRefusalsAsync(List<(string Url,Share Receipt)> pending)
    {
        foreach(var group in pending.GroupBy(x=>(x.Url,x.Receipt.RelayLedger,x.Receipt.RelayRouteDisputed)).ToArray())
        {
            var (url,_,disputed)=group.Key;
            var batch=group.Select(x=>x.Receipt).ToList();
            if(disputed && group.Key.RelayLedger == null)
            {
                await recorder.PreserveRewardConflictAsync(endpoints[url], batch, pending.Select(x => x.Receipt).ToArray());
                foreach(var topic in batch.Select(x => x.PoolId).Distinct())
                {
                    if(!ShouldReportRefusal("reward:" + topic)) continue;
                    const string message = "Candidate retained in the reward-held relay inbox without credit. " +
                        "Pause remote payouts, stop the sender and reconcile both ends before resuming.";
                    logger.Error(() => $"[{topic}] Relay reward terms mismatch. {message}");
                    messageBus.SendMessage(new AdminNotification("Relay reward terms mismatch", message,
                        AdminNotificationImportance.FinancialOrSecurity, topic));
                }
            }
            else if(paused.ContainsKey(url))
            {
                foreach(var topic in batch.Select(x=>x.PoolId).Distinct()) ReportLedgerRefusal(topic,false);
            }
            else
            {
                var usage=await recorder.PreserveRefusedRelayAsync(endpoints[url],batch,pending.Select(x=>x.Receipt).ToArray());
                if(!usage.Stored)
                {
                    paused.TryAdd(url,0);
                    NotifyPaused(url,$"{usage.Slots} retained slots, {usage.Bytes} bytes",batch[0].PoolId);
                }
                else foreach(var topic in batch.Select(x=>x.PoolId).Distinct()) ReportLedgerRefusal(topic,true,disputed);
            }
            pending.RemoveAll(x=>x.Url==url && x.Receipt.RelayLedger==group.Key.RelayLedger && x.Receipt.RelayRouteDisputed==disputed);
        }
        pending.Clear();
    }

    private void NotifyPaused(string endpoint,string detail,string topic)
    {
        var inbox=ShareRecorder.RelayInbox(ShareRecoveryFatalState.ResolveRecoveryFilename(clusterConfig),endpoint);
        var text=$"Relay inbox {Path.GetFileName(inbox)}: {detail}. Refused-receipt retention paused; verified work continues. Stop the misconfigured sender and reconcile the inbox.";
        logger.Error(text);
        messageBus.SendMessage(new AdminNotification("Merged relay admission paused",text,AdminNotificationImportance.FinancialOrSecurity,topic));
    }

    private void DecodeFrame(string url,ZMessage msg,List<(string Url,Share Receipt)> pending)
    {
        if(msg.Count != 3 || msg[1].Length != sizeof(uint))
            throw new InvalidDataException("Invalid share relay frame count or flags");
        // extract frames
        var topic = msg[0].ToString(Encoding.UTF8);
        var flags = msg[1].ReadUInt32();
        var data = msg[2].Read();

        if(data?.Length == 0)
        {
            logger.Warn(() => $"Received empty data from {url}/{topic}. Ignoring ...");
            return;
        }

        // TMP FIX
        if((flags & ShareRelay.WireFormatMask) == 0)
            flags = BitConverter.ToUInt32(BitConverter.GetBytes(flags).ToNewReverseArray());

        // deserialize
        var wireFormat = (ShareRelay.WireFormat) (flags & ShareRelay.WireFormatMask);

        // A commissioned accounting route is valid before its pool-online notification.
        // Only a fully validated bound envelope may use this path; never admit unknown topics.
        if(string.IsNullOrEmpty(topic) || !pools.TryGetValue(topic,out var poolContext) &&
            !(accountingPools.TryGetValue(topic, out var commissioned) && commissioned.OrdinaryRewardPolicy != null &&
                endpoints.TryGetValue(url, out var peer) && ShareRelaySecurity.HasKey(peer.SharedEncryptionKey)) &&
            !(wireFormat==ShareRelay.WireFormat.LedgerBound && mergedTopics.Contains(topic) && accountingPools.ContainsKey(topic)))
        {
            if(topic!=null && mergedTopics.Contains(topic)) ReportLedgerRefusal(topic,false);
            logger.Warn(() => $"Received share for pool '{topic}' which is not known locally. Ignoring ...");
            return;
        }

        Share share = null;

        switch(wireFormat)
        {
            case ShareRelay.WireFormat.Json:
                using(var stream = new MemoryStream(data))
                {
                    using(var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        using(var jreader = new JsonTextReader(reader))
                        {
                            share = serializer.Deserialize<Share>(jreader);
                        }
                    }
                }

                break;

            case ShareRelay.WireFormat.ProtocolBuffers:
                using(var stream = new MemoryStream(data))
                {
                    share = Serializer.Deserialize<Share>(stream);
                    share.BlockReward = (decimal) share.BlockRewardDouble;
                }

                break;

            case ShareRelay.WireFormat.ProtocolBuffersAccounting:
            case ShareRelay.WireFormat.LedgerBound:
                using(var stream = new MemoryStream(data))
                {
                    share = Serializer.Deserialize<Share>(stream);
                    share.BlockReward = (decimal) share.BlockRewardDouble;
                    if(share.PairedShare != null)
                    {
                        share.PairedShare.BlockReward =
                            (decimal) share.PairedShare.BlockRewardDouble;
                    }
                }

                break;

            default:
                logger.Error(() => $"Unsupported wire format {wireFormat} of share received from {url}/{topic} ");
                messageBus.SendMessage(
                    new UnsupportedShareRelayWireFormatTelemetryEvent(url,
                        (int) wireFormat));
                break;
        }

        if(share == null)
        {
            logger.Error(() => $"Unable to deserialize share received from {url}/{topic}");
            return;
        }

        if(share.BeamJournalOutcome.HasValue || share.RecoveryOriginLedger!=null || share.RequiresMergedLedger || share.SoloMergedOutcome ||
            share.RefusedRelayReceipt || share.RelayRouteDisputed || share.RecoveryRelayEndpoint!=null)
        {
            logger.Warn("Refusing private recovery metadata on a share relay");
            return;
        }

        if(share.RouteContract!=null && wireFormat!=ShareRelay.WireFormat.LedgerBound)
        {
            ReportLedgerRefusal(topic,false);
            return;
        }
        var historical=wireFormat==ShareRelay.WireFormat.LedgerBound && share.PoolId==topic &&
            endpoints.ContainsKey(url) && mergedTopics.Contains(topic) && share.PairedShare is {PoolId:not null} prior &&
            !accountingPools.ContainsKey(prior.PoolId) && routes.For(share)?.Parent==topic;
        if(wireFormat==ShareRelay.WireFormat.LedgerBound)
        {
            if(!mergedTopics.Contains(topic) || !Stratum.ProofHex.IsExact(share.RelayLedger,64))
            {
                ReportLedgerRefusal(topic,false);
                return;
            }
            share.RelayLedger=share.RelayLedger.ToLowerInvariant();
            // Protobuf timestamps have no kind. Keep the sender's UTC receipt time stable on redelivery.
            share.PreserveCreated=true;
            NormalizeCreatedTimestamp(share,clock.Now);
            if(share.PairedShare is {} paired)
            {
                paired.PreserveCreated=true;
                NormalizeCreatedTimestamp(paired,share.Created);
            }
            try { ShareRelay.ValidateBoundEnvelope(share,accountingPools,historical); }
            catch(Exception ex) when(ex is InvalidDataException or ArgumentException)
            {
                ReportLedgerRefusal(topic,false);
                return;
            }
        }
        if(wireFormat == ShareRelay.WireFormat.ProtocolBuffersAccounting ||
            wireFormat==ShareRelay.WireFormat.LedgerBound && !string.IsNullOrEmpty(share.AccountingId))
        {
            if(!string.Equals(share.PoolId, topic, StringComparison.Ordinal) ||
               string.IsNullOrEmpty(share.AccountingId))
            {
                logger.Error(() => $"Accounting share from {url}/{topic} has a mismatched topic or no accounting id");
                return;
            }

            NormalizeCreatedTimestamp(share, clock.Now);
            if(share.PairedShare != null)
                NormalizeCreatedTimestamp(share.PairedShare, share.Created);

            try
            {
                ShareAccounting.ValidateReplayHorizon(share, clock.Now,
                    clusterConfig.PaymentProcessing?
                        .ShareAccountingRetentionDays ?? 30);
                var projections = ShareAccounting.ValidateAndFlatten(share,
                    accountingPools,historical);

                foreach(var projection in projections)
                {
                    if(!accountingPools.ContainsKey(projection.PoolId) || pools.ContainsKey(projection.PoolId) ||
                       !offlineAccountingWarnings.TryAdd(projection.PoolId, 0))
                        continue;

                    logger.Warn(() =>
                        $"Accounting projection for configured pool '{projection.PoolId}' arrived before that pool was online; preserving its financial evidence while share telemetry remains gated by the online topic pool");
                }
            }
            catch(Exception ex) when(ex is InvalidDataException or ArgumentException)
            {
                logger.Error(ex, () =>
                    $"Rejected malformed accounting share from {url}/{topic}");
                return;
            }
        }
        else if(!string.IsNullOrEmpty(share.AccountingId) || share.PairedShare != null)
        {
            logger.Error(() =>
                $"Accounting share from {url}/{topic} used a legacy wire format");
            return;
        }

        if(!string.IsNullOrEmpty(share.PoolId) && share.PoolId != topic)
        {
            ReportLedgerRefusal(topic, false);
            return;
        }
        share.PoolId = topic;
        var policyConflict=accountingPools.TryGetValue(topic,out var receiver) &&
            !Payments.OrdinaryRewardPolicy.MatchesLiveCandidate(receiver,share);
        if(policyConflict && wireFormat != ShareRelay.WireFormat.LedgerBound &&
            share.RelayLedger == null && recorder != null && endpoints.ContainsKey(url) &&
            Payments.OrdinaryRewardPolicy.IsCustodialCoin(receiver))
        {
            // A plain frame has no ledger identity. Never manufacture one from
            // sender fields. Keep its original timestamp and all evidence apart
            // from the normal share/credit queue, including on PPS routes.
            share.PreserveCreated = true;
            NormalizeCreatedTimestamp(share, clock.Now);
            share.RefusedRelayReceipt = share.RelayRouteDisputed = true;
            share.RecoveryRelayEndpoint = ShareRecorder.RelayEndpointId(url);
            pending.Add((url, share));
            return;
        }
        var routeConflict=policyConflict || wireFormat==ShareRelay.WireFormat.LedgerBound && (share.RouteContract==null || !routes.Accepts(share));
        if(routeConflict || !BindRelayOrigin(share,topic,wireFormat,mergedTopics.Contains(topic) ||
            mergedTopics.Contains(share.PairedShare?.PoolId),clusterConfig.Persistence?.Postgres?.MergedMiningLedger))
        {
            // Never promote untrusted private fields, anonymous work or a mismatched topic to
            // financial evidence. A valid bound envelope keeps the sender's identity on disk.
            if(wireFormat==ShareRelay.WireFormat.LedgerBound && share.PoolId==topic &&
                accountingPools[topic].Template is not BeamCoinTemplate && endpoints.ContainsKey(url))
            {
                NormalizeCreatedTimestamp(share,clock.Now);
                // Reject malformed liabilities individually, before batching with valid evidence.
                foreach(var p in ShareAccounting.ValidateAndFlatten(share,accountingPools,historical))
                    if(!string.IsNullOrEmpty(p.AccountingId))
                        ShareAccounting.CreatePpsCredit(new PoolConfig {Id=p.PoolId},p,true);
                share.RecoveryOriginLedger="merged:"+share.RelayLedger;
                share.RelayRouteDisputed=routeConflict;
                share.RefusedRelayReceipt=true;
                share.RecoveryRelayEndpoint=ShareRecorder.RelayEndpointId(url);
                pending.Add((url,share));
            }
            else ReportLedgerRefusal(topic,false,policyConflict);
            return;
        }

        // store
        if(accountingPools.TryGetValue(topic,out var configured) && configured.Template is BeamCoinTemplate)
        {
            logger.Warn("Beam credit must be committed by its origin; refusing legacy relay delivery");
            return;
        }
        NormalizeCreatedTimestamp(share, clock.Now);
        messageBus.SendMessage(share);

        // Block-only relay messages persist independently accepted or uncertain block records.
        // They are not ordinary shares and must not affect share telemetry or network statistics.
        if(!IsShareTelemetryEligible(share))
            return;

        // update poolstats from shares
        if(poolContext != null)
        {
            var pool = poolContext.Pool;
            var shareMultiplier = poolContext.Pool.ShareMultiplier;

            poolContext.Logger.Info(() => $"External {(!string.IsNullOrEmpty(share.Source) ? $"[{share.Source.ToUpper()}] " : string.Empty)}share accepted: D={Math.Round(share.Difficulty * shareMultiplier, 4)}");

            messageBus.SendTelemetry(share.PoolId, TelemetryCategory.Share, TimeSpan.Zero, true);

            if(pool.NetworkStats != null)
            {
                pool.NetworkStats.BlockHeight = (ulong) share.BlockHeight;
                pool.NetworkStats.NetworkDifficulty = share.NetworkDifficulty;

                if(poolContext.BlockHeight != share.BlockHeight)
                {
                    pool.NetworkStats.LastNetworkBlockTime = clock.Now;
                    poolContext.BlockHeight = share.BlockHeight;
                    poolContext.LastBlock = clock.Now;
                }

                else
                    pool.NetworkStats.LastNetworkBlockTime = poolContext.LastBlock;
            }
        }

        else
            logger.Info(() => $"External {(!string.IsNullOrEmpty(share.Source) ? $"[{share.Source.ToUpper()}] " : string.Empty)}share accepted: D={Math.Round(share.Difficulty, 4)}");
    }

    private bool ShouldReportRefusal(string key)
    {
        var now=RefusalTimestamp();
        if(refusalAlerts.TryAdd(key,now)) return true;
        var prior=refusalAlerts[key];
        return now-prior>=TimeSpan.FromMinutes(5).TotalMilliseconds && refusalAlerts.TryUpdate(key,now,prior);
    }

    private void ReportLedgerRefusal(string topic,bool retained,bool disputed=false)
    {
        if(!ShouldReportRefusal(disputed ? "route:"+topic : topic)) return;
        var text=disputed ? "Relay route or reward terms mismatch. " +
            (retained ? "Evidence retained separately; " : "Preserve the sender evidence; ") +
            "do not import or post credit before reconciliation." :
            retained ? "Receipt retained in the sender-specific .relay- journal; no credit posted. Reconcile on its original ledger." :
            "Unbound or invalid relay frame was not admitted; verify sender format and approval.";
        logger.Error(()=> $"[{topic}] Merged relay ledger mismatch. {text}");
        messageBus.SendMessage(new AdminNotification("Merged relay accounting held",text,AdminNotificationImportance.FinancialOrSecurity,topic));
    }

    internal Func<long> RefusalTimestamp { get; init; } = () => Environment.TickCount64;

    internal static bool BindRelayOrigin(Share share,string topic,ShareRelay.WireFormat format,bool requiresBinding,string approved)
    {
        if(format!=ShareRelay.WireFormat.LedgerBound) return !requiresBinding && share.RelayLedger==null;
        if(!Stratum.ProofHex.IsExact(share.RelayLedger,64) || share.RelayLedger!=approved || share.PoolId!=topic)
            return false;
        share.RecoveryOriginLedger="merged:"+share.RelayLedger;
        return true;
    }

    internal static bool IsShareTelemetryEligible(Share share)
    {
        return share?.BlockOnly != true;
    }

    internal static void NormalizeCreatedTimestamp(Share share, DateTime receivedAt)
    {
        if(share == null)
            return;
        share.IsRelayed = true;

        // Ordinary shares normally retain the receiver-local timestamp used by existing
        // hashrate accounting. A merged-parent statistical share or a share whose block record
        // was persisted independently must keep the sender timestamp so it remains on the
        // correct side of the block-effort boundary even if relay/recorder delivery is later.
        var preserveCreated = share.BlockOnly || share.BlockRecordEmitted || share.PreserveCreated;
        var created = preserveCreated ? share.Created : receivedAt;

        // protobuf-net reconstructs DateTime values without preserving DateTimeKind. The relay
        // wire contract carries UTC timestamps, so an unspecified value must be marked as UTC
        // without shifting its ticks. Npgsql rejects non-UTC DateTimes for timestamptz columns.
        share.Created = created.Kind switch
        {
            DateTimeKind.Utc => created,
            DateTimeKind.Local => created.ToUniversalTime(),
            _ => DateTime.SpecifyKind(created, DateTimeKind.Utc),
        };
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(clusterConfig.ShareRelays != null)
        {
            try
            {
                // process messages
                await Task.WhenAll(
                    StartMessageReceiver(ct),
                    StartMessageProcessors(ct));
            }

            finally
            {
                disposables.Dispose();
                while(queue.TryReceive(out var pending)) pending.Message.Dispose();
            }
        }
    }
}
