using System.Data;
using AutoMapper;
using Dapper;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;

namespace Miningcore.Persistence.Postgres.Repositories;

public class BalanceRepository : IBalanceRepository
{
    public BalanceRepository(IMapper mapper)
    {
        this.mapper = mapper;
    }

    private readonly IMapper mapper;

    public async Task<int> AddAmountAsync(IDbConnection con, IDbTransaction tx, string poolId, string address, decimal amount, string usage, params string[] tags)
    {
        var now = DateTime.UtcNow;

        // record balance change
        var query = @"INSERT INTO balance_changes(poolid, address, amount, usage, tags, created)
            VALUES(@poolid, @address, @amount, @usage, @tags, @created)";

        var balanceChange = new Entities.BalanceChange
        {
            PoolId = poolId,
            Created = now,
            Address = address,
            Amount = amount,
            Usage = usage,
            Tags = tags
        };

        await con.ExecuteAsync(query, balanceChange, tx);

        // update balance
        query = "SELECT * FROM balances WHERE poolid = @poolId AND address = @address";

        var balance = (await con.QueryAsync<Entities.Balance>(query, new { poolId, address }, tx))
            .FirstOrDefault();

        if(balance == null)
        {
            balance = new Entities.Balance
            {
                PoolId = poolId,
                Created = now,
                Address = address,
                Amount = amount,
                Updated = now
            };

            query = @"INSERT INTO balances(poolid, address, amount, created, updated)
                VALUES(@poolid, @address, @amount, @created, @updated)";

            return await con.ExecuteAsync(query, balance, tx);
        }

        else
        {
            query = @"UPDATE balances SET amount = amount + @amount, updated = now() at time zone 'utc'
                WHERE poolid = @poolId AND address = @address";

            return await con.ExecuteAsync(query, new
            {
                poolId,
                address,
                amount
            }, tx);
        }
    }

    public async Task<decimal> GetBalanceAsync(IDbConnection con, IDbTransaction tx, string poolId, string address)
    {
        const string query = @"SELECT amount FROM balances WHERE poolid = @poolId AND address = @address";

        return await con.QuerySingleOrDefaultAsync<decimal>(query, new { poolId, address }, tx);
    }

    public async Task<decimal> GetBalanceAsync(IDbConnection con, string poolId, string address)
    {
        const string query = @"SELECT amount FROM balances WHERE poolid = @poolId AND address = @address";

        return await con.QuerySingleOrDefaultAsync<decimal>(query, new { poolId, address });
    }

    private const string EligibleBalances = @" FROM balances b
            LEFT JOIN miner_settings ms ON ms.poolid = b.poolid AND ms.address = b.address
            WHERE b.poolid = @poolId AND b.amount >= COALESCE(ms.paymentthreshold, @minimum)";
    public async Task<Balance[]> GetPoolBalancesOverThresholdAsync(IDbConnection con, string poolId, decimal minimum)
    {
        return (await con.QueryAsync<Entities.Balance>("SELECT b.*"+EligibleBalances, new { poolId, minimum }))
            .Select(mapper.Map<Balance>)
            .ToArray();
    }

    private sealed class BeamBalance : Entities.Balance { public string Ledger { get; set; } }

    // Capture physical identity in the SELECT that actually supplies the recipients.
    internal const string BeamBalanceLedger = @"(SELECT format('%s/%s/%s/%s',current_database(),l.claims::oid,bal.oid,ms.oid)
        FROM miningcore_beam_control.ledgers l JOIN pg_catalog.pg_class c ON c.oid=l.claims
        JOIN pg_catalog.pg_class bal ON bal.relnamespace=c.relnamespace AND bal.oid='balances'::regclass
        JOIN pg_catalog.pg_class ms ON ms.relnamespace=c.relnamespace AND ms.oid='miner_settings'::regclass
        WHERE c.oid='beam_proof_claims'::regclass AND bal.relkind IN ('r','p') AND ms.relkind IN ('r','p')
            AND NOT row_security_active(bal.oid) AND NOT row_security_active(ms.oid))";

    public async Task<(string Ledger,Balance[] Balances)> GetBeamBalancesOverThresholdAsync(IDbConnection con, string poolId, decimal minimum)
    {
        var rows=(await con.QueryAsync<BeamBalance>("SELECT b.*, "+BeamBalanceLedger+" AS ledger"+EligibleBalances,
            new {poolId,minimum})).AsList();
        return (rows.FirstOrDefault()?.Ledger,rows.Select(x=>mapper.Map<Balance>((Entities.Balance)x)).ToArray());
    }

    public Task<int> GetBalanceChangeCountByTagAsync(IDbConnection con, IDbTransaction tx, string poolId, string tag)
    {
        const string query = @"SELECT COUNT(*) FROM balance_changes WHERE poolid = @poolid AND @tag <@ tags";

        return con.ExecuteScalarAsync<int>(query, new { poolId, tag = new[] { tag } }, tx);
    }

    public async Task<BalanceChange[]> GetBalanceChangesByTagAsync(IDbConnection con, IDbTransaction tx, string poolId, string tag)
    {
        const string query = @"SELECT * FROM balance_changes WHERE poolid = @poolid
            AND @tag <@ tags
            ORDER BY created DESC";

        return (await con.QueryAsync<Entities.BalanceChange>(query, new { poolId, tag = new[] { tag } }, tx))
            .Select(mapper.Map<BalanceChange>)
            .ToArray();
    }
}
