using System.Data;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;

namespace Miningcore.Persistence.Repositories;

public interface IShareRepository
{
    Task<string[]> GetMissingSharePartitionsAsync(IDbConnection con,
        IEnumerable<string> poolIds, CancellationToken ct);
    Task<bool> HasRecoveryImportSchemaAsync(IDbConnection con,
        CancellationToken ct);
    Task<bool> HasShareAccountingSchemaAsync(IDbConnection con,
        CancellationToken ct);
    Task<bool> HasMatchingPpsArithmeticTransitionAsync(IDbConnection con,
        string poolId, DateTime? activation, CancellationToken ct);
    Task<string> GetRecoveryLedgerAsync(IDbConnection con, bool requireBeam, CancellationToken ct, bool legacy=false);
    Task PinRecoveryLedgerAsync(IDbConnection con, IDbTransaction tx, CancellationToken ct, string ledger);
    Task LockRetirementRoutesAsync(IDbConnection con, IDbTransaction tx);
    Task<string> GetRecoveryPartitionRouteAsync(IDbConnection con, IDbTransaction tx);
    Task<string> GetRecoveryFinancialRelationsAsync(IDbConnection con, IDbTransaction tx, char scope);
    Task LockRecoveryManifestAsync(IDbConnection con, IDbTransaction tx, string fileHash, string filename, int recordCount);
    Task<bool> HasMatchingRecoveryImportAsync(IDbConnection con,
        string fileHash, string filename, int recordCount,
        CancellationToken ct, string ledger);
    Task BatchInsertAsync(IDbConnection con, IDbTransaction tx, IEnumerable<Share> shares, CancellationToken ct);
    Task<ShareAccountingInsertResult> InsertAccountingBatchAsync(IDbConnection con,
        IDbTransaction tx, ShareAccountingBatch batch, CancellationToken ct);
    Task<ShareAccountingInsertResult[]> InsertAccountingBatchesAsync(
        IDbConnection con, IDbTransaction tx,
        IReadOnlyList<ShareAccountingBatch> batches, CancellationToken ct);
    Task<bool> TryRegisterRecoveryImportAsync(IDbConnection con, IDbTransaction tx,
        string fileHash, string filename, int recordCount, CancellationToken ct, string ledger);
    Task<Share[]> ReadSharesBeforeAsync(IDbConnection con, string poolId, DateTime before, bool inclusive, int pageSize, CancellationToken ct, IDbTransaction tx = null);
    Task OpenPropRewardCursorAsync(IDbConnection con, IDbTransaction tx, Guid cursor, string poolId, DateTime through, CancellationToken ct, long? maxHeight = null);
    Task<Share[]> ReadRewardPageAsync(IDbConnection con, IDbTransaction tx, Guid cursor, string poolId, DateTime through, bool first, int pageSize, CancellationToken ct, long? maxHeight = null);
    Task<long> CountSharesBeforeAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct, long? maxHeight = null);
    Task<Dictionary<string,double>> GetDiscardedDifficultyAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct, long? maxHeight = null);
    Task<(double? Pool,double? Finder)> GetRoundEffortAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, DateTime start, DateTime end, CancellationToken ct, long? maxHeight = null, long? previousHeight = null);
    Task<long> CountSharesBeforeInclusiveAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct);
    Task DeleteSharesBeforeAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct, long? maxHeight = null);
    Task DeleteSharesBeforeInclusiveAsync(IDbConnection con, IDbTransaction tx, string poolId, DateTime before, CancellationToken ct);
    Task<ShareAccountingPruneResult> PruneSharesBeforeInclusiveAsync(
        IDbConnection con, IDbTransaction tx, string poolId, DateTime before,
        int batchSize, CancellationToken ct);
    Task<ShareAccountingPruneResult> PruneShareAccountingEvidenceBeforeAsync(
        IDbConnection con, IDbTransaction tx, DateTime before, int batchSize,
        CancellationToken ct);
    Task<long> CountSharesByMinerAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, CancellationToken ct);
    Task DeleteSettledSoloSharesAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, long height, DateTime through, CancellationToken ct);
    Task<int> DeleteSettledBeamSoloSharesAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, long height, DateTime through, CancellationToken ct);
    Task<double?> GetAccumulatedShareDifficultyBetweenAsync(IDbConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct);
    Task<double?> GetMinerShareDifficultyBetweenAsync(IDbConnection con, string poolId, string miner, DateTime start, DateTime end, CancellationToken ct, IDbTransaction tx = null);
    Task<double?> GetEffectiveAccumulatedShareDifficultyBetweenAsync(IDbConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct, IDbTransaction tx = null);
    Task<double?> GetEffortBetweenCreatedAsync(IDbConnection con, string poolId, double shareConst, DateTime start, DateTime end, CancellationToken ct);
    Task<double?> GetMinerEffortBetweenCreatedAsync(IDbConnection con, string poolId, string miner,DateTime start, DateTime end, CancellationToken ct);
    Task<MinerWorkerHashes[]> GetHashAccumulationBetweenAsync(IDbConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct);
    Task<string[]> GetRecentyUsedIpAddressesAsync(IDbConnection con, IDbTransaction tx, string poolId, string miner, CancellationToken ct);

    Task<KeyValuePair<string, double>[]> GetAccumulatedUserAgentShareDifficultyBetweenAsync(IDbConnection con, string poolId,
        DateTime start, DateTime end, bool byVersione, CancellationToken ct);
}
