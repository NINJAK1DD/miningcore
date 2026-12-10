using System.Reactive.Linq;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin.Configuration;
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
        ledgerFactory=Persistence.Postgres.PgConnectionFactory.ForLocalAccounting(connectionFactory) as Persistence.Postgres.PgConnectionFactory;
    }

    private readonly IMessageBus messageBus;
    private readonly ClusterConfig clusterConfig;
    private readonly HashSet<string> mergedTopics;
    private readonly Persistence.Postgres.PgConnectionFactory ledgerFactory;

    internal static HashSet<string> GetPooledMergedTopics(ClusterConfig config)
    {
        var result=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var parent in config.Pools ?? [])
        {
            if(MergedMiningConfigLoader.GetNormalizedConfig(parent) is not { Enabled:true } pair) continue;
            var aux=config.Pools.FirstOrDefault(p=>string.Equals(p.Id,pair.AuxPoolId,StringComparison.OrdinalIgnoreCase));
            if(aux?.PaymentProcessing?.PayoutScheme==PayoutScheme.SOLO && parent.PaymentProcessing?.PayoutScheme==PayoutScheme.SOLO) continue;
            result.Add(parent.Id);
            result.Add(pair.AuxPoolId);
        }
        return result;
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
        var scope=config.Pools.Any(p=>p.PaymentProcessing?.PayoutScheme==PayoutScheme.PPS)
            ? Persistence.Postgres.Repositories.WalletLedger.Scope.Pps : Persistence.Postgres.Repositories.WalletLedger.Scope.AccountedIntake;
        return pg.MergedPreflight().RunTx((c,t)=>Persistence.Postgres.Repositories.WalletLedger.PinMergedApprovalAsync(c,t,
            config.Persistence?.Postgres?.MergedMiningLedger,scope,ct),ct:ct);
    }

    internal (Share Snapshot, WireFormat Format) PrepareEnvelope(Share share)
    {
        var snapshot=share.CreateRelaySnapshot(clusterConfig.ClusterName);
        if(mergedTopics.Contains(snapshot.PoolId) || share.RequiresMergedLedger)
        {
            snapshot.RelayLedger=clusterConfig.Persistence?.Postgres?.MergedMiningLedger;
            if(ledgerFactory is {RequiresWalletBinding:true})
                snapshot.RelayLedger=ledgerFactory.ApprovedRelayOrigin(snapshot.RelayLedger);
            if(!Stratum.ProofHex.IsExact(snapshot.RelayLedger,64))
                throw new InvalidDataException("A pooled merged relay needs the approved payout ledger");
            return (snapshot,WireFormat.LedgerBound); // Older receivers must not silently ignore the binding.
        }
        return (snapshot,string.IsNullOrEmpty(snapshot.AccountingId) ? WireFormat.ProtocolBuffers : WireFormat.ProtocolBuffersAccounting);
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
