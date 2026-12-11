using System.Data;
using Miningcore.Configuration;
using Miningcore.Mining;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Util;
using NLog;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments.PaymentSchemes;

/// <summary>
/// PPLNS payout scheme implementation
/// </summary>
// ReSharper disable once InconsistentNaming
public class PPLNSPaymentScheme : IPayoutScheme
{
    public PPLNSPaymentScheme(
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
    private static readonly ILogger logger = LogManager.GetLogger("PPLNS Payment");


    #region IPayoutScheme

    public async Task UpdateBalancesAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, IPayoutHandler payoutHandler,
        Block block, decimal blockReward, CancellationToken ct)
    {
        var poolConfig = pool.Config;

        // PPLNS window (see https://bitcointalk.org/index.php?topic=39832)
        var settings = PplnsSettings.Resolve(poolConfig.PaymentProcessing);

        // calculate rewards
        var shares = new Dictionary<string, double>();
        var rewards = new Dictionary<string, decimal>();
        var shareCutOffDate = await CalculateRewardsAsync(con, tx, pool, payoutHandler, settings.Factor, block, blockReward, shares, rewards, ct, settings.BlockFinderPercentage);

        // update balances
        foreach(var address in rewards.Keys)
        {
            var amount = rewards[address];

            if(amount > 0)
            {
                logger.Info(() => $"Crediting miner (identity withheld) with {payoutHandler.FormatAmount(amount)} for {FormatUtil.FormatQuantity(shares.GetValueOrDefault(address))} ({shares.GetValueOrDefault(address)}) shares for block {block.BlockHeight}");
                await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, address, amount, $"Reward for {FormatUtil.FormatQuantity(shares.GetValueOrDefault(address))} shares for block {block.BlockHeight}");
            }
        }

        // delete discarded shares
        if(shareCutOffDate.HasValue)
        {
            var cutOffCount = await shareRepo.CountSharesBeforeAsync(con, tx, poolConfig.Id, shareCutOffDate.Value, ct, RewardHistory.HeightLimit(poolConfig, block));

            if(cutOffCount > 0)
            {
                await LogDiscardedSharesAsync(con, tx, ct, poolConfig, block, shareCutOffDate.Value);

                logger.Info(() => $"Deleting {cutOffCount} discarded shares before {shareCutOffDate.Value:O}");
                await shareRepo.DeleteSharesBeforeAsync(con, tx, poolConfig.Id, shareCutOffDate.Value, ct, RewardHistory.HeightLimit(poolConfig, block));
            }
        }

        // diagnostics
        var totalShareCount = shares.Values.Sum();
        var totalRewards = rewards.Values.ToList().Sum(x => x);

        if(totalRewards > 0)
            logger.Info(() => $"{FormatUtil.FormatQuantity((double) totalShareCount)} ({Math.Round(totalShareCount, 2)}) shares contributed to a total payout of {payoutHandler.FormatAmount(totalRewards)} ({totalRewards / blockReward * 100:0.00}% of block reward) to {rewards.Keys.Count} addresses");
    }

    private async Task LogDiscardedSharesAsync(IDbConnection con, IDbTransaction tx, CancellationToken ct, PoolConfig poolConfig, Block block, DateTime value)
    {
        var shares = await shareRepo.GetDiscardedDifficultyAsync(con, tx, poolConfig.Id, value, ct, RewardHistory.HeightLimit(poolConfig, block));

        if(shares.Keys.Count > 0)
        {
            // sort addresses by shares
            var addressesByShares = shares.Keys.OrderByDescending(x => shares[x]);

            logger.Info(() => $"{FormatUtil.FormatQuantity(shares.Values.Sum())} ({shares.Values.Sum()}) total discarded shares, block {block.BlockHeight}");

            foreach(var address in addressesByShares)
                logger.Info(() => $"miner (identity withheld) = {FormatUtil.FormatQuantity(shares.GetValueOrDefault(address))} ({shares.GetValueOrDefault(address)}) discarded shares, block {block.BlockHeight}");
        }
    }

    #endregion // IPayoutScheme

    internal async Task<DateTime?> CalculateRewardsAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, IPayoutHandler payoutHandler, decimal window, Block block, decimal blockReward,
        Dictionary<string, double> shares, Dictionary<string, decimal> rewards, CancellationToken ct, decimal finderPercentage = 0m)
    {
        var poolConfig = pool.Config;
        var done = false;
        var cursor = Guid.NewGuid();
        var pageSize = 50000;
        var currentPage = 0;
        var allocation = new WindowAllocation(window);
        DateTime? shareCutOffDate = null;

        while(!done)
        {
            logger.Info(() => $"Fetching page {currentPage} of shares for pool {poolConfig.Id}, block {block.BlockHeight}");

            ct.ThrowIfCancellationRequested();
            var page = await shareRepo.ReadRewardPageAsync(con, tx, cursor, poolConfig.Id, block.Created, currentPage == 0, pageSize, ct, RewardHistory.HeightLimit(poolConfig, block));
            currentPage++;

            for(var i = 0; !done && i < page.Length; i++)
            {
                var share = page[i];

                var address = share.Miner;
                var shareDiffAdjusted = payoutHandler.AdjustShareDifficulty(share.Difficulty);
                ShareRewardMath.ValidateShare(share, shareDiffAdjusted, block.BlockHeight, logger);

                // record attributed shares for diagnostic purposes
                shares[address] = shares.GetValueOrDefault(address) + shareDiffAdjusted;
                done = allocation.Add(address, shareDiffAdjusted, share.NetworkDifficulty);
                if(done) shareCutOffDate = share.Created;
            }

            if(page.Length < pageSize)
                break;

        }

        allocation.Allocate(blockReward, finderPercentage, block.Miner, rewards);

        return shareCutOffDate;
    }

}
