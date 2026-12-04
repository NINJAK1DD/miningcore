using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace Miningcore.Blockchain.Beam;

// Active assignments carry the Round reference. Reusing its height or node id
// after a rollback cannot resurrect an evicted assignment.
internal sealed class BeamProofHistory(int capacity = 65536, Action<ulong> approachingCapacity = null) : IDisposable
{
    internal sealed class Round(ulong height)
    {
        internal readonly ulong Height = height;
        internal readonly HashSet<string> Proofs = new();
        internal readonly HashSet<string> CreditedInputs = new();
        internal readonly DigestIndex Overflow = new();
        internal long CheckedGeneration = -1;
        internal string CheckedInput;
        internal bool Active = true;
    }

    private readonly Dictionary<ulong, Round> rounds = new();
    private readonly DigestIndex archivedInputs = new();
    private long generation;
    private bool disposed;

    internal static string Input(int variant, string input) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString($"{variant:x2}{input}")));
    internal static string Key(int variant, string input, string nonce, string solution) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString($"{variant:x2}{input}{nonce}{solution}")));

    internal Round Observe(ulong height, string input)
    {
        lock(rounds)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreach(var old in rounds.Values.Where(r => r.Height > height || height - r.Height >= 8).ToArray())
            {
                foreach(var credited in old.CreditedInputs) archivedInputs.Add(credited);
                if(old.CreditedInputs.Count > 0) generation++;
                old.Active = false;
                old.Overflow.Dispose();
                old.Proofs.Clear();
                old.CreditedInputs.Clear();
                rounds.Remove(old.Height);
            }
            // Never advertise previously credited work whose individual receipts
            // have been pruned. A different input on the replacement branch is fine.
            if(archivedInputs.Contains(input))
                throw new InvalidDataException("Beam daemon repeated retired physical work");
            if(!rounds.TryGetValue(height, out var round)) rounds.Add(height, round = new(height));
            return round;
        }
    }

    internal short Check(Round round, string input, string key, bool commit, bool candidate = false)
    {
        lock(rounds)
        {
            if(disposed || !round.Active) return BeamConstants.BeamRpcExpired;
            // An upstream may repeat an input at different heights. Evicting
            // one bucket must not reopen that input via a still-held worker job.
            if(round.CheckedGeneration != generation || round.CheckedInput != input)
            {
                if(archivedInputs.Contains(input)) return BeamConstants.BeamRpcExpired;
                round.CheckedGeneration = generation;
                round.CheckedInput = input;
            }
            if(rounds.Values.Any(x => x.Proofs.Contains(key) || x.Overflow.Contains(key)))
                return BeamConstants.BeamRpcDuplicateShare;
            if(!commit) return BeamConstants.BeamRpcShareAccepted; // Never skip candidate verification at capacity.
            if(round.Proofs.Count >= capacity)
            {
                if(!candidate) return BeamConstants.BeamRpcExpired;
                round.Overflow.Add(key); // exact, atomic with credit, without growing the hot proof set
            }
            else
            {
                round.Proofs.Add(key);
                if(round.Proofs.Count == Math.Max(1, capacity * 4 / 5)) approachingCapacity?.Invoke(round.Height);
            }
            round.CreditedInputs.Add(input);
            return BeamConstants.BeamRpcShareAccepted;
        }
    }

    public void Dispose()
    {
        lock(rounds)
        {
            disposed = true;
            archivedInputs.Dispose();
            foreach(var round in rounds.Values) round.Overflow.Dispose();
            rounds.Clear();
        }
    }

    // Lazy process-private scratch index. One 40-byte record per retired credited
    // puzzle or overflow candidate, not per ordinary share. Fixed-size bucket heads;
    // collisions compare the full digest. Called under the history lock.
    internal sealed class DigestIndex : IDisposable
    {
        private FileStream file;
        private long[] heads;
        internal bool Contains(string key) => file != null && Find(Convert.FromHexString(key));
        private bool Find(byte[] digest)
        {
            Span<byte> record = stackalloc byte[40];
            for(var pos = heads[Bucket(digest)]; pos != 0; pos = BinaryPrimitives.ReadInt64LittleEndian(record))
            {
                file.Position = pos - 1;
                file.ReadExactly(record);
                if(record[8..].SequenceEqual(digest)) return true;
            }
            return false;
        }
        private static int Bucket(byte[] digest) => BinaryPrimitives.ReadUInt16LittleEndian(digest);
        internal void Add(string key)
        {
            var digest = Convert.FromHexString(key);
            if(file == null)
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
                    Share = FileShare.None, Options = FileOptions.DeleteOnClose | FileOptions.RandomAccess };
                if(!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
                heads = new long[65536];
            }
            if(Find(digest)) return;
            var bucket = Bucket(digest);
            Span<byte> record = stackalloc byte[40];
            BinaryPrimitives.WriteInt64LittleEndian(record, heads[bucket]);
            digest.CopyTo(record[8..]);
            var pos = file.Seek(0, SeekOrigin.End);
            file.Write(record);
            heads[bucket] = pos + 1;
        }
        public void Dispose() => file?.Dispose();
    }
}
