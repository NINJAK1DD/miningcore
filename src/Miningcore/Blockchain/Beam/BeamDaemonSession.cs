using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using Miningcore.Blockchain.Beam.StratumRequests;
using Miningcore.Blockchain.Beam.StratumResponses;
using Miningcore.Stratum;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Miningcore.Blockchain.Beam;

// Beam assigns a nonce prefix to a TCP login, and uses the job id (not a unique
// request id) for solution replies. Never move a solution to a replacement socket.
internal sealed class BeamDaemonSession(TcpClient client) : IDisposable
{
    internal enum Outcome { Unknown, Rejected, Accepted }
    internal BeamLoginResponse Login { get; private set; }
    private readonly SemaphoreSlim sender = new(1, 1);
    private readonly object gate = new();
    private TaskCompletionSource<Outcome> pending;
    private string pendingId;
    private bool closed;

    internal string WorkerPrefix(string workerSuffix)
    {
        var prefix = Login?.Nonceprefix ?? "";
        // beam-node's noncePrefixDigits is 0..6 hex digits, including odd lengths.
        return prefix + (prefix.Length % 2 == 0 ? "" : "0") + workerSuffix;
    }

    internal async Task RunAsync(object login, Action<string> publish, CancellationToken ct)
    {
        var stream = client.GetStream();
        await WriteAsync(login, ct);
        var reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            while(true)
            {
                var read = await reader.ReadAsync(ct);
                var buffer = read.Buffer;
                while(buffer.PositionOf((byte)'\n') is { } end)
                {
                    var frame = buffer.Slice(0, end);
                    if(frame.Length > 16384) throw new InvalidDataException("Oversized Beam daemon frame");
                    var text = Encoding.UTF8.GetString(frame.ToArray()).TrimEnd('\r');
                    buffer = buffer.Slice(buffer.GetPosition(1, end));
                    if(text.Length != 0) Receive(text, publish);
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

    internal async Task<Outcome> SubmitAsync(string id, string nonce, string solution, TimeSpan timeout)
    {
        using var limit = new CancellationTokenSource(timeout);
        try { await sender.WaitAsync(limit.Token); }
        catch(OperationCanceledException) { return Outcome.Unknown; }
        try
        {
            var reply = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock(gate)
            {
                if(closed || Login == null) return Outcome.Unknown;
                pending = reply;
                pendingId = id;
            }
            // Upstream compares the prefix as text. Preserve its casing without
            // changing any of the eight nonce bytes validated by BeamHash.
            var prefix = Login.Nonceprefix ?? "";
            if(!nonce.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return Outcome.Rejected;
            await WriteAsync(new BeamSubmitRequest { Id = id, Nonce = prefix + nonce[prefix.Length..], Output = solution }, limit.Token);
            return await reply.Task.WaitAsync(limit.Token);
        }
        catch(Exception ex) when(ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // A late reply for this job id must never acknowledge a later candidate.
            Dispose();
            return Outcome.Unknown;
        }
        finally { lock(gate) pending = null; sender.Release(); }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(closed) return;
            closed = true;
            pending?.TrySetResult(Outcome.Unknown);
        }
        client.Dispose();
    }
}
