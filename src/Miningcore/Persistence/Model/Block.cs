namespace Miningcore.Persistence.Model;

public class Block
{
    public long Id { get; set; }
    public string PoolId { get; set; }
    public ulong BlockHeight { get; set; }
    public double NetworkDifficulty { get; set; }
    public BlockStatus Status { get; set; }
    public string Type { get; set; }
    public Guid? WinningAccountingId { get; set; }
    internal bool IsMergedReward => Type is "merged-parent" or "merged-parent-uncertain" or "auxpow" or "auxpow-claim";
    public double ConfirmationProgress { get; set; }
    public double? Effort { get; set; }
    public double? MinerEffort { get; set; }
    public string TransactionConfirmationData { get; set; }
    public string Miner { get; set; }
    public decimal Reward { get; set; }
    public string Source { get; set; }
    public string Hash { get; set; }
    public DateTime Created { get; set; }
    public string SettlementMode { get; set; }
    public bool MergedSoloEntitlement { get; set; }
    public string OrdinaryRewardPolicy { get; set; }
    public long? GrossRewardSatoshis { get; set; }
    public long? DirectMinerRewardSatoshis { get; set; }
    public string DirectMinerScriptPubKey { get; set; }
    public string DirectRecipientOutputs { get; set; }
    public DateTime? DirectSettlementLastChecked { get; set; }
    internal bool DirectScanOnly { get; set; }
    public string DirectSubmissionState { get; set; }
    public string DirectSubmissionBlock { get; set; }
    public int? DirectSubmissionAttempts { get; set; }
    public int? DirectSubmissionDefinitiveMisses { get; set; }
    public DateTime? DirectSubmissionLastAttempt { get; set; }

    /// <summary>
    /// Runtime-only signal used by payout classification when an unresolved
    /// block candidate has just become a proven accepted block. Repository
    /// mappings ignore this property.
    /// </summary>
    public bool NotifyBlockFoundOnUpdate { get; set; }

    /// <summary>
    /// Runtime-only signal used by payout classification when confirmation
    /// progress should be emitted only after the block row update has
    /// committed. Repository mappings ignore this property.
    /// </summary>
    public bool NotifyBlockConfirmationProgressOnUpdate { get; set; }

    /// <summary>
    /// Runtime-only signal used by payout classification when a block status
    /// change should emit the ordinary unlocked/orphan notification only after
    /// the database update has committed. Repository mappings ignore this
    /// property.
    /// </summary>
    public bool NotifyBlockUnlockedOnUpdate { get; set; }

    /// <summary>
    /// Runtime-only evidence that this classification verified a matching active
    /// header and wallet coinbase. Never restored from a database/API projection.
    /// </summary>
    public bool BitcoinBlake2bCustodialEvidenceVerified { get; set; }
    public bool PearlCustodialEvidenceVerified { get; set; }

    // Internal, runtime-only input identity. Never projected from API/database
    // data; retain it across legitimate pending-marker normalization by the handler.
    internal CustodialBlockIdentity CustodialClassificationIdentity { get; set; }
    internal ulong? BeamObservedTip { get; set; }
    internal string BeamWinningProof { get; set; }
    internal double? BeamReceiptWeight { get; set; }
    internal SoloCleanupWindow? CleanupWindow { get; set; }
    internal bool DeferSoloCleanup { get; set; }
}

public readonly record struct SoloCleanupWindow(string PoolId,long Id,string Miner,long Height,DateTime Created)
{
    internal static SoloCleanupWindow Capture(string poolId,Block classified) =>
        new(poolId,classified.Id,classified.Miner,checked((long)classified.BlockHeight),classified.Created);
}

internal sealed record CustodialBlockIdentity(long Id, string PoolId, ulong Height,
    string Hash, string Coinbase, string Type, string Miner, DateTime Created,
    string Source, double NetworkDifficulty, string SettlementMode, Guid? WinningAccountingId, string OrdinaryRewardPolicy)
{
    // Report field names, never miner identities or proof contents.
    public string FirstChangedField(CustodialBlockIdentity other) =>
        Id != other.Id ? nameof(Id) :
        PoolId != other.PoolId ? nameof(PoolId) :
        Height != other.Height ? nameof(Height) :
        Hash != other.Hash ? nameof(Hash) :
        Coinbase != other.Coinbase ? nameof(Coinbase) :
        Type != other.Type ? nameof(Type) :
        Miner != other.Miner ? nameof(Miner) :
        Created != other.Created ? nameof(Created) :
        Source != other.Source ? nameof(Source) :
        NetworkDifficulty != other.NetworkDifficulty ? nameof(NetworkDifficulty) :
        SettlementMode != other.SettlementMode ? nameof(SettlementMode) :
        OrdinaryRewardPolicy != other.OrdinaryRewardPolicy ? nameof(OrdinaryRewardPolicy) :
        WinningAccountingId != other.WinningAccountingId ? nameof(WinningAccountingId) :
        "identity";

    public static CustodialBlockIdentity Capture(Block block) => new(block.Id,
        block.PoolId, block.BlockHeight, block.Hash, block.TransactionConfirmationData,
        block.Type, block.Miner, block.Created, block.Source, block.NetworkDifficulty,
        block.SettlementMode,block.IsMergedReward ? block.WinningAccountingId : null,block.OrdinaryRewardPolicy);
}
