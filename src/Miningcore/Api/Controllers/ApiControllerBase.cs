using System.Net;
using System.Data;
using Miningcore.Extensions;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Autofac;
using AutoMapper;
using Microsoft.AspNetCore.Mvc;
using Miningcore.Configuration;
using Miningcore.Persistence;

namespace Miningcore.Api.Controllers;

public abstract class ApiControllerBase : ControllerBase
{
    protected const int MaximumBlockPageSize = 100;

    protected ApiControllerBase(IComponentContext ctx)
    {
        mapper = ctx.Resolve<IMapper>();
        clusterConfig = ctx.Resolve<ClusterConfig>();
        cf = ctx.Resolve<IConnectionFactory>();
    }

    protected readonly ClusterConfig clusterConfig;
    protected readonly IConnectionFactory cf;
    protected readonly IMapper mapper;

    protected async Task<T> WithAccountingLedgerAsync<T>(Func<IDbConnection, IDbTransaction, Task<T>> action,
        IsolationLevel? standaloneIsolation = null, CancellationToken ct = default)
    {
        try
        {
            var db = PgConnectionFactory.ForLocalAccounting(cf);
            if(db is not PgConnectionFactory { RequiresWalletBinding: true } financial)
            {
                if(standaloneIsolation.HasValue)
                    return await db.RunTx(action,isolation:standaloneIsolation.Value,ct:ct);
                using var con = db is ICancellableConnectionFactory cancellable
                    ? await cancellable.OpenConnectionAsync(ct) : await db.OpenConnectionAsync();
                ct.ThrowIfCancellationRequested();
                return await action(con,null);
            }
            return await db.RunTx(async (con,tx) =>
            {
                try { await financial.PinWalletLedgerAsync(con,tx,ct); }
                catch(LedgerVerificationException) { throw new ApiException("The accounting tables cannot be verified", HttpStatusCode.ServiceUnavailable); }
                catch(Npgsql.NpgsqlException) when(!ct.IsCancellationRequested)
                {
                    throw new ApiException("The accounting tables cannot be verified", HttpStatusCode.ServiceUnavailable);
                }
                return await action(con,tx);
            },ct:ct);
        }
        catch(LedgerNamespaceChangedException)
        {
            throw new ApiException("The accounting schema changed", HttpStatusCode.ServiceUnavailable);
        }
        catch(Persistence.Postgres.PostgresConnectionException)
        {
            throw new ApiException("The accounting database is unavailable", HttpStatusCode.ServiceUnavailable);
        }
    }

    protected PoolConfig GetPoolNoThrow(string poolId)
    {
        if(string.IsNullOrEmpty(poolId))
            return null;

        var pool = clusterConfig.Pools.FirstOrDefault(x => x.Id == poolId && x.Enabled);
        return pool;
    }

    protected PoolConfig FindPoolIncludingDisabled(string poolId)
    {
        if(string.IsNullOrEmpty(poolId))
            return null;

        return clusterConfig.Pools.FirstOrDefault(x => x.Id == poolId);
    }

    protected PoolConfig GetPool(string poolId)
    {
        if(string.IsNullOrEmpty(poolId))
            throw new ApiException("Invalid pool id", HttpStatusCode.NotFound);

        var pool = clusterConfig.Pools.FirstOrDefault(x => x.Id == poolId && x.Enabled);

        if(pool == null)
            throw new ApiException($"Unknown pool {poolId}", HttpStatusCode.NotFound);

        return pool;
    }

    internal static string NormalizeMinerAddress(PoolConfig pool, string address) =>
        pool?.Template?.Family == CoinFamily.Ethereum
            ? address?.ToLowerInvariant()
            : address;
}
