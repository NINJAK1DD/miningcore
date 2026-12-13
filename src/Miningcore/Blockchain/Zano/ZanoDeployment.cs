using System.Data;
using Newtonsoft.Json.Linq;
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
    // The pinned wallet allows 32 outputs in total. Always reserve one for change.
    internal const int MaximumStandardDestinations = 31;

    internal static bool IsZano(PoolConfig pool) =>
        pool.Template is ZanoCoinTemplate || pool.Template?.Family == CoinFamily.Zano;

    internal static ZanoCoinTemplate RequireTerms(PoolConfig pool)
    {
        if(pool.Template is not ZanoCoinTemplate coin)
            throw Refuse(pool, "Zano requires a resolved Zano coin template.");
        if(coin.SmallestUnit != 1_000_000_000_000m || coin.BlockrewardMultiplier is <= 0 or > 1 ||
            decimal.Round(coin.BlockrewardMultiplier, 12) != coin.BlockrewardMultiplier)
            throw Refuse(pool, "Zano requires smallestUnit=1000000000000 and blockrewardMultiplier in (0,1] with at most 12 decimal places.");
        return coin;
    }

    // Both the immutable policy and the wallet use exactly these effective values.
    internal static ZanoPoolPaymentProcessingConfigExtra WalletTerms(PoolConfig pool)
    {
        if(!pool.PaymentProcessing.Extra.TryExtensionDataAs<ZanoPoolPaymentProcessingConfigExtra>(out var options, out _))
            throw Refuse(pool, "Invalid wallet fee or transfer configuration.");
        options ??= new();
        options.MaxFee ??= ZanoConstants.MinimumTransactionFee;
        if(options.MaxFee < ZanoConstants.MinimumTransactionFee)
            throw Refuse(pool, $"maxFee must be at least {ZanoConstants.MinimumTransactionFee} atomic units.");
        options.MaximumDestinationPerTransfer ??= MaximumStandardDestinations;
        if(options.MaximumDestinationPerTransfer is < 1 or > MaximumStandardDestinations)
            throw Refuse(pool, "maximumDestinationPerTransfer must be between 1 and 31 (reserve one output for change).");
        return options;
    }

    internal static void VerifyNetworkFee(PoolConfig pool, JToken info, ulong fee)
    {
        if(info is not JObject data || data["minimum_fee"] is not { Type: JTokenType.Integer } minimum ||
            !ulong.TryParse(minimum.ToString(), out var required) || required == 0 || required > fee)
            throw Refuse(pool, "Cannot verify daemon minimum_fee within bound maxFee. Hold settlement; " +
                "check the daemon and reconcile existing terms before changing pool IDs.");
    }

    internal static void Validate(ClusterConfig cluster)
    {
        foreach(var pool in cluster.Pools.Where(p => p.Enabled && IsZano(p)))
        {
            RequireTerms(pool);
            if(pool.PaymentProcessing?.PayoutScheme != PayoutScheme.SOLO)
                throw Refuse(pool, "Only SOLO is temporarily supported, even with local payments disabled. " +
                    "Disable this pool; never convert a pooled ledger to SOLO.");
            WalletTerms(pool);
            if(pool.RewardRecipients?.Any(r => r.Address?.IndexOfAny(['#', '.']) >= 0) == true)
                throw Refuse(pool, "Separate payment IDs are unsupported for reward destinations.");
            if(pool.EnableInternalStratum != true || cluster.ShareRelay != null || cluster.ShareRelays?.Length > 0 ||
                pool.Extra.SafeExtensionDataAs<ZanoPoolConfigExtra>()?.BtStream != null ||
                cluster.Persistence?.Postgres == null)
                throw Refuse(pool, "SOLO requires local Stratum, PostgreSQL and direct daemon templates; " +
                    "share relays and btStream are temporarily unsupported.");
        }
    }

    private static PoolStartupException Refuse(PoolConfig pool, string reason) =>
        new($"Pool '{pool.Id}': Zano safety restriction (#334). {reason} See docs/zano-solo.md.", pool.Id);

    // Deliberately lifetime-bound: even confirmed blocks can back an outstanding
    // balance whose conversion to wallet atomic units must never change.
    internal static async Task VerifyHistoryAsync(IDbConnection con, PoolConfig pool, CancellationToken ct)
    {
        if(string.IsNullOrEmpty(pool.OrdinaryRewardPolicy) ||
            pool.OrdinaryRewardPolicy != Payments.OrdinaryRewardPolicy.Capture(pool) ||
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
