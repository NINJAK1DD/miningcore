using System.Globalization;
using System.IO;
using Miningcore.Persistence.Model;

namespace Miningcore.Blockchain.Beam;

// Private uncertain block rows already retain the exact PoW and payout identity.
// Store only the assigned weight here, never a worker's IP, password or user agent.
internal static class BeamDeferredCredit
{
    internal const string Prefix = "beam-late-credit-v1:";
    internal const string ReleasedPrefix = "beam-released-v1:";
    internal static string Encode(double difficulty) => Prefix + difficulty.ToString("R", CultureInfo.InvariantCulture);

    internal static bool IsPending(string data) => data?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    internal static bool IsReceipt(string data) => IsPending(data) ||
        data?.StartsWith(ReleasedPrefix, StringComparison.Ordinal) == true;

    // The block's public hash changes on promotion. Keep a compact commitment to
    // the original proof and weight so recovery remains idempotent even afterwards.
    // Pool, height, miner, source, network difficulty and creation time are matched separately.
    internal static string Released(string proof, string marker) => ReleasedPrefix +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(proof.ToLowerInvariant() + ":" + marker)));

    internal static Persistence.Model.Share Restore(Block row)
    {
        if(row.Type != BeamConstants.UncertainBlockType ||
           row.TransactionConfirmationData?.StartsWith(Prefix, StringComparison.Ordinal) != true) return null;
        if(!double.TryParse(row.TransactionConfirmationData.AsSpan(Prefix.Length), NumberStyles.Float,
               CultureInfo.InvariantCulture, out var weight) || !BeamUtils.IsInRange(weight) ||
           !BeamUtils.IsInRange(row.NetworkDifficulty) || weight > row.NetworkDifficulty)
            throw new InvalidDataException("Invalid deferred Beam share weight");
        return new Persistence.Model.Share { PoolId = row.PoolId, Miner = row.Miner, BlockHeight = row.BlockHeight,
            Difficulty = weight, NetworkDifficulty = row.NetworkDifficulty, Created = row.Created, Source = row.Source,
            IpAddress = string.Empty }; // No synthetic worker or network attribution.
    }
}
