using System.Data;
using Dapper;
using Miningcore.Blockchain.Zano.Configuration;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;

namespace Miningcore.Blockchain.Zano;

// Temporary qualification boundary (#334). Use resolved templates, not a
// configurable coin name. Neither pausing nor moving the wallet removes risk.
internal static class ZanoDeployment
{
    internal static void Validate(ClusterConfig cluster)
    {
        foreach(var pool in cluster.Pools.Where(p => p.Enabled &&
            (p.Template is ZanoCoinTemplate || p.Template?.Family == CoinFamily.Zano)))
        {
            if(pool.PaymentProcessing?.PayoutScheme != PayoutScheme.SOLO)
                throw Refuse(pool, "Only SOLO is temporarily supported, even with local payments disabled. " +
                    "Disable this pool; never convert a pooled ledger to SOLO.");
            if(pool.EnableInternalStratum != true || cluster.ShareRelay != null || cluster.ShareRelays?.Length > 0 ||
                pool.Extra.SafeExtensionDataAs<ZanoPoolConfigExtra>()?.BtStream != null ||
                cluster.Persistence?.Postgres == null)
                throw Refuse(pool, "SOLO requires local Stratum, PostgreSQL and direct daemon templates; " +
                    "share relays and btStream are temporarily unsupported.");
        }
    }

    private static PoolStartupException Refuse(PoolConfig pool, string reason) =>
        new($"Pool '{pool.Id}': Zano safety restriction (#334). {reason} See docs/zano-solo.md.", pool.Id);

    // Older releases did not record allocation terms. A pending block must
    // never become a finder award just because an operator edited the config.
    internal static async Task VerifyHistoryAsync(IDbConnection con, PoolConfig pool, CancellationToken ct)
    {
        if(string.IsNullOrEmpty(pool.OrdinaryRewardPolicy) ||
            await con.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS(SELECT FROM blocks WHERE poolid=@id AND
                    ordinaryrewardpolicy COLLATE "C" IS DISTINCT FROM @policy)
                OR (NOT EXISTS(SELECT FROM blocks WHERE poolid=@id AND status='confirmed') AND
                    (EXISTS(SELECT FROM balances WHERE poolid=@id) OR
                     EXISTS(SELECT FROM balance_changes WHERE poolid=@id) OR
                     EXISTS(SELECT FROM payments WHERE poolid=@id)))
                """, new { pool.Id, policy = pool.OrdinaryRewardPolicy }, cancellationToken: ct)))
            throw Refuse(pool, "Unverified previous accounting terms. Preserve and reconcile the original ledger; " +
                "use a fresh pool ID for new SOLO work.");
    }
}
