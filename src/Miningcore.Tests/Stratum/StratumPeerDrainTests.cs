using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.IO;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Stratum;
using Miningcore.Time;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Stratum;

public partial class StratumDiagnosticTests
{
    // Exercise either side of the grace boundary on demand, using a real timer
    // whose disposal joins a running callback exactly as it would in production.
    internal sealed class DrainClock : TimeProvider
    {
        private readonly TaskCompletionSource<ITimer> armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource fired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsArmed => armed.Task.IsCompleted;
        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(5), dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = System.CreateTimer(s => { try { callback(s); } finally { fired.SetResult(); } },
                state, Timeout.InfiniteTimeSpan, period);
            armed.SetResult(timer);
            return timer;
        }

        public async Task Expire()
        {
            Assert.True((await armed.Task.WaitAsync(Deadline)).Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
            await fired.Task.WaitAsync(Deadline);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BufferedRequest_DrainClockDoesNotDependOnHandlerYield(bool proof)
    {
        using var logs = new Capture();
        var policy = proof ? StratumInputPolicy.CreatePearl() : StratumInputPolicy.Standard;
        var clock = new DrainClock();
        var timeouts = 0;
        var connection = new StratumConnection(logs.Logger, new RecyclableMemoryStreamManager(), new StandardClock(),
            "buffered-drain", false, default, policy) { PeerDrainTimeProvider = clock, RecordPeerDrainTimeout = () => timeouts++ };
        connection.SetContext(new WorkerContextBase { IsAuthorized = true });
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(Deadline);
        using var client = new TcpClient();
        var endpoint = (IPEndPoint) listener.LocalEndpoint;
        await client.ConnectAsync(endpoint, stop.Token);
        using var socket = await listener.AcceptSocketAsync(stop.Token);
        var handle = socket.SafeHandle;
        var stream = client.GetStream();
        var payload = proof ? new string('a', 40000) : "ok";
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"{{\"id\":1,\"method\":\"ping\",\"params\":[\"{payload}\"]}}\n" +
            "{\"id\":2,\"method\":\"ping\"}\n"), stop.Token);
        client.Client.Shutdown(SocketShutdown.Send);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var completions = 0;
        Exception error = null;
        var requests = 0;
        var dispatch = connection.DispatchAsync(socket, stop.Token,
            new StratumEndpoint(endpoint, new PoolEndpoint()), (IPEndPoint) socket.RemoteEndPoint, null,
            (_, _, _) => { requests++; entered.TrySetResult(); release.Wait(stop.Token); return Task.CompletedTask; },
            _ => completions++, (_, ex) => error = ex);
        try
        {
            await entered.Task.WaitAsync(Deadline);
            Assert.False(handle.IsClosed);
            await clock.Expire();
            await StratumAdmissionTests.Closed(stream);
            Assert.False(dispatch.IsCompleted);
            if(proof) Assert.True(policy.BufferedBytes > 0);
        }
        finally { release.Set(); await dispatch.WaitAsync(Deadline); }
        Assert.Null(error);
        Assert.Equal(1, requests);
        Assert.Equal(1, timeouts);
        Assert.Single(Array.FindAll(logs.Records, x => (string) x["event"] == "PeerDrainTimeout"));
        logs.AssertSafe();
        Assert.Equal(1, completions);
        Assert.Equal(StratumConnectionCompletionReason.PeerEof, connection.CompletionReason);
        Assert.Equal(0, policy.BufferedBytes);
    }

    private sealed class PendingWrite(TaskCompletionSource writing, Task release) : MemoryStream
    {
        public override async Task FlushAsync(CancellationToken ct)
        {
            if(Length == 0 || GetBuffer()[Length - 1] != (byte) '\n')
                throw new InvalidOperationException("Expected framed notification before flush");
            writing.TrySetResult();
            await release;
            throw new IOException("closed TLS write") { Source = "System.Net.Security" };
        }
    }

    // Not a MemoryStream: the serializer's CopyToAsync must really write to the
    // destination rather than using its optimized memory-to-memory copy.
    private sealed class CopyProbe(Stream wire, TaskCompletionSource writing, Task release) : Stream
    {
        public readonly TaskCompletionSource FailedWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            try
            {
                if(wire == null)
                {
                    writing.TrySetResult();
                    await release.WaitAsync(Deadline);
                    throw new IOException("controlled copy failure");
                }
                // Isolate the actual socket abort from ordinary sender cancellation.
                // The fixture owns and closes this loopback socket even on failure.
                var write = wire.WriteAsync(bytes, CancellationToken.None);
                if(!write.IsCompleted) writing.TrySetResult();
                await write;
            }
            catch(Exception ex) when(ex is IOException or ObjectDisposedException or SocketException)
            {
                FailedWrite.TrySetResult();
                throw;
            }
        }
        public override Task WriteAsync(byte[] b, int i, int n, CancellationToken ct) => WriteAsync(b.AsMemory(i, n), ct).AsTask();
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override bool CanRead => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => wire?.Flush();
        public override Task FlushAsync(CancellationToken ct) => (wire ?? Stream.Null).FlushAsync(ct);
        public override void Write(byte[] b, int i, int n) => throw new NotSupportedException();
        public override int Read(byte[] b, int i, int n) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long length) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false, false, false, false, false, "flush")]
    [InlineData(true, false, false, false, false, "flush")]
    [InlineData(true, false, false, true, false, "flush")]
    [InlineData(false, true, false, false, false, "flush")]
    [InlineData(false, false, true, false, false, "flush")]
    [InlineData(false, false, false, false, true, "flush")]
    [InlineData(false, false, false, false, false, "copy")]
    [InlineData(false, false, false, false, false, "socket")]
    public async Task TlsDrain_PendingWriteDoesNotMaskTerminalOwner(bool auto, bool shutdown, bool failStop, bool handlerFault,
        bool disconnect, string stage)
    {
        using var logs = new Capture();
        using var container = new ContainerBuilder().Build();
        using var lifetime = new CancellationTokenSource();
        using var key = RSA.Create(2048);
        const string hostname = "localhost";
        var request = new CertificateRequest($"CN={hostname}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel needs a user-backed key for the server handshake.
        using var certificate = X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pkcs12),
            null, X509KeyStorageFlags.UserKeySet);
        var clock = new DrainClock();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new PendingWrite(writing, release.Task);
        CopyProbe copy = null;
        int timeouts = 0;
        bool real = stage == "socket";
        StratumConnection connection = null;
        var server = new DiagnosticServer(container, Substitute.For<IMessageBus>(), logs.Logger)
        {
            Initialize = c =>
            {
                connection = c;
                c.PeerDrainTimeProvider = clock;
                c.OutputStreamOverride = wire => stage == "flush" ? output :
                    copy = new CopyProbe(real ? wire : null, writing, release.Task);
            },
            Handler = async (c, _, ct) =>
            {
                using var registration = ct.Register(() =>
                {
                    stopping.TrySetResult();
                    if(handlerFault && clock.IsArmed) throw new FormatException("callback failure");
                });
                await c.NotifyAsync("ping", real ? new string('x', 512 * 1024) : "ok");
                await release.Task;
                if(handlerFault) throw new IOException("independent handler failure");
            },
        };
        var settings = new PoolEndpoint { Tls = !auto, TlsAuto = auto,
            TcpProxyProtocol = auto ? new TcpProxyProtocolConfig { Enable = true, Mandatory = true } : null };
        await using var tcp = await TcpSession.Start(logs.Logger, server, settings, certificate,
            shutdown ? lifetime.Token : default, failStop ? lifetime.Token : default,
            () => Interlocked.Increment(ref timeouts), smallBuffers: real);
        using var tls = new SslStream(tcp.Client.GetStream(), true, (_, cert, _, _) => cert?.GetCertHashString() == certificate.GetCertHashString());
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = hostname,
                AllowTlsResume = false,
            }).WaitAsync(Deadline);
            var header = auto ? StratumAdmissionTests.Header("192.0.2.1") : "";
            await tls.WriteAsync(Encoding.UTF8.GetBytes(header + "{\"id\":1,\"method\":\"ping\"}\n"));
            await writing.Task.WaitAsync(Deadline);
            Assert.False(clock.IsArmed); // A pending send alone does not own an EOF deadline.
            await tls.ShutdownAsync().WaitAsync(Deadline);
            tcp.Client.Client.Shutdown(SocketShutdown.Send);
            await stopping.Task.WaitAsync(Deadline);
            if(shutdown || failStop) lifetime.Cancel();
            Assert.False(tcp.Handle.IsClosed);
            if(disconnect) connection.Disconnect();
            await clock.Expire();
            await StratumAdmissionTests.Until(() => tcp.Handle.IsClosed);
            if(real) await copy.FailedWrite.Task.WaitAsync(Deadline);
            Assert.Equal(1, server.ConnectionCount);
            Assert.False(tcp.Dispatch.IsCompleted);
        }
        finally { release.TrySetResult(); await tcp.Dispatch.WaitAsync(Deadline); }
        Assert.Equal(handlerFault ? 1 : 0, server.Errors);
        Assert.Equal(handlerFault ? 0 : 1, server.Completions);
        Assert.Equal(handlerFault ? StratumConnectionCompletionReason.Unknown :
            failStop ? StratumConnectionCompletionReason.MiningFailStop :
            shutdown ? StratumConnectionCompletionReason.HostShutdown : StratumConnectionCompletionReason.PeerEof,
            connection.CompletionReason);
        Assert.Equal(shutdown || failStop || disconnect ? 0 : 1, Array.FindAll(logs.Records, x => (string) x["event"] == "PeerDrainTimeout").Length);
        Assert.Equal(shutdown || failStop || disconnect ? 0 : 1, timeouts);
        if(stage != "flush") Assert.True(copy.FailedWrite.Task.IsCompletedSuccessfully);
        if(handlerFault)
            Assert.Contains(logs.Records, x => (string) x["event"] == "ConnectionError" && (string) x["failure"] == "io");
        server.Bans.DidNotReceiveWithAnyArgs().Ban(default, default);
        logs.AssertSafe();
    }
}
