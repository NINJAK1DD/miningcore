using System.Data;
using System.Text;
using AutoMapper;
using Dapper;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Miningcore.Persistence.Repositories;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class PaymentRepository : IPaymentRepository
{
    public PaymentRepository(IMapper mapper)
    {
        this.mapper = mapper;
    }

    private readonly IMapper mapper;

    public async Task<bool> TryBeginPaymentBatchAsync(IDbConnection con, IDbTransaction tx,
        string poolId, string transactionConfirmationData, DateTime created)
    {
        const string query = @"INSERT INTO payment_batches(
                poolid, transactionconfirmationdata, created)
            VALUES(@poolId, @transactionConfirmationData, @created)
            ON CONFLICT(poolid, transactionconfirmationdata) DO NOTHING";

        return await con.ExecuteAsync(query, new
        {
            poolId,
            transactionConfirmationData,
            created,
        }, tx) > 0;
    }

    public async Task InsertAsync(IDbConnection con, IDbTransaction tx, Payment payment)
    {
        var mapped = mapper.Map<Entities.Payment>(payment);

        const string query = @"INSERT INTO payments(poolid, coin, address, amount, transactionconfirmationdata, created)
            VALUES(@poolid, @coin, @address, @amount, @transactionconfirmationdata, @created)";

        await con.ExecuteAsync(query, mapped, tx);
    }

    public async Task BatchInsertAsync(IDbConnection con, IDbTransaction tx, IEnumerable<Payment> payments)
    {
        // NOTE: Even though the tx parameter is completely ignored here,
        // the COPY command still honors a current ambient transaction

        var pgCon = (NpgsqlConnection) con;

        const string query = @"COPY payments (poolid, coin, address, amount, transactionconfirmationdata, created) FROM STDIN (FORMAT BINARY)";

        await using(var writer = await pgCon.BeginBinaryImportAsync(query))
        {
            foreach(var payment in payments)
            {
                await writer.StartRowAsync();

                await writer.WriteAsync(payment.PoolId);
                await writer.WriteAsync(payment.Coin);
                await writer.WriteAsync(payment.Address);
                await writer.WriteAsync(payment.Amount, NpgsqlDbType.Numeric);
                await writer.WriteAsync(payment.TransactionConfirmationData);
                await writer.WriteAsync(payment.Created, NpgsqlDbType.Timestamp);
            }

            await writer.CompleteAsync();
        }
    }

    public async Task<Payment[]> PagePaymentsAsync(IDbConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct)
    {
        var query = new StringBuilder("SELECT * FROM payments WHERE poolid = @poolid ");

        if(!string.IsNullOrEmpty(address))
            query.Append(" AND address = @address ");

        query.Append("ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY");

        return (await con.QueryAsync<Entities.Payment>(new CommandDefinition(query.ToString(),
                new { poolId, address, offset = (long)page * pageSize, pageSize }, cancellationToken: ct)))
            .Select(mapper.Map<Payment>)
            .ToArray();
    }

    public async Task<BalanceChange[]> PageBalanceChangesAsync(IDbConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct)
    {
       const string query = @"SELECT * FROM balance_changes WHERE poolid = @poolid
            AND address = @address
            ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<Entities.BalanceChange>(new CommandDefinition(query,
                new { poolId, address, offset = (long)page * pageSize, pageSize }, cancellationToken: ct)))
            .Select(mapper.Map<BalanceChange>)
            .ToArray();
    }

    // The total row survives a missing page. Count and page see one PostgreSQL
    // statement snapshot, including on a READ COMMITTED payout connection.
    public Task<(uint Total,Payment[] Rows)> PaymentsPageAsync(IDbConnection con,string poolId,string address,int page,int pageSize,CancellationToken ct)
    {
        var source="SELECT id,poolid,coin,address,amount,transactionconfirmationdata,created FROM payments WHERE poolid=@poolId"+
            (address==null ? "" : " AND address=@address");
        return ReadFinancialPageAsync<Entities.Payment,Payment>(con,source,"id","created DESC,id DESC",mapper.Map<Payment>,
            poolId,address,page,pageSize,ct);
    }

    public Task<(uint Total,BalanceChange[] Rows)> BalanceChangesPageAsync(IDbConnection con,string poolId,string address,int page,int pageSize,CancellationToken ct) =>
        ReadFinancialPageAsync<Entities.BalanceChange,BalanceChange>(con,
            "SELECT id,poolid,address,amount,usage,tags,created FROM balance_changes WHERE poolid=@poolId AND address=@address",
            "id","created DESC,id DESC",mapper.Map<BalanceChange>,poolId,address,page,pageSize,ct);

    public Task<(uint Total,AmountByDate[] Rows)> DailyEarningsPageAsync(IDbConnection con,string poolId,string address,int page,int pageSize,CancellationToken ct) =>
        ReadFinancialPageAsync<AmountByDate,AmountByDate>(con,
            "SELECT date_trunc('day',created) AS date,sum(amount) AS amount FROM payments WHERE poolid=@poolId AND address=@address GROUP BY 1",
            "date","date DESC",p=>p,poolId,address,page,pageSize,ct);

    private static async Task<(uint Total,T[] Rows)> ReadFinancialPageAsync<TRow,T>(IDbConnection con,string source,string split,string order,
        Func<TRow,T> map,string poolId,string address,int page,int pageSize,CancellationToken ct) where TRow:class where T:class
    {
        // Only private SQL constants are interpolated. No route or query parameter is SQL.
        var sql=$@"WITH src AS NOT MATERIALIZED ({source})
            SELECT n.total,p.* FROM (SELECT count(*) AS total FROM src) n
            LEFT JOIN (SELECT * FROM src ORDER BY {order} LIMIT @pageSize OFFSET @offset) p ON true ORDER BY {order}";
        uint total=0;
        var rows=await con.QueryAsync<long,TRow,T>(new CommandDefinition(sql,
            new {poolId,address,pageSize,offset=(long)page*pageSize},cancellationToken:ct),
            (count,p)=>{ total=checked((uint)count); return p==null ? null : map(p); },splitOn:split);
        return (total,rows.Where(p=>p!=null).ToArray());
    }

    public async Task<AmountByDate[]> PageMinerPaymentsByDayAsync(IDbConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct)
    {
       const string query = @"SELECT SUM(amount) AS amount, date_trunc('day', created) AS date FROM payments WHERE poolid = @poolid
            AND address = @address
            GROUP BY date
            ORDER BY date DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        return (await con.QueryAsync<AmountByDate>(new CommandDefinition(query, new { poolId, address, offset = (long)page * pageSize, pageSize }, cancellationToken: ct)))
            .ToArray();
    }

    public Task<uint> GetPaymentsCountAsync(IDbConnection con, string poolId, string address, CancellationToken ct)
    {
        var query = new StringBuilder("SELECT COUNT(*) FROM payments WHERE poolid = @poolId");

        if(!string.IsNullOrEmpty(address))
            query.Append(" AND address = @address ");

        return con.ExecuteScalarAsync<uint>(new CommandDefinition(query.ToString(), new { poolId, address }, cancellationToken: ct));
    }

    public Task<uint> GetMinerPaymentsByDayCountAsync(IDbConnection con, string poolId, string address, CancellationToken ct = default)
    {
        const string query =
            @"SELECT COUNT(*) FROM (SELECT SUM(amount) AS amount, date_trunc('day', created) AS date FROM payments WHERE poolid = @poolid
            AND address = @address
            GROUP BY date
            ORDER BY date DESC) s";

        return con.ExecuteScalarAsync<uint>(new CommandDefinition(query, new { poolId, address }, cancellationToken: ct));
    }

    public Task<uint> GetBalanceChangesCountAsync(IDbConnection con, string poolId, string address = null, CancellationToken ct = default)
    {
        var query = new StringBuilder("SELECT COUNT(*) FROM balance_changes WHERE poolid = @poolId");

        if(!string.IsNullOrEmpty(address))
            query.Append(" AND address = @address ");

        return con.ExecuteScalarAsync<uint>(new CommandDefinition(query.ToString(), new { poolId, address }, cancellationToken: ct));
    }
}
