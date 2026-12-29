using NBitcoin;
using PersistedBlock = Miningcore.Persistence.Model.Block;
using PersistedBlockStatus = Miningcore.Persistence.Model.BlockStatus;

namespace Miningcore.Blockchain.Bitcoin;

public enum BitcoinDirectSubmissionOutcome
{
    ObservedActive,
    Ambiguous,
    DefinitiveMiss,
}

internal static class BitcoinDirectSubmission
{
    internal const string Prepared = "prepared";
    internal const string SubmittedUncertain = "submitted-uncertain";
    internal const string ObservedActive = "observed-active";
    internal const string Rejected = "rejected";
    internal const string Quarantined = "quarantined";
    internal const string LegacyObserved = "legacy-observed";
    // A weight-limited Bitcoin block cannot contain more serialized bytes than
    // its weight. Hexadecimal doubles that byte count.
    internal const int MaximumSerializedBlockHexLength =
        (int) BitcoinJob.BitcoinConsensusMaxBlockWeight * 2;
    internal const int MinimumDefinitiveMisses = 3;
    internal static readonly TimeSpan UncertainLifetime = TimeSpan.FromMinutes(30);

    internal static bool RequiresReplay(string state) =>
        string.Equals(state, Prepared, StringComparison.Ordinal) ||
        string.Equals(state, SubmittedUncertain, StringComparison.Ordinal);

    internal static bool WasObserved(string state) =>
        string.Equals(state, ObservedActive, StringComparison.Ordinal) ||
        string.Equals(state, LegacyObserved, StringComparison.Ordinal);

    internal static bool CanTransitionToQuarantine(string state) =>
        state is Prepared or SubmittedUncertain or ObservedActive or Rejected;

    internal static void ValidatePreparedShare(Share share)
    {
        ArgumentNullException.ThrowIfNull(share);

        if(!string.Equals(share.DirectSubmissionState, Prepared,
               StringComparison.Ordinal) ||
           share.DirectSubmissionAttempts != 0 ||
           share.DirectSubmissionDefinitiveMisses != 0 ||
           share.DirectSubmissionLastAttempt.HasValue)
            throw new InvalidDataException(
                "A new direct submission outbox entry must be in the canonical prepared state");

        ValidatePayload(share.DirectSubmissionBlock, share.BlockHash,
            share.TransactionConfirmationData, BitcoinCashDirect.IsCashFinder(share.Miner)
                ? (ulong) Math.Max(0, share.BlockHeight) : null,
            BitcoinCashDirect.IsCashFinder(share.Miner) ? BitcoinCashDirect.NetworkFor(share.Miner) : null);
        BitcoinCashDirect.ValidateEvidence(share.Miner, share.DirectMinerScriptPubKey,
            share.DirectMinerRewardSatoshis, share.DirectRecipientOutputs,
            share.DirectSubmissionBlock, share.GrossRewardSatoshis);
    }

    internal static void ValidatePersistedBlock(PersistedBlock block)
    {
        ValidatePersistedMetadata(block);

        if(string.Equals(block.DirectSubmissionState, Quarantined,
               StringComparison.Ordinal))
            // Current replay queries exclude terminal quarantine rows and new
            // candidates are always inserted as prepared. Keep this branch as
            // defence in depth for future full-row audit/import callers so the
            // managed envelope cannot drift below the SQL CHECK contract.
            ValidatePayloadEnvelope(block.DirectSubmissionBlock);
        else if(!string.Equals(block.DirectSubmissionState, LegacyObserved,
                    StringComparison.Ordinal))
            ValidatePayload(block.DirectSubmissionBlock, block.Hash,
                block.TransactionConfirmationData, BitcoinCashDirect.IsCashFinder(block.Miner) ? block.BlockHeight : null,
                BitcoinCashDirect.IsCashFinder(block.Miner) ? BitcoinCashDirect.NetworkFor(block.Miner) : null);
        if(block.DirectSubmissionState != Quarantined)
            BitcoinCashDirect.ValidateEvidence(block.Miner, block.DirectMinerScriptPubKey,
                block.DirectMinerRewardSatoshis, block.DirectRecipientOutputs,
                block.DirectSubmissionBlock, block.GrossRewardSatoshis);
    }

    internal static void ValidatePersistedProjection(PersistedBlock block)
    {
        ValidatePersistedMetadata(block);

        // Terminal and public repository projections intentionally omit the
        // multi-megabyte payload. The database constraint still requires and
        // preserves it; full-row insert/startup validation checks its envelope.
        if(!string.Equals(block.DirectSubmissionState, Quarantined,
               StringComparison.Ordinal) &&
           (RequiresReplay(block.DirectSubmissionState) ||
            !string.IsNullOrEmpty(block.DirectSubmissionBlock)))
            ValidatePayload(block.DirectSubmissionBlock, block.Hash,
                block.TransactionConfirmationData, BitcoinCashDirect.IsCashFinder(block.Miner) ? block.BlockHeight : null,
                BitcoinCashDirect.IsCashFinder(block.Miner) ? BitcoinCashDirect.NetworkFor(block.Miner) : null);
    }

    private static void ValidatePersistedMetadata(PersistedBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);

        if(string.Equals(block.DirectSubmissionState, LegacyObserved,
               StringComparison.Ordinal))
        {
            if(!string.IsNullOrEmpty(block.DirectSubmissionBlock) ||
               block.DirectSubmissionAttempts != 0 ||
               block.DirectSubmissionDefinitiveMisses != 0 ||
               block.DirectSubmissionLastAttempt.HasValue)
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} has malformed legacy submission evidence");

            return;
        }

        if(block.DirectSubmissionState is not (Prepared or SubmittedUncertain or
               ObservedActive or Rejected or Quarantined) ||
           !block.DirectSubmissionAttempts.HasValue ||
           !block.DirectSubmissionDefinitiveMisses.HasValue ||
           block.DirectSubmissionAttempts < 0 ||
           block.DirectSubmissionDefinitiveMisses < 0 ||
           block.DirectSubmissionDefinitiveMisses >
               block.DirectSubmissionAttempts)
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has malformed submission state");

        if(string.Equals(block.DirectSubmissionState, Prepared,
               StringComparison.Ordinal))
        {
            if(block.DirectSubmissionAttempts != 0 ||
               block.DirectSubmissionDefinitiveMisses != 0 ||
               block.DirectSubmissionLastAttempt.HasValue)
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} has malformed prepared submission state");
        }
        else if(!string.Equals(block.DirectSubmissionState, Quarantined,
                    StringComparison.Ordinal) &&
                (block.DirectSubmissionAttempts == 0 ||
                 !block.DirectSubmissionLastAttempt.HasValue))
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has incomplete submission-attempt evidence");

        if(string.Equals(block.DirectSubmissionState, Quarantined,
               StringComparison.Ordinal) &&
           (block.Status != PersistedBlockStatus.Quarantined ||
            block.DirectSubmissionAttempts == 0 &&
            block.DirectSubmissionLastAttempt.HasValue ||
            block.DirectSubmissionAttempts > 0 &&
            !block.DirectSubmissionLastAttempt.HasValue))
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has malformed quarantined submission evidence");

        if((string.Equals(block.DirectSubmissionState, Prepared,
                StringComparison.Ordinal) ||
            string.Equals(block.DirectSubmissionState, SubmittedUncertain,
                StringComparison.Ordinal)) &&
           block.Status != PersistedBlockStatus.Pending)
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has a non-pending replayable submission state");
        if(string.Equals(block.DirectSubmissionState, Rejected,
               StringComparison.Ordinal) &&
           (block.Status != PersistedBlockStatus.Orphaned ||
            block.DirectSubmissionDefinitiveMisses < MinimumDefinitiveMisses))
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has malformed rejected submission evidence");

    }

    internal static void ValidatePayload(string blockHex, string expectedHash,
        string expectedCoinbaseTxId, ulong? cashHeight = null, Network cashNetwork = null)
    {
        ValidatePayloadEnvelope(blockHex);

        try
        {
            // The supported BCH and BTC blocks share this wire format.
            // Network.Main selects a serializer, not a chain identity.
            var block = NBitcoin.Block.Parse(blockHex, Network.Main);
            if(!block.CheckMerkleRoot())
                throw new InvalidDataException("Direct submission transactions differ from the committed Merkle root");
            // Equal non-padding subtrees imply repeated leaf txids. A valid
            // Bitcoin block cannot contain the same transaction twice.
            var seen = new HashSet<uint256>();
            if(block.Transactions.Any(tx => !seen.Add(tx.GetHash())))
                throw new InvalidDataException("Direct submission contains duplicate transaction identities");
            if(block.GetSerializedSize() != blockHex.Length / 2)
                throw new InvalidDataException("Direct submission payload has trailing or noncanonical bytes");
            if(!string.Equals(block.GetHash().ToString(), expectedHash,
                   StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Direct submission payload hash differs from its candidate identity");
            if(block.Transactions.Count == 0 ||
               !string.Equals(block.Transactions[0].GetHash().ToString(),
                   expectedCoinbaseTxId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Direct submission payload coinbase differs from its settlement identity");
            if(cashHeight.HasValue)
                BitcoinCashDirect.ValidateReplay(block, cashHeight.Value, cashNetwork);
            else
                ValidateWitnessCommitment(block);
        }
        catch(InvalidDataException)
        {
            throw;
        }
        catch(Exception ex)
        {
            throw new InvalidDataException(
                "Direct submission payload is not a complete Bitcoin block", ex);
        }
    }

    private static void ValidateWitnessCommitment(NBitcoin.Block block)
    {
        var coinbase = block.Transactions[0];
        byte[] prefix = [0x6a,0x24,0xaa,0x21,0xa9,0xed];
        var commitment = coinbase.Outputs.Select(x=>x.ScriptPubKey.ToBytes())
            .LastOrDefault(script=>script.Length>=38 && script.AsSpan().StartsWith(prefix));
        if(commitment == null)
        {
            if(block.Transactions.Any(t=>t.HasWitness))
                throw new InvalidDataException("Direct submission has witness bytes without a commitment");
            return;
        }
        // Miningcore serializes the stripped coinbase for submitblock; the daemon
        // supplies the default zero reserved value. An explicit witness must match.
        var reserved = coinbase.Inputs.Single().WitScript.Pushes.ToArray();
        if(reserved.Length>1 || (reserved.Length==1 && reserved[0].Length!=32))
            throw new InvalidDataException("Invalid direct submission witness reserved value");
        var root = MerkleNode.GetRoot(block.Transactions.Select((t,i)=>i==0 ? uint256.Zero : t.GetWitHash()).ToArray()).Hash;
        var digest = NBitcoin.Crypto.Hashes.DoubleSHA256([..root.ToBytes(),..(reserved.FirstOrDefault() ?? new byte[32])]);
        if(!commitment.AsSpan(6,32).SequenceEqual(digest.ToBytes()))
            throw new InvalidDataException("Direct submission witness data differs from the coinbase commitment");
    }

    private static void ValidatePayloadEnvelope(string blockHex)
    {
        if(string.IsNullOrWhiteSpace(blockHex) || blockHex.Length < 162 ||
           blockHex.Length > MaximumSerializedBlockHexLength ||
           blockHex.Length % 2 != 0 ||
           blockHex.Any(x => !(x is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException(
                "Direct submission payload must be canonical lowercase serialized-block hexadecimal");
    }
}
