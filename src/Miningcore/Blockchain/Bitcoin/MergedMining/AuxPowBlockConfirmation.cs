namespace Miningcore.Blockchain.Bitcoin.MergedMining;

internal static class AuxPowBlockConfirmation
{
    internal const string ReservationPrefix = "merged-intake:";
    internal const string RejectionPrefix = "merged-rejected:";
    // UUIDv8 distinguishes a commitment to an exact 80-byte parent header from
    // legacy random v4 accounting IDs. Byte order is the RFC wire order.
    internal static Guid WinningProofId(string header)
    {
        var digest=System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(header));
        digest[6]=(byte)((digest[6]&15)|0x80);
        digest[8]=(byte)((digest[8]&63)|0x80);
        return new Guid(digest.AsSpan(0,16),bigEndian:true);
    }
    internal static string Conflict(string previousStatus,string previousEvidence,string outcome) =>
        (previousStatus == "confirmed" ? "merged-conflict:allocated:" : "merged-conflict:") +
        Newtonsoft.Json.JsonConvert.SerializeObject(new {previousStatus, previousEvidence, outcome});
    internal static bool IsReservation(string marker) => marker?.StartsWith(ReservationPrefix, StringComparison.Ordinal) == true;
    private const string PendingPrefix = "auxpow-block:";
    private const string ClaimPrefix = "auxpow-claim:";
    private const string ParentUncertainPrefix = "parent-uncertain:";
    private const int ProofMissCounterOffset = 1000000;

    public enum ClaimMissKind
    {
        Absence,
        MissingProof,
    }

    public static string CreatePending(string blockHash, int coinbaseMisses = 0)
    {
        if(string.IsNullOrWhiteSpace(blockHash))
            throw new ArgumentException("Block hash must not be empty", nameof(blockHash));
        if(coinbaseMisses < 0)
            throw new ArgumentOutOfRangeException(nameof(coinbaseMisses));

        var trimmedBlockHash = blockHash.Trim();
        return coinbaseMisses == 0
            ? PendingPrefix + trimmedBlockHash
            : $"{PendingPrefix}{trimmedBlockHash}:{coinbaseMisses}";
    }

    public static bool TryGetPendingBlockHash(string value, out string blockHash)
    {
        return TryGetPendingBlockHash(value, out blockHash, out _);
    }

    public static bool TryGetPendingBlockHash(string value, out string blockHash,
        out int coinbaseMisses)
    {
        blockHash = null;
        coinbaseMisses = 0;

        if(string.IsNullOrWhiteSpace(value) ||
            !value.StartsWith(PendingPrefix, StringComparison.Ordinal))
            return false;

        var parts = value[PendingPrefix.Length..].Split(':');
        if(parts.Length is < 1 or > 2 || string.IsNullOrWhiteSpace(parts[0]))
            return false;

        if(parts.Length == 2 &&
            (!int.TryParse(parts[1], out coinbaseMisses) || coinbaseMisses < 0))
            return false;

        blockHash = parts[0].Trim();
        return true;
    }

    public static string CreateClaim(string blockHash, string parentBlock,
        int definitiveMisses = 0, ClaimMissKind missKind = ClaimMissKind.Absence)
    {
        if(string.IsNullOrWhiteSpace(blockHash))
            throw new ArgumentException("Block hash must not be empty", nameof(blockHash));
        if(string.IsNullOrWhiteSpace(parentBlock))
            throw new ArgumentException("Parent block header must not be empty", nameof(parentBlock));
        if(definitiveMisses < 0)
            throw new ArgumentOutOfRangeException(nameof(definitiveMisses));

        var persistedMisses = missKind == ClaimMissKind.MissingProof && definitiveMisses > 0
            ? ProofMissCounterOffset + definitiveMisses
            : definitiveMisses;

        return $"{ClaimPrefix}{blockHash.Trim()}:{parentBlock.Trim()}:{persistedMisses}";
    }

    public static bool TryGetClaim(string value, out string blockHash, out string parentBlock,
        out int definitiveMisses)
    {
        return TryGetClaim(value, out blockHash, out parentBlock, out definitiveMisses,
            out _);
    }

    public static bool TryGetClaim(string value, out string blockHash, out string parentBlock,
        out int definitiveMisses, out ClaimMissKind missKind)
    {
        blockHash = null;
        parentBlock = null;
        definitiveMisses = 0;
        missKind = ClaimMissKind.Absence;

        if(string.IsNullOrWhiteSpace(value) ||
            !value.StartsWith(ClaimPrefix, StringComparison.Ordinal))
            return false;

        var parts = value[ClaimPrefix.Length..].Split(':');
        int persistedMisses;
        if(parts.Length != 3 || string.IsNullOrWhiteSpace(parts[0]) ||
            string.IsNullOrWhiteSpace(parts[1]) || !int.TryParse(parts[2], out persistedMisses) ||
            persistedMisses < 0)
            return false;

        if(persistedMisses >= ProofMissCounterOffset)
        {
            missKind = ClaimMissKind.MissingProof;
            definitiveMisses = persistedMisses - ProofMissCounterOffset;
        }
        else
            definitiveMisses = persistedMisses;

        blockHash = parts[0];
        parentBlock = parts[1];
        return true;
    }

    public static string CreateParentUncertain(string blockHash, int definitiveMisses = 0)
    {
        if(string.IsNullOrWhiteSpace(blockHash))
            throw new ArgumentException("Block hash must not be empty", nameof(blockHash));

        return $"{ParentUncertainPrefix}{blockHash.Trim()}:{definitiveMisses}";
    }

    public static bool TryGetParentUncertain(string value, out string blockHash,
        out int definitiveMisses)
    {
        blockHash = null;
        definitiveMisses = 0;

        if(string.IsNullOrWhiteSpace(value) ||
            !value.StartsWith(ParentUncertainPrefix, StringComparison.Ordinal))
            return false;

        var parts = value[ParentUncertainPrefix.Length..].Split(':');
        if(parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) ||
            !int.TryParse(parts[1], out definitiveMisses) || definitiveMisses < 0)
            return false;

        blockHash = parts[0];
        return true;
    }

}
