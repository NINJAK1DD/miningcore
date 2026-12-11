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

    internal static long? HeightLimit(PoolConfig pool, Block block)
    {
        if(block == null || block.Type == "bitcoin-coinbase-direct" || BitcoinPayoutHandler.IsDirectCoinbaseSettlement(block))
            return null;

        return block.IsMergedReward || IsMergedCurrency(pool) || pool.Template is BeamCoinTemplate
            ? checked((long) block.BlockHeight) : null;
    }
}
