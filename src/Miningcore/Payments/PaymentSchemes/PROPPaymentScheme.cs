using System.Data;
using Miningcore.Mining;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Util;
using NLog;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments.PaymentSchemes;

/// <summary>
/// PROP payout scheme implementation
/// </summary>
// ReSharper disable once InconsistentNaming
public class PROPPaymentScheme : IPayoutScheme
{
    public PROPPaymentScheme(
        IConnectionFactory cf,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(balanceRepo);

        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
    }

    private readonly IBalanceRepository balanceRepo;
    private readonly IShareRepository shareRepo;
    private static readonly ILogger logger = LogManager.GetLogger("PROP Payment");

    #region IPayoutScheme

    public async Task UpdateBalancesAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, IPayoutHandler payoutHandler,
        Block block, decimal blockReward, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var shares = new Dictionary<string, double>();
        var rewards = new Dictionary<string, decimal>();
        await CalculateRewardsAsync(con, tx, pool, payoutHandler, block, blockReward, shares, rewards, ct);

        // update balances
        foreach(var address in rewards.Keys)
        {
            var amount = rewards[address];

            if(amount > 0)
            {
                logger.Info(() => $"Crediting {address} with {payoutHandler.FormatAmount(amount)} for {FormatUtil.FormatQuantity(shares[address])} ({shares[address]}) shares for block {block.BlockHeight}");
                await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, address, amount, $"Reward for {FormatUtil.FormatQuantity(shares[address])} shares for block {block.BlockHeight}");
            }
        }

        // diagnostics
        var totalShareCount = shares.Values.Sum();
        var totalRewards = rewards.Values.ToList().Sum(x => x);

        if(totalRewards > 0)
            logger.Info(() => $"{FormatUtil.FormatQuantity((double) totalShareCount)} ({Math.Round(totalShareCount, 2)}) shares contributed to a total payout of {payoutHandler.FormatAmount(totalRewards)} ({totalRewards / blockReward * 100:0.00}% of block reward) to {rewards.Keys.Count} addresses");
    }

    #endregion // IPayoutScheme

    internal async Task<DateTime?> CalculateRewardsAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, IPayoutHandler payoutHandler, Block block, decimal blockReward,
        Dictionary<string, double> shares, Dictionary<string, decimal> rewards, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var done = false;
        var cursor = Guid.NewGuid();
        var pageSize = 100000;
        var currentPage = 0;
        var blockRewardRemaining = blockReward;
        DateTime? shareCutOffDate = null;
        var scores = new ProportionalRewardWeights();

        await shareRepo.OpenPropRewardCursorAsync(con, tx, cursor, poolConfig.Id, block.Created, ct);
        while(!done)
        {
            logger.Info(() => $"Fetching page {currentPage} of shares for pool {poolConfig.Id}, block {block.BlockHeight}");

            ct.ThrowIfCancellationRequested();
            var page = await shareRepo.ReadRewardPageAsync(con, tx, cursor, poolConfig.Id, block.Created, false, pageSize, ct);
            currentPage++;

            for(var i = 0; i < page.Length; i++)
            {
                var share = page[i];
                var address = share.Miner;
                var shareDiffAdjusted = payoutHandler.AdjustShareDifficulty(share.Difficulty);
                ShareRewardMath.ValidateShare(share, shareDiffAdjusted, block.BlockHeight, logger);

                // record attributed shares for diagnostic purposes
                if(!shares.ContainsKey(address))
                    shares[address] = shareDiffAdjusted;
                else
                    shares[address] += shareDiffAdjusted;

                scores.Add(address, shareDiffAdjusted, share.NetworkDifficulty);

                // set the cutoff date to clean up old shares after a successful payout
                if(shareCutOffDate == null || share.Created > shareCutOffDate)
                    shareCutOffDate = share.Created;
            }

            if(page.Length < pageSize)
            {
                done = true;
                break;
            }

            done = page.Length <= 0;
        }

        if(scores.Total > 0)
        {
            // build rewards for all addresses that contributed to the round
            foreach(var fraction in scores.Fractions)
            {
                // Decimal fraction rounding must not allocate beyond the round.
                var reward = Math.Min(fraction.Value * blockReward, blockRewardRemaining);
                if(reward > 0)
                    rewards[fraction.Key] = reward;
                blockRewardRemaining -= reward;
            }
        }

        // this should never happen
        if(blockRewardRemaining <= 0 && !done)
            throw new OverflowException("blockRewardRemaining < 0");

        logger.Info(() => $"Balance-calculation for pool {poolConfig.Id}, block {block.BlockHeight} completed with normalized work {scores.Total:0.####}");

        return shareCutOffDate;
    }

}
