using System.Data;
using Miningcore.Mining;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using NLog;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments.PaymentSchemes;

/// <summary>
/// SOLO payout scheme implementation
/// </summary>
/// ReSharper disable once InconsistentNaming
public class SOLOPaymentScheme : IPayoutScheme
{
    public SOLOPaymentScheme(
        IShareRepository shareRepo,
        IBalanceRepository balanceRepo)
    {
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(balanceRepo);

        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
    }

    private readonly IBalanceRepository balanceRepo;
    private readonly IShareRepository shareRepo;
    private static readonly ILogger logger = LogManager.GetLogger("SOLO Payment");

    #region IPayoutScheme

    public async Task UpdateBalancesAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, IPayoutHandler payoutHandler,
        Block block, decimal blockReward, CancellationToken ct)
    {
        var poolConfig = pool.Config;

        // calculate rewards
        var rewards = new Dictionary<string, decimal>();
        var shareCutOffDate = CalculateRewards(block, blockReward, rewards, ct);

        // update balances
        foreach(var address in rewards.Keys)
        {
            var amount = rewards[address];

            if(amount > 0)
            {
                logger.Info(() => $"Crediting finder (identity withheld) with {payoutHandler.FormatAmount(amount)} for block {block.BlockHeight}");

                await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, address, amount, $"Reward for block {block.BlockHeight}");
            }
        }

        // delete discarded shares
        // Legacy Zano shares carry no original scheme. Retain them for
        // reconciliation rather than deleting them on a new SOLO win (#334).
        if(shareCutOffDate.HasValue && !block.DeferSoloCleanup && poolConfig.Template is not Miningcore.Configuration.ZanoCoinTemplate)
        {
            if(poolConfig.Template is Miningcore.Configuration.BeamCoinTemplate)
            {
                // A later uncontested win does not resolve an earlier claim by this miner.
                await shareRepo.DeleteSettledBeamSoloSharesAsync(con, tx, poolConfig.Id, block.Miner, checked((long)block.BlockHeight), block.Created, ct);
                return;
            }
            var window=block.CleanupWindow ?? SoloCleanupWindow.Capture(poolConfig.Id,block);
            await shareRepo.DeleteSettledSoloSharesAsync(con,tx,window.PoolId,window.Miner,window.Height,window.Created,ct);
        }
    }

    #endregion // IPayoutScheme

    private DateTime? CalculateRewards(Block block, decimal blockReward, Dictionary<string, decimal> rewards, CancellationToken ct)
    {
        rewards[block.Miner] = blockReward;

        return block.Created;
    }
}
