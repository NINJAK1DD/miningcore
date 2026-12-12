using System.Security.Cryptography;
using System.Buffers.Binary;

namespace Miningcore.Blockchain.Beam;

internal sealed class RetiredBeamPuzzleException() : Exception("Beam upstream repeated retired credited work") { }
internal sealed class BeamAdmissionRefusedException(bool ledgerChanged=false) : InvalidOperationException("Beam durable intake unavailable; no work admitted")
{
    internal bool LedgerChanged { get; }=ledgerChanged;
}
internal sealed class BeamArchiveFullException(bool firstRefusal) : Exception("Beam replay archive capacity reached")
{
    internal bool FirstRefusal { get; } = firstRefusal;
}

// Active assignments carry the Round reference. Reusing its height or node id
// after a rollback cannot resurrect an evicted assignment.
internal sealed class BeamProofHistory(int capacity = 65536, Action<ulong> approachingCapacity = null,
    Action<ulong> prefixExhausted = null, int archiveCapacity = 1 << 20, int candidateCapacity = 65536,
    Action archivePressure = null, Action<ulong> candidatePressure = null) : IDisposable
{
    internal const short CandidateCapacityRejected = -32768; // internal only; mapped to native code 2
    private const ulong ReplayHorizon = 1440;
    internal readonly record struct Puzzle(ulong A, ulong B, ulong C, ulong D);
    internal sealed class Round(ulong height)
    {
        internal readonly ulong Height = height;
        internal readonly HashSet<string> Proofs = new();
        internal readonly Dictionary<Puzzle, int> CreditedInputs = new();
        internal readonly Dictionary<Puzzle, ArchiveEntry> RetiredInputs = new();
        internal readonly HashSet<string> Overflow = new();
        internal readonly Dictionary<string, int> OrdinaryByPrefix = new(StringComparer.OrdinalIgnoreCase);
        internal bool WarnedPrefix;
        internal bool Active = true;
    }

    private readonly Dictionary<ulong, Round> rounds = new();
    internal sealed class ArchiveEntry(ulong height)
    {
        internal readonly ulong Height = height;
        internal long Proofs;
    }
    private readonly Dictionary<Puzzle, ArchiveEntry> archivedInputs = new();
    private readonly SortedDictionary<ulong, HashSet<Puzzle>> archivedByHeight = new();
    private ulong explorerTip;
    private bool warnedArchive;
    private bool refusingWork;
    private bool disposed;

    private bool BeyondHorizon(ulong height) => explorerTip > height && explorerTip - height > ReplayHorizon;

    internal void ObserveExplorerTip(ulong height)
    {
        lock(rounds)
        {
            explorerTip = height;
            while(archivedByHeight.Count != 0)
            {
                var oldest = archivedByHeight.First();
                if(!BeyondHorizon(oldest.Key)) break;
                foreach(var puzzle in oldest.Value) archivedInputs.Remove(puzzle);
                archivedByHeight.Remove(oldest.Key);
            }
            if((long) archivedInputs.Count * 5 < (long) archiveCapacity * 4) warnedArchive = false;
        }
    }

    internal static Puzzle Input(int variant, string input)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Convert.FromHexString($"{variant:x2}{input}"), digest);
        return new(BinaryPrimitives.ReadUInt64BigEndian(digest), BinaryPrimitives.ReadUInt64BigEndian(digest[8..]),
            BinaryPrimitives.ReadUInt64BigEndian(digest[16..]), BinaryPrimitives.ReadUInt64BigEndian(digest[24..]));
    }
    internal static string Key(int variant, string input, string nonce, string solution) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString($"{variant:x2}{input}{nonce}{solution}")));

    internal Round Observe(ulong height, Puzzle input)
    {
        lock(rounds)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var retiring = rounds.Values.Where(r => r.Height > height || height - r.Height >= 8).ToArray();
            if(archivedInputs.ContainsKey(input) || retiring.Any(r => r.CreditedInputs.ContainsKey(input)))
                throw new RetiredBeamPuzzleException();
            // Count physical inputs, not aliases. Protect each until its newest credited height ages out.
            var additions = new Dictionary<Puzzle, ulong>();
            foreach(var old in retiring)
                foreach(var puzzle in old.CreditedInputs.Keys)
                    if(!archivedInputs.ContainsKey(puzzle) && !additions.ContainsKey(puzzle))
                    {
                        var newest = rounds.Values.Where(r => r.CreditedInputs.ContainsKey(puzzle)).Max(r => r.Height);
                        if(!BeyondHorizon(newest)) additions.Add(puzzle, newest);
                    }
            var projected = (long) archivedInputs.Count + additions.Count;
            if(!warnedArchive && projected * 5 >= (long) archiveCapacity * 4)
            {
                warnedArchive = true;
                archivePressure?.Invoke();
            }
            if(projected > archiveCapacity)
            {
                var first = !refusingWork;
                refusingWork = true;
                throw new BeamArchiveFullException(first);
            }
            refusingWork = false;
            foreach(var (puzzle, newest) in additions)
            {
                if(!archivedByHeight.TryGetValue(newest, out var bucket))
                    archivedByHeight.Add(newest, bucket = new());
                bucket.Add(puzzle);
                var entry = new ArchiveEntry(newest);
                archivedInputs.Add(puzzle,entry);
                foreach(var alias in rounds.Values.Where(r => r.CreditedInputs.ContainsKey(puzzle)))
                {
                    alias.RetiredInputs[puzzle] = entry;
                    entry.Proofs += alias.CreditedInputs[puzzle];
                }
            }
            foreach(var old in retiring)
            {
                old.Active = false;
                old.Overflow.Clear();
                old.OrdinaryByPrefix.Clear();
                old.Proofs.Clear();
                old.CreditedInputs.Clear();
                rounds.Remove(old.Height);
            }
            if(!rounds.TryGetValue(height, out var round)) rounds.Add(height, round = new(height));
            return round;
        }
    }

    internal short Check(Round round, Puzzle input, string key, bool commit, bool candidate = false, string workerPrefix = null)
    {
        lock(rounds)
        {
            if(disposed || !round.Active) return BeamConstants.BeamRpcExpired;
            // An upstream may repeat an input at different heights. Evicting
            // one bucket must not reopen that input via a still-held worker job.
            if(archivedInputs.ContainsKey(input)) return BeamConstants.BeamRpcExpired;
            foreach(var active in rounds.Values)
                if(active.Proofs.Contains(key) || active.Overflow.Contains(key))
                    return BeamConstants.BeamRpcDuplicateShare;
            if(!commit) return BeamConstants.BeamRpcShareAccepted; // Never skip candidate verification at capacity.
            var prefix = workerPrefix ?? string.Empty;
            var used = round.OrdinaryByPrefix.GetValueOrDefault(prefix);
            if(round.Proofs.Count >= capacity || used >= Math.Max(1, capacity / 16))
            {
                if(!candidate)
                {
                    if(!round.WarnedPrefix && round.Proofs.Count < capacity)
                    {
                        round.WarnedPrefix = true;
                        prefixExhausted?.Invoke(round.Height);
                    }
                    return BeamConstants.BeamRpcCapacityRejected;
                }
                if(round.Overflow.Count >= candidateCapacity) return CandidateCapacityRejected;
                round.Overflow.Add(key); // independent of ordinary capacity; only verified winners
                if(round.Overflow.Count == candidateCapacity) candidatePressure?.Invoke(round.Height);
            }
            else
            {
                round.Proofs.Add(key);
                round.OrdinaryByPrefix[prefix] = used + 1;
                if(round.Proofs.Count == Math.Max(1, capacity * 4 / 5)) approachingCapacity?.Invoke(round.Height);
            }
            round.CreditedInputs[input] = round.CreditedInputs.GetValueOrDefault(input) + 1;
            return BeamConstants.BeamRpcShareAccepted;
        }
    }

    // Caller owns a one-shot release. An uncertain commit never releases its reservation.
    internal void ReleaseUnadmitted(Round round, Puzzle input, string key, string workerPrefix)
    {
        lock(rounds)
        {
            if(disposed) return;
            if(round.Active)
            {
                if(!round.Overflow.Remove(key))
                {
                    if(!round.Proofs.Remove(key)) return;
                    var prefix = workerPrefix ?? string.Empty;
                    if(--round.OrdinaryByPrefix[prefix] == 0) round.OrdinaryByPrefix.Remove(prefix);
                }
                if(--round.CreditedInputs[input] == 0) round.CreditedInputs.Remove(input);
            }
            if(round.RetiredInputs.TryGetValue(input,out var entry) &&
                archivedInputs.GetValueOrDefault(input) == entry && --entry.Proofs == 0)
            {
                archivedInputs.Remove(input);
                var bucket = archivedByHeight[entry.Height];
                bucket.Remove(input);
                if(bucket.Count == 0) archivedByHeight.Remove(entry.Height);
            }
        }
    }

    public void Dispose()
    {
        lock(rounds)
        {
            disposed = true;
            archivedInputs.Clear();
            archivedByHeight.Clear();
            foreach(var round in rounds.Values)
            {
                round.Active = false;
                round.Proofs.Clear();
                round.CreditedInputs.Clear();
                round.Overflow.Clear();
                round.OrdinaryByPrefix.Clear();
            }
            rounds.Clear();
        }
    }
}
