using System.Security.Cryptography;

namespace Miningcore.Blockchain.Beam;

// Manager-owned: a node job id, socket, assigned nonce range or difficulty
// change is not a new physical puzzle. Retain only validated proof digests.
internal sealed class BeamProofHistory(int capacity = 65536)
{
    private const int Heights = 8;
    private ulong tip;
    private readonly Dictionary<ulong, HashSet<string>> rounds = new();

    internal void Observe(ulong height)
    {
        lock(rounds)
        {
            if(height <= tip) return;
            tip = height;
            foreach(var old in rounds.Keys.Where(Expired).ToArray())
                rounds.Remove(old);
        }
    }

    private bool Expired(ulong height) => tip >= Heights && height <= tip - Heights;

    internal static string Key(int variant, string input, string nonce, string solution) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString($"{variant:x2}{input}{nonce}{solution}")));

    internal short Check(ulong height, string key, bool commit)
    {
        lock(rounds)
        {
            if(Expired(height)) return BeamConstants.BeamRpcExpired;
            foreach(var set in rounds.Values)
                if(set.Contains(key)) return BeamConstants.BeamRpcDuplicateShare;
            if(!rounds.TryGetValue(height, out var round))
            {
                if(!commit) return BeamConstants.BeamRpcShareAccepted;
                rounds.Add(height, round = new());
            }
            // Fail closed rather than evicting a credited proof from a live round.
            if(round.Count >= capacity) return BeamConstants.BeamRpcExpired;
            if(commit) round.Add(key);
            return BeamConstants.BeamRpcShareAccepted;
        }
    }
}
