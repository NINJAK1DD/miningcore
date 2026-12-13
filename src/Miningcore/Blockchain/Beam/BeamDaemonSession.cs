using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using Miningcore.Blockchain.Beam.StratumRequests;
using Miningcore.Blockchain.Beam.StratumResponses;
using Miningcore.Stratum;
using Miningcore.Mining;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Miningcore.Blockchain.Beam;

// Beam assigns a nonce prefix to a TCP login, and uses the job id (not a unique
// request id) for solution replies. Never move a solution to a replacement socket.
internal sealed class BeamDaemonSession(TcpClient client, Action<BeamDaemonSession> retire = null,
    TimeProvider time = null) : IDisposable
{
    internal enum Outcome { NotSent, Unknown, Rejected, Accepted }
    internal BeamLoginResponse Login { get; private set; }
    private readonly SemaphoreSlim sender = new(1, 1);
    private readonly object gate = new();
    private TaskCompletionSource<Outcome> pending;
    private string pendingId;
    private bool closed;
    private long retiredTicks;
    internal bool IsClosed => Volatile.Read(ref closed);
    private readonly TimeProvider time = time ?? TimeProvider.System;
    internal bool Admits(ShareReceipt? received) => !IsClosed ||
        (received is { } stamp && ReferenceEquals(stamp.Clock, time) &&
            stamp.Timestamp < Volatile.Read(ref retiredTicks));

    internal string WorkerPrefix(string workerSuffix)
    {
        var prefix = Login?.Nonceprefix ?? "";
        // beam-node's noncePrefixDigits is 0..6 hex digits, including odd lengths.
        return prefix + (prefix.Length % 2 == 0 ? "" : "0") + workerSuffix;
    }

    internal async Task RunAsync(object login, Action<string> publish, CancellationToken ct, TimeSpan? startupTimeout = null,
        Func<bool> usable = null)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(startupTimeout ?? TimeSpan.FromSeconds(15));
        var stream = client.GetStream();
        await WriteAsync(login, startup.Token);
        var reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            while(true)
            {
                var read = await reader.ReadAsync(startup.Token);
                var buffer = read.Buffer;
                while(buffer.PositionOf((byte)'\n') is { } end)
                {
                    var frame = buffer.Slice(0, end);
                    if(frame.Length > 16384) throw new InvalidDataException("Oversized Beam daemon frame");
                    var text = Encoding.UTF8.GetString(frame.ToArray()).TrimEnd('\r');
                    buffer = buffer.Slice(buffer.GetPosition(1, end));
                    if(text.Length != 0) Receive(text, json =>
                    {
                        publish(json); // Invalid work retires this session.
                        if(!IsClosed && (usable?.Invoke() ?? true)) startup.CancelAfter(Timeout.InfiniteTimeSpan);
                    });
                }
                if(buffer.Length > 16384) throw new InvalidDataException("Oversized Beam daemon frame");
                reader.AdvanceTo(buffer.Start, buffer.End);
                if(read.IsCompleted) break;
            }
        }
        finally { Dispose(); await reader.CompleteAsync(); }
    }

    private void Receive(string text, Action<string> publish)
    {
        var msg = JObject.Parse(text);
        var method = (string)msg["method"];
        var id = msg["id"]?.Type == JTokenType.String ? (string)msg["id"] : null;
        if(Login == null)
        {
            if(method != "result" || id != "login" || msg["code"]?.Type != JTokenType.Integer || (int)msg["code"] != 0)
                throw new InvalidDataException("Beam daemon login not acknowledged");
            var result = msg.ToObject<BeamLoginResponse>();
            if(result.Nonceprefix is { Length: > 0 } prefix && (prefix.Length > 6 || !ProofHex.IsHex(prefix)))
                throw new InvalidDataException("Invalid Beam daemon nonce prefix");
            Login = result;
        }
        else if(method == "job" && !string.IsNullOrEmpty(id)) publish(text);
        else if(method == "result")
        {
            lock(gate)
                if(pending != null && pendingId == id)
                    pending.TrySetResult(msg["code"]?.Type == JTokenType.Integer ? (int)msg["code"] switch {
                        1 => Outcome.Accepted, 2 or 3 => Outcome.Rejected, _ => Outcome.Unknown
                    } : Outcome.Unknown);
        }
    }

    private Task WriteAsync(object request, CancellationToken ct) => client.GetStream().WriteAsync(
        Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(request) + "\n"), ct).AsTask();

    internal Task<Outcome> SubmitAsync(string id, string nonce, string solution, TimeSpan timeout) =>
        SubmitCoreAsync(id, nonce, solution, timeout);

    internal Task<Outcome> SubmitLateAsync(string id, string nonce, string solution, TimeSpan timeout,
        object workGate, Func<bool> admitWrite, Func<bool> stillWritable, Messaging.IMessageBus bus, Share share) =>
        SubmitCoreAsync(id, nonce, solution, timeout, workGate, admitWrite,
            () => BeamDeferredCredit.PersistIntentAsync(bus, share, nonce, solution), stillWritable);

    internal Task<Outcome> SubmitCurrentAsync(string id, string nonce, string solution, TimeSpan timeout,
        object workGate, Func<bool> stillWritable, Messaging.IMessageBus bus, Share share) =>
        SubmitCoreAsync(id, nonce, solution, timeout, workGate, () => true,
            () => BeamDeferredCredit.PersistCurrentAsync(bus, share, nonce, solution), stillWritable);

    private async Task<Outcome> SubmitCoreAsync(string id, string nonce, string solution, TimeSpan timeout,
        object workGate = null, Func<bool> admitWrite = null, Func<Task> prepare = null, Func<bool> stillWritable = null)
    {
        using var limit = new CancellationTokenSource(timeout);
        bool ownsSender = false;
        var writeAttempted = false;
        var preparing = false;
        try
        {
            var reply = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Upstream compares the prefix as text. Preserve its casing without
            // changing any of the eight nonce bytes validated by BeamHash.
            ValueTask write;
            if(prepare != null)
            {
                // Do not reserve a proof behind an already outstanding frame:
                // a job replacement while that reply is pending may expire it.
                try { await sender.WaitAsync(limit.Token); }
                catch(OperationCanceledException) { return Outcome.NotSent; }
                try
                {
                    lock(workGate ?? gate)
                    lock(gate)
                    {
                        if(closed || Login == null || limit.IsCancellationRequested ||
                           !nonce.StartsWith(Login.Nonceprefix ?? "", StringComparison.OrdinalIgnoreCase) ||
                           admitWrite?.Invoke() != true) return Outcome.NotSent;
                    }
                }
                finally { sender.Release(); }
                // Reserve the proof, not the socket. A slow recorder must not
                // monopolize the sole upstream reply slot.
                preparing = true;
                var preparation = prepare();
                _ = preparation.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                try { await preparation.WaitAsync(limit.Token); }
                catch(OperationCanceledException) when(limit.IsCancellationRequested) { return Outcome.NotSent; }
                preparing = false;
            }
            try { await sender.WaitAsync(limit.Token); ownsSender = true; }
            catch(OperationCanceledException) { return Outcome.NotSent; }
            // Same order as job publication. Never hold either lock while waiting for the peer.
            lock(workGate ?? gate)
            lock(gate)
            {
                if(closed || Login == null || limit.IsCancellationRequested) return Outcome.NotSent;
                var prefix = Login.Nonceprefix ?? "";
                if(!nonce.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return Outcome.NotSent;
                var data = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new BeamSubmitRequest {
                    Id = id, Nonce = prefix + nonce[prefix.Length..], Output = solution }) + "\n");
                var stream = client.GetStream();
                if(prepare != null && stillWritable?.Invoke() != true) return Outcome.NotSent;
                pending = reply;
                pendingId = id;
                writeAttempted = true; // even a failed write may have sent a partial frame
                write = stream.WriteAsync(data, limit.Token);
            }
            await write;
            return await reply.Task.WaitAsync(limit.Token);
        }
        catch(Exception ex) when(!preparing && ex is (IOException or SocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException))
        {
            // A late reply for this job id must never acknowledge a later candidate.
            Dispose();
            return writeAttempted ? Outcome.Unknown : Outcome.NotSent;
        }
        finally { if(ownsSender) { lock(gate) pending = null; sender.Release(); } }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(closed) return;
            Volatile.Write(ref retiredTicks, time.GetTimestamp());
            Volatile.Write(ref closed, true);
            pending?.TrySetResult(Outcome.Unknown);
        }
        try { client.Dispose(); }
        finally { retire?.Invoke(this); }
    }
}
