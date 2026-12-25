using System.Buffers.Binary;
using System.Net.Sockets;

namespace Miningcore.Stratum.V2;

internal sealed class Sv2Connection : IAsyncDisposable
{
    private readonly Sv2TransportProcess worker;
    private readonly NetworkStream stream;
    private readonly ulong id;
    private readonly CancellationTokenSource closed;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly object abortGate = new();
    private readonly CancellationToken shutdown;
    private bool aborted;
    private int reading;
    private int disposed;

    internal sealed record Frame(ushort Extension, byte Message, ReadOnlyMemory<byte> Payload);

    private Sv2Connection(Sv2TransportProcess worker, NetworkStream stream, ulong id, CancellationToken lifetime)
    {
        this.worker = worker;
        this.stream = stream;
        this.id = id;
        closed = CancellationTokenSource.CreateLinkedTokenSource(lifetime, worker.Stopped);
        shutdown = closed.Token;
    }

    internal static async Task<Sv2Connection> AcceptAsync(Sv2TransportProcess worker, Socket socket,
        TimeSpan handshakeTimeout, CancellationToken lifetime)
    {
        var stream = new NetworkStream(socket, ownsSocket: true);
        Sv2Connection connection = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime, worker.Stopped);
            timeout.CancelAfter(handshakeTimeout);
            var act = new byte[64];
            await stream.ReadExactlyAsync(act, timeout.Token);
            var result = await worker.ExchangeAsync(Sv2TransportProcess.Command.Open, 0, act, timeout.Token);
            if(result.Status != Sv2TransportProcess.Status.Handshake)
                throw new InvalidDataException("SV2 handshake rejected");

            connection = new Sv2Connection(worker, stream, result.ConnectionId, lifetime);
            await stream.WriteAsync(result.Data, timeout.Token);
            return connection;
        }
        catch
        {
            if(connection != null)
                await connection.DisposeAsync();
            else
                stream.Dispose();
            throw;
        }
    }

    internal async Task<Frame> ReceiveAsync(TimeSpan idleTimeout, TimeSpan readTimeout, CancellationToken ct)
    {
        if(Interlocked.Exchange(ref reading, 1) != 0)
            throw new InvalidOperationException("SV2 frame reads must be serialized");

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown, ct);
            deadline.CancelAfter(idleTimeout);
            var header = new byte[22];
            await stream.ReadExactlyAsync(header.AsMemory(0, 1), deadline.Token);
            deadline.CancelAfter(readTimeout);
            await stream.ReadExactlyAsync(header.AsMemory(1), deadline.Token);
            var reply = await worker.ExchangeAsync(Sv2TransportProcess.Command.Header, id, header, deadline.Token);
            while(reply.Status == Sv2TransportProcess.Status.Need)
            {
                var count = BinaryPrimitives.ReadUInt32LittleEndian(reply.Data);
                if(count is < 17 or > 65535)
                    throw new InvalidDataException("Invalid SV2 chunk request");
                var chunk = new byte[count];
                await stream.ReadExactlyAsync(chunk, deadline.Token);
                reply = await worker.ExchangeAsync(Sv2TransportProcess.Command.Chunk, id, chunk, deadline.Token);
            }

            if(reply.Status != Sv2TransportProcess.Status.Frame)
                throw new InvalidDataException("SV2 frame rejected");
            var data = reply.Data;
            if(data.Length < 6 || (data[3] | data[4] << 8 | data[5] << 16) != data.Length - 6)
                throw new InvalidDataException("Invalid SV2 frame boundary");
            return new Frame(BinaryPrimitives.ReadUInt16LittleEndian(data), data[2], data.AsMemory(6));
        }
        catch
        {
            Abort();
            throw;
        }
        finally
        {
            Volatile.Write(ref reading, 0);
        }
    }

    internal async Task SendAsync(Frame frame, TimeSpan timeout, CancellationToken ct)
    {
        if(frame.Payload.Length > Sv2TransportProcess.MaximumPayload)
            throw new ArgumentOutOfRangeException(nameof(frame));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown);
        deadline.CancelAfter(timeout);
        await writer.WaitAsync(deadline.Token);
        try
        {
            var bytes = new byte[6 + frame.Payload.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, frame.Extension);
            bytes[2] = frame.Message;
            bytes[3] = (byte) frame.Payload.Length;
            bytes[4] = (byte) (frame.Payload.Length >> 8);
            bytes[5] = (byte) (frame.Payload.Length >> 16);
            frame.Payload.CopyTo(bytes.AsMemory(6));
            var reply = await worker.ExchangeAsync(Sv2TransportProcess.Command.Encrypt, id, bytes, deadline.Token);
            if(reply.Status != Sv2TransportProcess.Status.Wire)
                throw new InvalidDataException("SV2 outgoing frame rejected");
            await stream.WriteAsync(reply.Data, deadline.Token);
        }
        catch
        {
            Abort();
            throw;
        }
        finally
        {
            writer.Release();
        }
    }

    private void Abort()
    {
        lock(abortGate)
        {
            if(aborted)
                return;
            aborted = true;
            closed.Cancel();
            stream.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        Abort();
        try
        {
            if(!worker.Stopped.IsCancellationRequested)
                await worker.ExchangeAsync(Sv2TransportProcess.Command.Close, id, ReadOnlyMemory<byte>.Empty, worker.Stopped);
        }
        catch(Exception) when(worker.Stopped.IsCancellationRequested)
        {
            // Process exit already invalidated every session.
        }
        finally
        {
            closed.Dispose();
        }
    }
}
