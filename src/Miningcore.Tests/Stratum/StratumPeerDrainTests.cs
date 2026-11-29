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
    private sealed class DrainClock : TimeProvider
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
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if(buffer.IsEmpty) throw new InvalidOperationException("Expected serialized notification");
            writing.TrySetResult();
            await release;
            throw new IOException("closed TLS write") { Source = "System.Net.Security" };
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, false, true)]
    public async Task TlsDrain_PendingWriteDoesNotMaskTerminalOwner(bool auto, bool shutdown, bool failStop, bool handlerFault,
        bool disconnect)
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
        StratumConnection connection = null;
        var server = new DiagnosticServer(container, Substitute.For<IMessageBus>(), logs.Logger)
        {
            Initialize = c =>
            {
                connection = c;
                c.PeerDrainTimeProvider = clock;
                c.OutputStreamOverride = output;
            },
            Handler = async (c, _, ct) =>
            {
                using var registration = ct.Register(() =>
                {
                    stopping.TrySetResult();
                    if(handlerFault) throw new FormatException("callback failure");
                });
                await c.NotifyAsync("ping", true);
                await release.Task;
                if(handlerFault) throw new IOException("independent handler failure");
            },
        };
        var settings = new PoolEndpoint { Tls = !auto, TlsAuto = auto,
            TcpProxyProtocol = auto ? new TcpProxyProtocolConfig { Enable = true, Mandatory = true } : null };
        await using var tcp = await TcpSession.Start(logs.Logger, server, settings, certificate,
            shutdown ? lifetime.Token : default, failStop ? lifetime.Token : default);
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
        if(handlerFault)
            Assert.Contains(logs.Records, x => (string) x["event"] == "ConnectionError" && (string) x["failure"] == "io");
        server.Bans.DidNotReceiveWithAnyArgs().Ban(default, default);
        logs.AssertSafe();
    }
}
