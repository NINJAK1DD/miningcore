using System.Reactive.Linq;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Rpc;
using NLog;
using ProtoBuf;
using ZeroMQ;

namespace Miningcore.Mining;

public interface IShareRelayQueueMetricsProvider
{
    SharePersistenceQueueMetricsSnapshot GetRelayQueueMetrics();
    long QueuedBytes { get; }
    long ByteCapacity { get; }
    long AcceptedCount { get; }
    long NativeSendCount { get; }
}

public sealed class ShareRelay : IHostedService, IDisposable, IShareRelayQueueMetricsProvider
{
    public ShareRelay(ClusterConfig clusterConfig, IMessageBus messageBus,
        IMiningFailStopCoordinator failStopCoordinator = null, Persistence.IConnectionFactory connectionFactory=null)
    {
        this.clusterConfig = clusterConfig ?? throw new ArgumentNullException(nameof(clusterConfig));
        this.messageBus = messageBus ?? throw new ArgumentNullException(nameof(messageBus));
        this.failStopCoordinator = failStopCoordinator;
        mergedTopics=GetPooledMergedTopics(clusterConfig);
        routes=new(clusterConfig);
        accountingPools=(clusterConfig.Pools ?? []).ToDictionary(p=>p.Id,StringComparer.Ordinal);
        ledgerFactory=Persistence.Postgres.PgConnectionFactory.ForLocalAccounting(connectionFactory) as Persistence.Postgres.PgConnectionFactory;
    }

    private readonly IMessageBus messageBus;
    private readonly ClusterConfig clusterConfig;
    private readonly HashSet<string> mergedTopics;
    private readonly MergedRoutes routes;
    private readonly Dictionary<string,PoolConfig> accountingPools;
    private readonly Persistence.Postgres.PgConnectionFactory ledgerFactory;

    internal static IEnumerable<(PoolConfig Parent,PoolConfig Aux)> ActiveMergedPairs(ClusterConfig config)
    {
        foreach(var parent in config?.Pools ?? [])
        {
            if(!parent.Enabled || MergedMiningConfigLoader.GetNormalizedConfig(parent) is not { Enabled:true } pair) continue;
            if(config.Pools.FirstOrDefault(p=>p.Enabled && string.Equals(p.Id,pair.AuxPoolId,StringComparison.OrdinalIgnoreCase)) is {} aux)
                yield return (parent,aux);
        }
    }
    internal static bool UsesPooledAccounting(PoolConfig parent, PoolConfig aux) =>
        parent.PaymentProcessing?.PayoutScheme != PayoutScheme.SOLO || aux.PaymentProcessing?.PayoutScheme != PayoutScheme.SOLO;

    internal static HashSet<string> GetPooledMergedTopics(ClusterConfig config) => ActiveMergedPairs(config)
        .Where(x=>UsesPooledAccounting(x.Parent,x.Aux))
        .SelectMany(x=>new[]{x.Parent.Id,x.Aux.Id}).ToHashSet(StringComparer.Ordinal);

    internal static void ValidateMergedRouteIdentity(ClusterConfig config)
    {
        foreach(var group in ActiveMergedPairs(config).GroupBy(x=>x.Aux.Id,StringComparer.Ordinal))
            if(group.Skip(1).Any() && group.Any(x=>UsesPooledAccounting(x.Parent,x.Aux)))
            {
                var parents = string.Join(", ", group.Select(x=>x.Parent.Id).OrderBy(id=>id,StringComparer.Ordinal));
                throw new PoolStartupException($"Merged auxiliary pool ID '{group.Key}' is shared by parent pools [{parents}]. Sharing is safe only when every side is SOLO. Hold affected payouts, reconcile the old ledger and use a distinct auxiliary pool ID per parent before commissioning; see docs/merged-mining-litecoin-dogecoin.md#moving-from-a-shared-pooled-doge-id.",group.Key);
            }
    }

    // Ledger identity specifies the database, not which two rounds share work.
    internal sealed class MergedRoutes
    {
        private readonly Dictionary<string,MergedRouteContract> parents=new(StringComparer.Ordinal);
        private readonly Dictionary<string,MergedRouteContract> auxiliaries=new(StringComparer.Ordinal);
        internal IEnumerable<MergedRouteContract> Contracts => parents.Values;
        internal MergedRouteContract ForParent(string id) => parents.GetValueOrDefault(id);
        internal MergedRouteContract ForSide(string id) => ForParent(id) ?? auxiliaries.GetValueOrDefault(id);
        public MergedRoutes(ClusterConfig config)
        {
            ValidateMergedRouteIdentity(config);
            foreach(var (parent,aux) in ActiveMergedPairs(config))
            {
                if(parent.PaymentProcessing?.PayoutScheme==PayoutScheme.SOLO && aux.PaymentProcessing?.PayoutScheme==PayoutScheme.SOLO) continue;
                var pair=MergedMiningConfigLoader.GetNormalizedConfig(parent);
                var route=new MergedRouteContract { Parent=parent.Id,Auxiliary=aux.Id,Revision=pair.RouteRevision,
                    RequireAuxAddress=pair.RequireAuxAddress,ParentScheme=parent.PaymentProcessing?.PayoutScheme.ToString(),
                    AuxiliaryScheme=aux.PaymentProcessing?.PayoutScheme.ToString() };
                parents.Add(parent.Id,route);
                auxiliaries.Add(aux.Id,route);
            }
        }

        public MergedRouteContract For(Share s) => string.IsNullOrEmpty(s.PoolId) ? null : (s.BlockOnly && s.BlockType is ("auxpow" or "auxpow-claim")
            ? auxiliaries : parents).GetValueOrDefault(s.PoolId);
        public bool Accepts(Share s) => For(s) is {} expected && expected.Matches(s) &&
            (s.RouteContract==null || s.RouteContract==expected);
    }
    private readonly IMiningFailStopCoordinator failStopCoordinator;
    private readonly CancellationTokenSource shutdown = new();
    private readonly object gate = new();
    private Channel<Frame> queue;
    private Task publisher;
    private IDisposable subscription;
    private int depth, highWatermark, failed, disposed;
    private long queuedBytes, overflows;
    private long accepted, nativeSends;
    public long AcceptedCount => Interlocked.Read(ref accepted);
    public long NativeSendCount => Interlocked.Read(ref nativeSends);
    internal int QueueCapacity { get; init; } = 4096;
    public long ByteCapacity => 16 * 1024 * 1024;
    internal const int MaximumPayloadBytes = 1024 * 1024;
    // Deterministic transport throttling for overload tests, not a user setting.
    internal Action<CancellationToken> BeforeSend { get; init; }
    public long QueuedBytes { get { lock(gate) return queuedBytes; } }
    public SharePersistenceQueueMetricsSnapshot GetRelayQueueMetrics()
    { lock(gate) return new(depth, highWatermark, QueueCapacity, overflows); }
    private sealed record Frame(string Topic, int Flags, byte[] Payload);
    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();

    [Flags]
    public enum WireFormat { Json = 1, ProtocolBuffers = 2, ProtocolBuffersAccounting = 3, LedgerBound = 4 }
    public const int WireFormatMask = 0xF;

    public async Task StartAsync(CancellationToken ct)
    {
        ShareRelaySecurity.Validate(clusterConfig, message => logger.Warn(message));
        foreach(var pool in clusterConfig.Pools ?? [])
            if(pool.Enabled && Payments.OrdinaryRewardPolicy.IsCustodialCoin(pool) && pool.PaymentProcessing?.Enabled != true)
                logger.Warn(() => $"[{pool.Id}] Relay candidates are mining-only. For a custodial receiver match its pool payment terms and disable only cluster payouts on this sender.");
        if(mergedTopics.Count!=0)
            await VerifyBindingBeforeStartAsync(clusterConfig,ledgerFactory,ct);
        queue = Channel.CreateBounded<Frame>(new BoundedChannelOptions(QueueCapacity)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher = Task.Factory.StartNew(() => Publish(ready), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await ready.Task.WaitAsync(ct);
            subscription = messageBus.Listen<Share>().Subscribe(Enqueue);
        }
        catch { shutdown.Cancel(); throw; }
    }

    internal static Task VerifyBindingBeforeStartAsync(ClusterConfig config,Persistence.IConnectionFactory factory,CancellationToken ct)
    {
        if(factory is not Persistence.Postgres.PgConnectionFactory pg)
            throw new PoolStartupException("A pooled merged relay requires a verified PostgreSQL payout ledger");
        return pg.MergedPreflight().RunTx(async (c,t)=>{
            await Persistence.Postgres.Repositories.WalletLedger.PinMergedApprovalAsync(c,t,
                config.Persistence?.Postgres?.MergedMiningLedger,RequiredScope(config),ct);
            // Ledger identity is deployment-wide; route validity is per pair.
            // One stale pair must not prevent unrelated relay topics from starting.
        },ct:ct);
    }

    internal static Persistence.Postgres.Repositories.WalletLedger.Scope RequiredScope(ClusterConfig config) =>
        ActiveMergedPairs(config).Any(x=>x.Parent.PaymentProcessing?.PayoutScheme==PayoutScheme.PPS ||
            x.Aux.PaymentProcessing?.PayoutScheme==PayoutScheme.PPS)
            ? Persistence.Postgres.Repositories.WalletLedger.Scope.Pps : Persistence.Postgres.Repositories.WalletLedger.Scope.AccountedIntake;

    internal (Share Snapshot, WireFormat Format) PrepareEnvelope(Share share)
    {
        var snapshot=share.CreateRelaySnapshot(clusterConfig.ClusterName);
        if(mergedTopics.Contains(snapshot.PoolId) || mergedTopics.Contains(snapshot.PairedShare?.PoolId) || share.RequiresMergedLedger)
        {
            snapshot.RelayLedger=clusterConfig.Persistence?.Postgres?.MergedMiningLedger;
            if(ledgerFactory is {RequiresWalletBinding:true})
                snapshot.RelayLedger=ledgerFactory.ApprovedRelayOrigin(snapshot.RelayLedger);
            if(!Stratum.ProofHex.IsExact(snapshot.RelayLedger,64))
                throw new InvalidDataException("A pooled merged relay needs the approved payout ledger");
            ValidateBoundEnvelope(snapshot,accountingPools);
            if(!routes.Accepts(snapshot)) throw new InvalidDataException("Share does not match the commissioned merged relay route");
            snapshot.RouteContract=routes.For(snapshot);
            return (snapshot,WireFormat.LedgerBound); // Older receivers must not silently ignore the binding.
        }
        return (snapshot,string.IsNullOrEmpty(snapshot.AccountingId) ? WireFormat.ProtocolBuffers : WireFormat.ProtocolBuffersAccounting);
    }

    internal static void ValidateBoundEnvelope(Share s,IReadOnlyDictionary<string,PoolConfig> pools,bool allowHistoricalAuxiliary=false)
    {
        ShareAccounting.ValidateAndFlatten(s,pools,allowHistoricalAuxiliary);
        if(!s.BlockOnly && !string.IsNullOrEmpty(s.AccountingId)) return;
        if(s.BlockOnly && s.IsBlockCandidate && s.BlockHeight>=0 && !string.IsNullOrWhiteSpace(s.Miner) &&
            Stratum.ProofHex.IsExact(s.BlockHash,64) && s.TransactionConfirmationData is {} marker)
        {
            if(marker.StartsWith(AuxPowBlockConfirmation.RejectionPrefix+AuxPowBlockConfirmation.ReservationPrefix,StringComparison.Ordinal))
                marker=marker[AuxPowBlockConfirmation.RejectionPrefix.Length..];
            var reservation=AuxPowBlockConfirmation.IsReservation(marker);
            if(reservation) marker=marker[AuxPowBlockConfirmation.ReservationPrefix.Length..];
            string hash=null;
            var valid=s.BlockType switch {
                "merged-parent"=>!reservation && Stratum.ProofHex.IsExact(marker,64),
                "merged-parent-uncertain"=>AuxPowBlockConfirmation.TryGetParentUncertain(marker,out hash,out _),
                "auxpow"=>!reservation && AuxPowBlockConfirmation.TryGetPendingBlockHash(marker,out hash),
                "auxpow-claim"=>AuxPowBlockConfirmation.TryGetClaim(marker,out hash,out var header,out _) &&
                    Stratum.ProofHex.IsExact(header,160) && (!s.WinningAccountingId.HasValue ||
                        AuxPowBlockConfirmation.WinningProofId(header)==s.WinningAccountingId),
                _=>false };
            if(valid && (hash==null || string.Equals(hash,s.BlockHash,StringComparison.OrdinalIgnoreCase))) return;
        }
        throw new InvalidDataException("A ledger-bound frame requires identified accounting work or a valid merged block outcome");
    }

    private void Enqueue(Share share)
    {
        if(share.BeamOriginReceipt) return; // Local recorder and payout writer share the authoritative database.
        try
        {
            // Bound transient serialization as well as queued payloads. Concurrent
            // producers wait before allocating a snapshot/stream, so only one
            // frame's serialization buffers exist outside the bounded queue.
            lock(gate)
            {
                if(Volatile.Read(ref failed) != 0)
                    throw new IOException("Share relay admission is closed");
                var (snapshot,format)=PrepareEnvelope(share);
                using var stream = new LimitedPayloadStream();
                Serializer.Serialize(stream, snapshot);
                var frame = new Frame(snapshot.PoolId,(int)format,stream.ToArray());
                if(queuedBytes + frame.Payload.Length <= ByteCapacity && queue.Writer.TryWrite(frame))
                {
                    queuedBytes += frame.Payload.Length;
                    highWatermark = Math.Max(highWatermark, ++depth);
                    Interlocked.Increment(ref accepted);
                    return;
                }
            }
            throw new IOException("Bounded share relay capacity exhausted");
        }
        catch(Exception error)
        {
            lock(gate) overflows++;
            Interlocked.Exchange(ref failed, 1);
            // Defer the exclusive fail-stop until the publication read gate is released.
            throw new RelayAdmissionFailure(() => StopForFailure(error), error);
        }
    }

    private void Publish(TaskCompletionSource ready)
    {
        try
        {
            // The socket and its disposal belong to this one dedicated thread.
            using var socket = new ZSocket(ZSocketType.PUB)
            { SendHighWatermark = 128, SendTimeout = TimeSpan.FromMilliseconds(500), Linger = TimeSpan.Zero };
            if(clusterConfig.ShareRelay.Connect)
            {
                if(!string.IsNullOrWhiteSpace(clusterConfig.ShareRelay.SharedEncryptionKey))
                    throw new PoolStartupException("ZeroMQ Curve is not supported in ShareRelay Connect-Mode");
                socket.Connect(clusterConfig.ShareRelay.PublishUrl);
            }
            else
            {
                socket.SetupCurveTlsServer(clusterConfig.ShareRelay.SharedEncryptionKey, logger);
                socket.Bind(clusterConfig.ShareRelay.PublishUrl);
            }
            ready.TrySetResult();
            while(queue.Reader.WaitToReadAsync(shutdown.Token).AsTask().GetAwaiter().GetResult())
            {
                Frame frame;
                lock(gate)
                {
                    if(!queue.Reader.TryRead(out frame)) continue;
                    queuedBytes -= frame.Payload.Length;
                    depth--;
                }
                BeforeSend?.Invoke(shutdown.Token);
                using var message = new ZMessage();
                message.Add(new ZFrame(frame.Topic));
                message.Add(new ZFrame(frame.Flags));
                message.Add(new ZFrame(frame.Payload));
                socket.SendMessage(message);
                Interlocked.Increment(ref nativeSends);
            }
        }
        catch(OperationCanceledException) when(shutdown.IsCancellationRequested) { }
        catch(Exception error)
        {
            ready.TrySetException(error);
            StopForFailure(error);
        }
        finally
        {
            ready.TrySetCanceled();
            queue.Writer.TryComplete();
        }
    }

    private void StopForFailure(Exception error)
    {
        Interlocked.Exchange(ref failed, 1);
        failStopCoordinator?.BeginFailStop(ProcessExitCodes.GeneralFailure);
        queue.Writer.TryComplete();
        RpcConsumerDiagnostics.Write(logger, LogLevel.Fatal, "ShareRelay.Publication", failure: error);
        logger.Fatal("Relay admission stopped for all payout schemes. Preserve accounting and recovery evidence before restart; PPS liabilities remain owned by the local recorder, and ordinary relay delivery may be incomplete.");
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref subscription, null)?.Dispose();
        queue?.Writer.TryComplete();
        if(publisher == null) return;
        try { await publisher.WaitAsync(ct); }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { shutdown.Cancel(); throw; }
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed, 1) != 0) return;
        Interlocked.Exchange(ref subscription, null)?.Dispose();
        shutdown.Cancel();
        publisher?.GetAwaiter().GetResult();
        shutdown.Dispose();
    }

    private sealed class RelayAdmissionFailure(Action stop, Exception cause) :
        IOException("Share relay publication was rejected; no positive response is permitted", cause), IMiningAdmissionFailure
    {
        public Task HandleAfterAdmissionReleasedAsync() { stop(); return Task.CompletedTask; }
    }

    private sealed class LimitedPayloadStream : MemoryStream
    {
        private void Check(int count)
        {
            if(count < 0 || Position + count > MaximumPayloadBytes)
                throw new InvalidDataException("Share relay payload exceeds its bounded frame limit");
        }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }
}
