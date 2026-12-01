using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Stratum.V2;
using Xunit;

namespace Miningcore.Tests.Stratum;

public class Sv2TransportTests
{
    private sealed class Sv2LabFactAttribute : FactAttribute
    {
        public Sv2LabFactAttribute()
        {
            if(!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MININGCORE_TEST_SV2_TOOLS")))
                Skip = "Set MININGCORE_TEST_SV2_TOOLS to the locked Linux transport and reference probe build directory";
        }
    }

    private static async Task<string> RunAsync(string executable, CancellationToken ct, params string[] args)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
        };
        info.Environment.Clear();
        foreach(var arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            Assert.Equal(0, process.ExitCode);
            return await output;
        }
        finally
        {
            if(!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    private static string Field(string output, string prefix) =>
        output.Split('\n').Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..].Trim();

    [Sv2LabFact]
    public async Task ReleasedClientChecksOfflineAuthorityAndReceivesAuthenticatedSetupOverManagedSocket()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        var tools = Environment.GetEnvironmentVariable("MININGCORE_TEST_SV2_TOOLS");
        var keyTool = Path.Combine(tools, "sv2-cert");
        var signer = Directory.CreateTempSubdirectory("sv2-offline-");
        var online = Directory.CreateTempSubdirectory("sv2-online-");
        try
        {
            var authorityFile = Path.Combine(signer.FullName, "key");
            var serverFile = Path.Combine(online.FullName, "key");
            var cert = Path.Combine(online.FullName, "cert");
            var authority = await RunAsync(keyTool, ct, "generate", authorityFile);
            var server = await RunAsync(keyTool, ct, "generate", serverFile);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await RunAsync(keyTool, ct, "issue", authorityFile, Field(server, "Public key: "),
                (now - 60).ToString(System.Globalization.CultureInfo.InvariantCulture),
                (now + 600).ToString(System.Globalization.CultureInfo.InvariantCulture), cert);
            signer.Delete(true);
            var pin = Field(authority, "SV2 authority encoding: ");
            await RunAsync(keyTool, ct, "verify", serverFile, cert, pin);
            await using var worker = await Sv2TransportProcess.StartAsync(
                Path.Combine(tools, "miningcore-sv2-transport"), serverFile, cert, pin, ct);
            Assert.Equal(now + 600, worker.InitialCertificateExpiry.ToUnixTimeSeconds());
            var health = await worker.InspectCredentialsAsync(false, ct);
            Assert.True(health.CanAccept);
            Assert.Equal(now + 600, health.ExpiresAt.Value.ToUnixTimeSeconds());

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint) listener.LocalEndpoint).Port;
            var client = RunAsync(Path.Combine(tools, "sv2-wire-check"), ct,
                port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Field(authority, "Public key: "), Field(server, "Public key: "));
            var timeout = TimeSpan.FromSeconds(5);
            await using(var rejected = await Sv2Connection.AcceptAsync(worker, await listener.AcceptSocketAsync(ct), timeout, ct))
            {
                // Client terminates after verifying the wrong authority, before setup.
                await Assert.ThrowsAsync<EndOfStreamException>(() => rejected.ReceiveAsync(timeout, timeout, ct));
            }
            await using(var session = await Sv2Connection.AcceptAsync(worker, await listener.AcceptSocketAsync(ct), timeout, ct))
            {
                var setup = await session.ReceiveAsync(timeout, timeout, ct);
                Assert.Equal((ushort) 0, setup.Extension);
                Assert.Equal((byte) 0, setup.Message);
                var expected = new byte[] {0, 2, 0, 2, 0, 1, 0, 0, 0, 9}
                    .Concat("127.0.0.1"u8.ToArray()).Concat(new byte[2])
                    .Concat("\nMiningcore\u0004wire\u00011\0"u8.ToArray()).ToArray();
                BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(19), checked((ushort) port));
                Assert.Equal(expected, setup.Payload.ToArray());
                await session.SendAsync(new Sv2Connection.Frame(0, 1, new byte[] {2, 0, 0, 0, 0, 0}), timeout, ct);
            }
            await client;
            var good = await File.ReadAllBytesAsync(cert, ct);
            await File.WriteAllBytesAsync(cert, new byte[74], ct);
            var rejectedPair = await worker.InspectCredentialsAsync(true, ct);
            Assert.False(rejectedPair.CanAccept);
            Assert.Null(rejectedPair.ExpiresAt);
            await File.WriteAllBytesAsync(cert, good, ct);
            Assert.True((await worker.InspectCredentialsAsync(true, ct)).CanAccept);
        }
        finally
        {
            if(Directory.Exists(signer.FullName))
                signer.Delete(true);
            online.Delete(true);
        }
    }
}
