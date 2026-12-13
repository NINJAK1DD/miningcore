using System.Globalization;
using System.IO;
using Miningcore.Persistence.Model;
using Miningcore.Messaging;

namespace Miningcore.Blockchain.Beam;

// Private uncertain block rows already retain the exact PoW and payout identity.
// Store only the assigned weight here, never a worker's IP, password or user agent.
internal static class BeamDeferredCredit
{
    internal const string Prefix = "beam-late-credit-v1:";
    internal const string ReleasedPrefix = "beam-released-v1:";
    internal const string ReadyPrefix = "beam-ready-v1:";
    internal const string AcceptedPrefix = "beam-accepted-v1:";
    internal static string Encode(double difficulty) => Prefix + difficulty.ToString("R", CultureInfo.InvariantCulture);

    internal static bool IsPending(string data) => data?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    internal static bool IsReady(string data) => data?.StartsWith(ReadyPrefix, StringComparison.Ordinal) == true;
    internal static bool IsReleased(string data) => data?.StartsWith(ReleasedPrefix, StringComparison.Ordinal) == true;
    internal static bool IsAccepted(string data) => data?.StartsWith(AcceptedPrefix, StringComparison.Ordinal) == true;
    internal static bool IsReceipt(string data) => IsPending(data) || IsReady(data) || IsReleased(data) || IsAccepted(data);
    internal static string PendingMarker(string data) => IsReady(data) ? Prefix + data[ReadyPrefix.Length..] : data;
    internal static string Ready(string pending) => ReadyPrefix + pending[Prefix.Length..];
    internal static string Accepted(string proof, double weight) =>
        AcceptedPrefix + Released(proof, Encode(weight))[ReleasedPrefix.Length..];

    internal static string ProofKey(ulong height, string proof) =>
        height.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(proof)));

    internal static async Task PersistIntentAsync(IMessageBus bus, Blockchain.Share share, string nonce, string solution)
    {
        share.BlockOnly = true;
        share.BeamOriginReceipt = true;
        share.BlockType = BeamConstants.UncertainBlockType;
        share.BlockHash = solution.ToLowerInvariant() + nonce.ToLowerInvariant();
        share.TransactionConfirmationData = Encode(share.Difficulty);
        bus.SendMessage(share);
        if(!share.HasPersistenceAdmission)
            throw new BeamAdmissionRefusedException();
        await share.PersistenceAdmission;
    }

    internal static async Task PersistCurrentAsync(IMessageBus bus, Blockchain.Share share, string nonce, string solution)
    {
        var receipt = share.SnapshotForBeamReceipt();
        receipt.BeamOriginReceipt = true;
        receipt.BlockHash = solution.ToLowerInvariant() + nonce.ToLowerInvariant();
        receipt.BlockType = BeamConstants.UncertainBlockType;
        receipt.TransactionConfirmationData = receipt.BlockHeight.ToString(CultureInfo.InvariantCulture);
        receipt.PreserveCreated = true;
        bus.SendMessage(receipt);
        if(!receipt.HasPersistenceAdmission)
            throw new BeamAdmissionRefusedException();
        share.BeamReceiptPublished = true;
        share.RecordBeamOutcome = receipt.RecordBeamOutcome;
        // Also gate a miner acknowledgement if the socket deadline expires first.
        share.SetPersistenceAdmission(receipt.PersistenceAdmission);
        await receipt.PersistenceAdmission;
    }

    // The block's public hash changes on promotion. Keep a compact commitment to
    // the original proof and weight so recovery remains idempotent even afterwards.
    // Pool, height, miner, source, network difficulty and creation time are matched separately.
    internal static string Released(string proof, string marker) => ReleasedPrefix +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(proof.ToLowerInvariant() + ":" + marker)));

    internal static Persistence.Model.Share Restore(Block row)
    {
        var marker = PendingMarker(row.TransactionConfirmationData);
        if(!IsPending(marker)) return null;
        if(row.Type != BeamConstants.UncertainBlockType)
            throw new InvalidDataException("Deferred Beam receipt has incompatible block type");
        if(!double.TryParse(marker.AsSpan(Prefix.Length), NumberStyles.Float,
               CultureInfo.InvariantCulture, out var weight) || !BeamUtils.IsInRange(weight) ||
           !BeamUtils.IsInRange(row.NetworkDifficulty) || weight > row.NetworkDifficulty ||
           !Stratum.ProofHex.IsExact(row.Hash, BeamConstants.SolutionSize + BeamConstants.NonceSize))
            throw new InvalidDataException("Invalid deferred Beam share weight");
        return new Persistence.Model.Share { PoolId = row.PoolId, Miner = row.Miner, BlockHeight = row.BlockHeight,
            Difficulty = weight, NetworkDifficulty = row.NetworkDifficulty, Created = row.Created, Source = row.Source,
            BeamProof = ProofKey(row.BlockHeight,row.Hash), IpAddress = string.Empty };
    }
}
