using System.Numerics;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Miningcore.Stratum.V2;
using NBitcoin;
using static Miningcore.Stratum.V2.Sv2MiningWire;

namespace Miningcore.Blockchain.Bitcoin;

// All channel mutations and wire writes have a single owner. The template
// subscription signals changes; it never calls into a connection or queues jobs.
internal sealed class BitcoinSv2Session(BitcoinJobManager manager, Sv2Connection connection,
    string peer, Func<Share, Func<Task>, Task> admit)
{
    private static readonly TimeSpan ioTimeout = TimeSpan.FromSeconds(5);
    internal static readonly uint256 Target = uint256.Parse("00000" + new string('f', 59));
    private static readonly double difficulty = (double) BitcoinConstants.Diff1 /
        (double) new BigInteger(Target.ToBytes(), isUnsigned: true);
    private readonly Dictionary<uint, StandardChannel> channels = new();
    private static long nextChannel;
    private uint nextJob;
    private readonly HashSet<uint> openRequests = new();
    private int rejected;

    private sealed record HeaderPrefix(string PreviousHash, string Root, uint Version, uint Bits);

    private sealed class StandardChannel(uint id, string miner, string worker, string nonce)
    {
        internal readonly uint Id = id;
        internal readonly string Miner = miner, Worker = worker, Nonce = nonce;
        internal BitcoinJob Job;
        internal uint JobId;
        internal HeaderPrefix Header;
        internal uint? LastSequence;
        internal readonly HashSet<(HeaderPrefix Header, uint Time, uint Nonce)> Accepted = new();
    }

    internal async Task RunAsync(Sv2Connection.Frame setup, CancellationToken ct)
    {
        var response = Negotiate(setup);
        await SendAsync(response, ct);
        if(response.Message != 1)
            return;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lifetime.Token;
        var changes = System.Threading.Channels.Channel.CreateBounded<bool>(1);
        using var subscription = manager.Jobs.Subscribe(_ => changes.Writer.TryWrite(true),
            ex => changes.Writer.TryComplete(ex), () => changes.Writer.TryComplete());
        var change = changes.Reader.WaitToReadAsync(token).AsTask();
        Task<Sv2Connection.Frame> read = null;
        try
        {
            while(true)
            {
                read ??= connection.ReceiveAsync(TimeSpan.FromSeconds(channels.Count == 0 ? 30 : 120),
                    ioTimeout, token);
                await Task.WhenAny(read, change);
                if(change.IsCompleted)
                {
                    if(!await change)
                        return;
                    changes.Reader.TryRead(out _);
                    foreach(var channel in channels.Values)
                        await PublishJobAsync(channel, token);
                    change = changes.Reader.WaitToReadAsync(token).AsTask();
                }
                if(read.IsCompleted)
                {
                    await HandleAsync(await read, token);
                    read = null;
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            if(read != null && !read.IsCompletedSuccessfully)
            {
                try { await read; }
                catch(Exception) when(token.IsCancellationRequested) { }
            }
        }
    }

    private Task SendAsync(Sv2Connection.Frame message, CancellationToken ct) =>
        connection.SendAsync(message, ioTimeout, ct);

    private async Task HandleAsync(Sv2Connection.Frame frame, CancellationToken ct)
    {
        switch(frame.Extension, frame.Message)
        {
            case (0, 0x10):
                await OpenAsync(frame, ct);
                break;
            case (Channel, 0x16):
                await UpdateAsync(frame, ct);
                break;
            case (Channel, 0x18):
                using(var reader = Read(frame, 260))
                {
                    var id = reader.ReadUInt32();
                    String(reader);
                    End(reader);
                    if(!channels.Remove(id))
                        throw new InvalidDataException("Unknown SV2 channel");
                }
                break;
            case (Channel, 0x1a):
                await SubmitAsync(frame, ct);
                break;
            default:
                throw new InvalidDataException("Unexpected SV2 message");
        }
    }

    private async Task OpenAsync(Sv2Connection.Frame frame, CancellationToken ct)
    {
        using var reader = Read(frame, 296);
        var request = reader.ReadUInt32();
        if(openRequests.Count >= 32 || !openRequests.Add(request))
            throw new InvalidDataException("Duplicate or exhausted SV2 channel request ID");
        var identity = String(reader).Split('.', 2);
        var rate = reader.ReadSingle();
        var max = new uint256(Bytes(reader, 32));
        End(reader);
        var miner = identity[0];
        var worker = identity.Length == 2 ? identity[1] : string.Empty;
        var error = channels.Count >= 8 ? "max-channel-count-reached" :
            !float.IsFinite(rate) || rate < 0 ? "invalid-nominal-hashrate" :
            max < Target ? "max-target-out-of-range" : null;
        if(error == null && (miner.Length is 0 or > 128 || !miner.All(char.IsAsciiLetterOrDigit) ||
            worker.Length > 64 || worker.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') ||
            !await manager.ValidateAddressAsync(miner, ct)))
            error = "unknown-user";
        if(error != null)
        {
            await SendAsync(Frame(0, 0x12, w => { w.Write(request); Error(w, error); }), ct);
            return;
        }
        var channel = new StandardChannel(checked((uint) Interlocked.Increment(ref nextChannel)),
            miner, worker, manager.AllocateStandardCoinbaseNonce());
        channels.Add(channel.Id, channel);
        await SendAsync(Frame(0, 0x11, w =>
        {
            w.Write(request);
            w.Write(channel.Id);
            w.Write(Target.ToBytes());
            WriteBytes(w, channel.Nonce.HexToByteArray());
            w.Write(0u); // reserved group ID, disjoint from all standard IDs
        }), ct);
        await PublishJobAsync(channel, ct);
    }

    private async Task UpdateAsync(Sv2Connection.Frame frame, CancellationToken ct)
    {
        using var reader = Read(frame, 40);
        var id = reader.ReadUInt32();
        var rate = reader.ReadSingle();
        var max = new uint256(Bytes(reader, 32));
        End(reader);
        var error = !channels.ContainsKey(id) ? "invalid-channel-id" :
            !float.IsFinite(rate) || rate < 0 ? "invalid-nominal-hashrate" :
            max < Target ? "max-target-out-of-range" : null;
        if(error != null)
            await SendAsync(Frame(Channel, 0x17, w => { w.Write(id); Error(w, error); }), ct);
        else
            await SendAsync(Frame(Channel, 0x21, w => { w.Write(id); w.Write(Target.ToBytes()); }), ct);
    }

    private async Task PublishJobAsync(StandardChannel channel, CancellationToken ct)
    {
        var job = manager.GetJobForStratum();
        if(job == null || ReferenceEquals(channel.Job, job))
            return;
        var template = job.BlockTemplate;
        var root = job.StandardMerkleRoot(channel.Nonce);
        var bits = Convert.ToUInt32(template.Bits, 16);
        var id = checked(++nextJob);
        await SendAsync(Frame(Channel, 0x15, w =>
        {
            w.Write(channel.Id);
            w.Write(id);
            w.Write((byte) 0); // future until activated by SetNewPrevHash
            w.Write(template.Version);
            w.Write(root);
        }), ct);
        await SendAsync(Frame(Channel, 0x20, w =>
        {
            w.Write(channel.Id);
            w.Write(id);
            w.Write(uint256.Parse(template.PreviousBlockhash).ToBytes());
            w.Write(template.CurTime);
            w.Write(bits);
        }), ct);
        channel.Job = job;
        channel.JobId = id;
        channel.Header = new(template.PreviousBlockhash, Convert.ToHexString(root), template.Version, bits);
    }

    private async Task SubmitAsync(Sv2Connection.Frame frame, CancellationToken ct)
    {
        using var reader = Read(frame, 24);
        var id = reader.ReadUInt32();
        var sequence = reader.ReadUInt32();
        var jobId = reader.ReadUInt32();
        var nonce = reader.ReadUInt32();
        var time = reader.ReadUInt32();
        var version = reader.ReadUInt32();
        End(reader);
        try
        {
            if(!channels.TryGetValue(id, out var channel))
                throw new StratumException(StratumError.Other, "invalid-channel-id");
            if(channel.LastSequence.HasValue && sequence != unchecked(channel.LastSequence.Value + 1))
                throw new StratumException(StratumError.Other, "invalid-sequence-number");
            channel.LastSequence = sequence;
            var job = channel.Job;
            if(job == null || jobId != channel.JobId || !ReferenceEquals(job, manager.GetJobForStratum()))
                throw new StratumException(StratumError.JobNotFound, "stale-share");
            var proof = (channel.Header, time, nonce);
            if(channel.Accepted.Contains(proof))
                throw new StratumException(StratumError.DuplicateShare, "duplicate-share");
            // Never evict a valid proof and admit its replay. A reconnect gets a fresh coinbase.
            if(channel.Accepted.Count >= 4096)
                throw new InvalidDataException("SV2 accepted proof budget exhausted");
            var (share, blockHex) = job.ProcessStandardShare(channel.Nonce, time, nonce, version, Target, difficulty);
            channel.Accepted.Add(proof);
            var candidate = share.IsBlockCandidate;
            await manager.CompleteShareAsync(job, share, blockHex, peer, channel.Miner, channel.Worker, "SV2", ct);
            if(candidate && !share.IsBlockCandidate)
                throw new StratumException(StratumError.JobNotFound, "stale-share");
            await admit(share, () => SendAsync(Frame(Channel, 0x1c, w =>
            {
                w.Write(id);
                w.Write(sequence);
                w.Write(1u);
                w.Write((ulong) share.Difficulty); // U64 wire work, fractional regtest credit stays in accounting
            }), ct));
        }
        catch(StratumException ex)
        {
            await SendAsync(Frame(Channel, 0x1d, w => { w.Write(id); w.Write(sequence); Error(w, ex.Message); }), ct);
            if(++rejected >= 64)
                throw new InvalidDataException("SV2 rejected share budget exhausted");
        }
    }
}
