using System.Data;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;

namespace Miningcore.Persistence.Repositories;

public interface IPaymentRepository
{
    Task InsertAsync(IDbConnection con, IDbTransaction tx, Payment payment);
    Task BatchInsertAsync(IDbConnection con, IDbTransaction tx, IEnumerable<Payment> shares);
    Task<bool> TryBeginPaymentBatchAsync(IDbConnection con, IDbTransaction tx, string poolId,
        string transactionConfirmationData, DateTime created);

    Task<Payment[]> PagePaymentsAsync(IDbConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct);
    Task<(uint Total,Payment[] Rows)> PaymentsPageAsync(IDbConnection con,string poolId,string address,int page,int pageSize,CancellationToken ct);
    Task<(uint Total,BalanceChange[] Rows)> BalanceChangesPageAsync(IDbConnection con,string poolId,string address,int page,int pageSize,CancellationToken ct);
    Task<(uint Total,AmountByDate[] Rows)> DailyEarningsPageAsync(IDbConnection con,string poolId,string address,int page,int pageSize,CancellationToken ct);
    Task<BalanceChange[]> PageBalanceChangesAsync(IDbConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct);
    Task<AmountByDate[]> PageMinerPaymentsByDayAsync(IDbConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct);
    Task<uint> GetPaymentsCountAsync(IDbConnection con, string poolId, string address, CancellationToken ct);
    Task<uint> GetMinerPaymentsByDayCountAsync(IDbConnection con, string poolId, string address, CancellationToken ct = default);
    Task<uint> GetBalanceChangesCountAsync(IDbConnection con, string poolId, string address = null, CancellationToken ct = default);
}
