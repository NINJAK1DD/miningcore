using System.Data;
using Miningcore.Persistence.Model;
using Miningcore.Blockchain.Bitcoin;

namespace Miningcore.Persistence.Repositories;

public sealed record BeamSettlementBlocker(long Id, long Height, string Reason);
public sealed record SharedRoundHold(long Id, bool AlreadySettled, bool EqualTime, bool Quarantined, bool Merged)
{
    public bool HeightConflict { get; init; }
}

public interface IBlockRepository
{
    Task<bool> InsertAsync(IDbConnection con, IDbTransaction tx, Block block,
        CancellationToken ct = default);
    Task DeleteBlockAsync(IDbConnection con, IDbTransaction tx, Block block);
    Task<bool> UpdateBlockAsync(IDbConnection con, IDbTransaction tx, Block block);
    Task<Block> GetBlockByIdForUpdateAsync(IDbConnection con, IDbTransaction tx, long id);
    Task<bool> HasLaterConfirmedCustodialBlockAsync(IDbConnection con, IDbTransaction tx,
        string poolId, DateTime created, long id);
    Task<SharedRoundHold> GetSharedRoundHoldAsync(IDbConnection con, IDbTransaction tx, Block block, bool mixedHistory = false);
    Task<long?> GetCustodialConflictAsync(IDbConnection con,IDbTransaction tx,Block block,bool seal,bool includeHistory);
    Task<string[]> GetSoloProtectionAsync(IDbConnection con,IDbTransaction tx,SoloCleanupWindow window,bool seal);
    Task<bool> HasWinningShareColumnAsync(IDbConnection con, CancellationToken ct);
    Task<bool> HasMergedSoloEntitlementColumnAsync(IDbConnection con, CancellationToken ct);
    Task<bool> HasUnentitledSoloRoundsAsync(IDbConnection con, string[] poolIds, CancellationToken ct);
    Task<bool> HasUnboundMergedRoundsAsync(IDbConnection con, string[] poolIds, CancellationToken ct);
    Task<bool> LockWinningShareAsync(IDbConnection con, IDbTransaction tx, Block block);
    Task<bool> SharedRoundChangedAtCommitAsync(IDbConnection con, IDbTransaction tx, Block block, bool mixedHistory = false);
    Task LockBeamSettlementAsync(IDbConnection con, IDbTransaction tx, string poolId);
    Task RecordBeamAllocationAsync(IDbConnection con, IDbTransaction tx, Block block, bool solo = false);
    Task LockBeamProofRowsAsync(IDbConnection con, IDbTransaction tx, Block block);
    Task BeginBeamRecoveryAsync(IDbConnection con, IDbTransaction tx, string poolId);
    Task<bool> InsertFencedRecoveryBlockAsync(IDbConnection con, IDbTransaction tx, Block block, CancellationToken ct);
    Task<long> BeamRevisionAsync(IDbConnection con, IDbTransaction tx, Block block, bool seal, bool solo = false);
    Task FenceBeamShareBatchAsync(IDbConnection con, IDbTransaction tx, Block earliest);
    Task<bool> HasBeamJournalAsync(IDbConnection con, IDbTransaction tx);
    Task LockRecoveryIntakeAsync(IDbConnection con, IDbTransaction tx, string[] poolIds, bool requireBeam);
    Task<bool> HasBeamReservationsForPoolsAsync(IDbConnection con, string[] poolIds, IDbTransaction tx = null);
    Task<HashSet<string>> FindBeamReservationsAsync(IDbConnection con, IDbTransaction tx, string[] poolIds, string[] digests);
    Task<bool> HasAmbiguousLegacyBeamWeightAsync(IDbConnection con, string poolId);
    Task FenceBeamJournalAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt, string record, Block claim);
    Task ClearBeamJournalAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt);
    Task SetBeamOutcomePendingAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt, bool pending);
    Task MarkBeamCreditMaterializedAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt);
    Task<bool> HasBeamOutcomeConflictAsync(IDbConnection con, IDbTransaction tx, string poolId);
    Task RecordUnknownBeamOutcomeAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt);
    Task ReleaseMaterializedBeamReservationAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt);
    Task<bool> CanClearBeamCreditAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt);
    Task<bool> RecordBeamOutcomeAsync(IDbConnection con, IDbTransaction tx, Block claim, string receipt, bool accepted);
    Task<bool?> ReadBeamOutcomeAsync(IDbConnection con, IDbTransaction tx, string poolId, string receipt);
    Task<bool> IsBeamProofDisputedAsync(IDbConnection con, IDbTransaction tx, Block candidate);
    Task RecordBeamOrdinaryCreditAsync(IDbConnection con, IDbTransaction tx, Block candidate, double weight,bool posted);
    Task<bool> HasOtherBeamProofCreditAsync(IDbConnection con, IDbTransaction tx, Block block);
    Task CollapsePendingBeamReplaysAsync(IDbConnection con, IDbTransaction tx, Block block);
    Task<BeamSettlementBlocker> GetBeamSettlementBlockerAsync(IDbConnection con, IDbTransaction tx,
        Block block, bool shared, bool solo, bool finderBonus, string winningProof);

    Task<Block[]> PageBlocksAsync(IDbConnection con, string poolId, BlockStatus[] status, int page, int pageSize, CancellationToken ct);
    Task<(Block[] Rows,uint Total)> PagePublicBlockHistoryAsync(IDbConnection con, IDbTransaction tx, string poolId,
        string miner, BlockStatus[] status, int page,int pageSize,CancellationToken ct);
    Task<Block[]> PageBlocksAsync(IDbConnection con, BlockStatus[] status, int page, int pageSize, CancellationToken ct);
    Task<Block[]> PageMinerBlocksAsync(IDbConnection con, string poolId, string address, BlockStatus[] status, int page, int pageSize, CancellationToken ct);
    Task<Block[]> GetPendingBlocksForPoolAsync(IDbConnection con, string poolId);
    Task<Block[]> GetBitcoinBlake2bOrphanedBlocksForReconciliationAsync(
        IDbConnection con, string poolId, long minimumBlockHeight,
        long afterId, int pageSize, CancellationToken ct);
    Task<Block[]> GetBitcoinDirectBlocksForReconciliationAsync(
        IDbConnection con, string poolId, long minimumBlockHeight,
        DateTime checkedBefore, int pageSize, CancellationToken ct);
    Task<Block[]> GetBitcoinDirectSubmissionsForReplayAsync(
        IDbConnection con, string poolId, long afterId, int pageSize,
        CancellationToken ct);
    Task<bool> TouchBitcoinDirectReconciliationAsync(IDbConnection con,
        IDbTransaction tx, long id, DateTime checkedAt,
        CancellationToken ct = default);
    Task<Block> RecordBitcoinDirectSubmissionAttemptAsync(IDbConnection con,
        IDbTransaction tx, string poolId, string blockHash,
        BitcoinDirectSubmissionOutcome outcome, DateTime attemptedAt,
        int minimumDefinitiveMisses, DateTime rejectBefore,
        CancellationToken ct = default);
    Task<Block> GetBlockBeforeAsync(IDbConnection con, string poolId, BlockStatus[] status, DateTime before, IDbTransaction tx = null, CancellationToken ct = default, long? maxHeight = null);
    Task<uint> GetBlockBeforeCountAsync(IDbConnection con, string poolId, BlockStatus[] status, DateTime before);
    Task<uint> GetPoolBlockCountAsync(IDbConnection con, string poolId, CancellationToken ct);
    Task<uint> GetTotalConfirmedBlocksAsync(IDbConnection con, string poolId, CancellationToken ct);
    Task<uint> GetTotalPendingBlocksAsync(IDbConnection con, string poolId, CancellationToken ct);
    Task<decimal> GetLastConfirmedBlockRewardAsync(IDbConnection con, string poolId, CancellationToken ct);
    Task<DateTime?> GetLastMinerBlockTimeAsync(IDbConnection con, string poolId, string address, CancellationToken ct);
    Task<uint> GetMinerBlockCountAsync(IDbConnection con, string poolId, string address, CancellationToken ct);
    Task<DateTime?> GetLastPoolBlockTimeAsync(IDbConnection con, string poolId, CancellationToken ct);
    Task<Block> GetBlockByPoolHeightAndTypeAsync(IDbConnection con, string poolId, long height, string type);
    Task<Block> GetBlockByPoolHashAndTypeAsync(IDbConnection con, string poolId, string hash, string type);
    Task<bool> HasMergedMiningBlockIndexesAsync(IDbConnection con, CancellationToken ct);
    Task<bool> HasBitcoinDirectSoloSchemaAsync(IDbConnection con,
        CancellationToken ct);
    Task<uint> GetPoolDuplicateBlockCountByPoolHeightNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, BlockStatus[] status);
    Task<uint> GetPoolDuplicateBlockBeforeCountByPoolHeightNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, BlockStatus[] status, DateTime before);
    Task<uint> GetPoolDuplicateBlockAfterCountByPoolHeightNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, BlockStatus[] status, DateTime after);
    Task<uint> GetPoolDuplicateBlockBeforeCountByPoolHeightAndHashNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, string hash, BlockStatus[] status, DateTime before);
    Task<uint> GetPoolDuplicateBlockAfterCountByPoolHeightAndHashNoTypeAndStatusAsync(IDbConnection con, string poolId, long height, string hash, BlockStatus[] status, DateTime after);
}
