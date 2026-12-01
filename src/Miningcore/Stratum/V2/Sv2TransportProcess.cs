using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Miningcore.Stratum.V2;

internal sealed class Sv2TransportProcess : IAsyncDisposable
{
    internal const int MaximumPayload = 256 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    private readonly Process process;
    private readonly Stream input;
    private readonly Stream output;
    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly CancellationTokenSource stopped = new();
    private ulong lastConnection;
    private ulong lastRequest;
    private int disposed;

    internal CancellationToken Stopped => stopped.Token;
    internal DateTimeOffset InitialCertificateExpiry { get; private set; }

    internal enum Command : byte { Open = 1, Header, Chunk, Encrypt, Close, Inspect, Refresh }
    internal enum Status : byte { Handshake = 0x81, Need, Frame, Wire, Closed, Credentials, Rejected = 0xff }
    internal sealed record Reply(ulong ConnectionId, Status Status, byte[] Data);

    private Sv2TransportProcess(Process process)
    {
        this.process = process;
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        process.Exited += OnExit;
        process.EnableRaisingEvents = true;
    }

    private void OnExit(object sender, EventArgs e) => stopped.Cancel();

    internal static async Task<Sv2TransportProcess> StartAsync(string executable, string serverKey,
        string certificate, string authority, CancellationToken ct)
    {
        if(!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("SV2 transport requires Linux");

        if(!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(serverKey) ||
            !Path.IsPathFullyQualified(certificate))
            throw new ArgumentException("SV2 transport paths must be absolute");

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        info.Environment.Clear();
        info.Environment["LANG"] = "C";
        info.ArgumentList.Add(serverKey);
        info.ArgumentList.Add(certificate);
        info.ArgumentList.Add(authority);
        ct.ThrowIfCancellationRequested();
        var child = Process.Start(info) ?? throw new IOException("SV2 transport failed to start");
        var worker = new Sv2TransportProcess(child);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, worker.Stopped);
            timeout.CancelAfter(CommandTimeout);
            var hello = new byte[24];
            "MCSV2\0\x01\0"u8.CopyTo(hello);
            RandomNumberGenerator.Fill(hello.AsSpan(8));
            await worker.input.WriteAsync(hello, timeout.Token);
            await worker.input.FlushAsync(timeout.Token);
            var ready = new byte[28];
            await worker.output.ReadExactlyAsync(ready, timeout.Token);
            if(!hello.AsSpan().SequenceEqual(ready.AsSpan(0, 24)))
                throw new InvalidDataException("SV2 transport protocol mismatch");
            worker.InitialCertificateExpiry = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadUInt32LittleEndian(ready.AsSpan(24)));
            return worker;
        }
        catch
        {
            await worker.DisposeAsync();
            throw;
        }
    }

    internal async Task<Reply> ExchangeAsync(Command command, ulong connectionId, ReadOnlyMemory<byte> data,
        CancellationToken ct)
    {
        var validLength = command switch
        {
            Command.Open => connectionId == 0 && data.Length == 64,
            Command.Header => connectionId != 0 && data.Length == 22,
            Command.Chunk => connectionId != 0 && data.Length is >= 17 and <= 65535,
            Command.Encrypt => connectionId != 0 && data.Length is >= 6 and <= MaximumPayload + 6,
            Command.Inspect or Command.Refresh => connectionId == 0 && data.IsEmpty,
            Command.Close => connectionId != 0 && data.IsEmpty,
            _ => false,
        };
        if(!validLength)
            throw new ArgumentException("Invalid SV2 transport request");

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, Stopped);
        await commands.WaitAsync(waiting.Token);
        try
        {
            waiting.Token.ThrowIfCancellationRequested();
            // Once a command enters the pipe, consume its response even if its peer disconnects.
            // A partial request cannot be retried on this process generation.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Stopped);
            deadline.CancelAfter(CommandTimeout);
            try
            {
                if(command == Command.Open)
                    connectionId = checked(++lastConnection);
                var request = checked(++lastRequest);
                var record = new byte[21];
                record[0] = (byte) command;
                BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(1), connectionId);
                BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(9), request);
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(17), (uint) data.Length);
                await input.WriteAsync(record, deadline.Token);
                await input.WriteAsync(data, deadline.Token);
                await input.FlushAsync(deadline.Token);

                await output.ReadExactlyAsync(record, deadline.Token);
                var status = (Status) record[0];
                var length = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(17));
                if(BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(1)) != connectionId ||
                    BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(9)) != request ||
                    !IsValidResponse(command, status, length, data.Length))
                    throw new InvalidDataException("Invalid SV2 transport response");

                var body = new byte[length];
                await output.ReadExactlyAsync(body, deadline.Token);
                return new Reply(connectionId, status, body);
            }
            catch
            {
                Stop();
                throw;
            }
        }
        finally
        {
            commands.Release();
        }
    }

    internal sealed record CredentialStatus(bool CanAccept, DateTimeOffset? ExpiresAt);

    internal async Task<CredentialStatus> InspectCredentialsAsync(bool reload, CancellationToken ct)
    {
        var reply = await ExchangeAsync(reload ? Command.Refresh : Command.Inspect, 0,
            ReadOnlyMemory<byte>.Empty, ct);
        if(reply.Status != Status.Credentials || reply.Data[0] > 1)
            throw new InvalidDataException("Invalid transport credential status");
        var expiry = BinaryPrimitives.ReadUInt32LittleEndian(reply.Data.AsSpan(1));
        return new CredentialStatus(reply.Data[0] == 1, expiry == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(expiry));
    }

    private static bool IsValidResponse(Command command, Status status, uint length, int requestLength)
    {
        if(status == Status.Rejected)
            return length == 0;
        return (command, status) switch
        {
            (Command.Open, Status.Handshake) => length == 234,
            (Command.Header or Command.Chunk, Status.Need) => length == 4,
            (Command.Header or Command.Chunk, Status.Frame) => length is >= 6 and <= MaximumPayload + 6,
            (Command.Encrypt, Status.Wire) => length == requestLength + 16 + 16 * ((requestLength - 6 + 65518) / 65519),
            (Command.Inspect or Command.Refresh, Status.Credentials) => length == 5,
            (Command.Close, Status.Closed) => length == 0,
            _ => false,
        };
    }

    internal void Stop()
    {
        stopped.Cancel();
        try
        {
            if(!process.HasExited)
                process.Kill();
        }
        catch(InvalidOperationException) when(process.HasExited)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        Stop();
        await commands.WaitAsync();
        try
        {
            await process.WaitForExitAsync();
            process.Exited -= OnExit;
            input.Dispose();
            output.Dispose();
            process.Dispose();
        }
        finally
        {
            commands.Release();
        }
    }
}
