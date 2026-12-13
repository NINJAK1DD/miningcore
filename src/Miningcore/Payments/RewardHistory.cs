using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Persistence.Model;

namespace Miningcore.Payments;

// A custodial pool has one share history, even across a change of mining mode.
internal static class RewardHistory
{
    internal static bool IsMergedCurrency(PoolConfig pool) => pool.Template is BitcoinTemplate coin &&
        (string.Equals(coin.Symbol, "DOGE", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(coin.Symbol, "LTC", StringComparison.OrdinalIgnoreCase));

    internal static bool IsShared(PoolConfig pool) =>
        pool.PaymentProcessing?.PayoutScheme is PayoutScheme.PROP or PayoutScheme.PPLNS or PayoutScheme.PPLNSBF;

    private static bool IsCustodial(Block block) =>
        block != null && block.Type != "bitcoin-coinbase-direct" && !BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block);

    internal static bool Protected(PoolConfig pool, Block block) =>
        IsCustodial(block) && (block.IsMergedReward || OrdinaryRewardPolicy.IsCustodialCoin(pool));

    internal static long? HeightLimit(PoolConfig pool, Block block) =>
        Protected(pool, block) || pool.Template is BeamCoinTemplate && IsCustodial(block)
            ? checked((long) block.BlockHeight) : null;
}
