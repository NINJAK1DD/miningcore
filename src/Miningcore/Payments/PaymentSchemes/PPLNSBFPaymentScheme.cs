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
/// PPLNSBF payout scheme implementation
/// </summary>
// ReSharper disable once InconsistentNaming
public class PPLNSBFPaymentScheme : IPayoutScheme
{
    public PPLNSBFPaymentScheme(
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
    private static readonly ILogger logger = LogManager.GetLogger("PPLNSBF Payment");


    internal sealed class Config
    {
        public decimal Factor { get; set; } = 2m;
        public decimal BlockFinderPercentage { get; set; } = 5m;
        internal static Config Resolve(Newtonsoft.Json.Linq.JToken token) => token?.ToObject<Config>() ?? new();
    }

    #region IPayoutScheme

    public async Task UpdateBalancesAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, IPayoutHandler payoutHandler,
        Block block, decimal blockReward, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var payoutConfig = poolConfig.PaymentProcessing.PayoutSchemeConfig;

        // PPLNS window (see https://bitcointalk.org/index.php?topic=39832)
        var config = Config.Resolve(payoutConfig);

        // calculate rewards
        var shares = new Dictionary<string, double>();
        var rewards = new Dictionary<string, decimal>();
        var shareCutOffDate = await CalculateRewardsAsync(con, tx, pool, payoutHandler, config, block, blockReward, shares, rewards, ct);

        // update balances
        foreach(var address in rewards.Keys)
        {
            var amount = rewards[address];

            if(amount > 0)
            {
                // A finder bonus is payable even when that miner has no work
                // inside the retained window. Diagnostics must not block it.
                var contributed = shares.GetValueOrDefault(address);
                logger.Info(() => $"Crediting {address} with {payoutHandler.FormatAmount(amount)} for {FormatUtil.FormatQuantity(contributed)} ({contributed}) shares for block {block.BlockHeight}");
                await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, address, amount, $"Reward for {FormatUtil.FormatQuantity(contributed)} shares for block {block.BlockHeight}");
            }
        }

        // delete discarded shares
        if(shareCutOffDate.HasValue)
        {
            var cutOffCount = await shareRepo.CountSharesBeforeAsync(con, tx, poolConfig.Id, shareCutOffDate.Value, ct);

            if(cutOffCount > 0)
            {
                await LogDiscardedSharesAsync(con, tx, ct, poolConfig, block, shareCutOffDate.Value);

                logger.Info(() => $"Deleting {cutOffCount} discarded shares before {shareCutOffDate.Value:O}");
                await shareRepo.DeleteSharesBeforeAsync(con, tx, poolConfig.Id, shareCutOffDate.Value, ct);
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
        var shares = await shareRepo.GetDiscardedDifficultyAsync(con, tx, poolConfig.Id, value, ct);

        if(shares.Keys.Count > 0)
        {
            // sort addresses by shares
            var addressesByShares = shares.Keys.OrderByDescending(x => shares[x]);

            logger.Info(() => $"{FormatUtil.FormatQuantity(shares.Values.Sum())} ({shares.Values.Sum()}) total discarded shares, block {block.BlockHeight}");

            foreach(var address in addressesByShares)
                logger.Info(() => $"{address} = {FormatUtil.FormatQuantity(shares[address])} ({shares[address]}) discarded shares, block {block.BlockHeight}");
        }
    }

    #endregion // IPayoutScheme

    private async Task<DateTime?> CalculateRewardsAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, IPayoutHandler payoutHandler, Config config, Block block, decimal blockReward,
        Dictionary<string, double> shares, Dictionary<string, decimal> rewards, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var window = config.Factor;
        // calculate the block finder reward (% of the block reward)
        var blockFinderPercentage = config.BlockFinderPercentage;
        var blockFinderReward = blockReward * (blockFinderPercentage / 100);
        var done = false;
        var cursor = Guid.NewGuid();
        var pageSize = 50000;
        var currentPage = 0;
        var accumulatedScore = 0.0m;
        var blockRewardRemaining = blockReward - blockFinderReward;
        DateTime? shareCutOffDate = null;

        // log the block finder reward
        logger.Info(() => $"Block finder reward: {payoutHandler.FormatAmount(blockFinderReward)} [{blockFinderPercentage}% of {payoutHandler.FormatAmount(blockReward)}] for block {block.BlockHeight} mined by {block.Miner}");

        // give block finder reward
        if(!rewards.ContainsKey(block.Miner))
            rewards[block.Miner] = blockFinderReward;
        else
            rewards[block.Miner] += blockFinderReward;

        while(!done)
        {
            logger.Info(() => $"Fetching page {currentPage} of shares for pool {poolConfig.Id}, block {block.BlockHeight}");

            ct.ThrowIfCancellationRequested();
            var page = await shareRepo.ReadRewardPageAsync(con, tx, cursor, poolConfig.Id, block.Created, currentPage == 0, pageSize, ct);
            currentPage++;

            for(var i = 0; !done && i < page.Length; i++)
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

                var score = ShareRewardMath.WindowScore(shareDiffAdjusted, share.NetworkDifficulty, window - accumulatedScore);

                // if accumulated score would cross threshold, cap it to the remaining value
                if(accumulatedScore + score >= window)
                {
                    score = window - accumulatedScore;
                    shareCutOffDate = share.Created;
                    done = true;
                }

                // calculate reward
                var reward = score * (blockReward - blockFinderReward) / window;
                accumulatedScore += score;
                blockRewardRemaining -= reward;

                // this should never happen
                if(blockRewardRemaining <= 0 && !done)
                    throw new OverflowException("blockRewardRemaining < 0");

                if(reward > 0)
                {
                    // accumulate miner reward
                    if(!rewards.ContainsKey(address))
                        rewards[address] = reward;
                    else
                        rewards[address] += reward;
                }
            }

            if(page.Length < pageSize)
                break;

        }

        logger.Info(() => $"Balance-calculation for pool {poolConfig.Id}, block {block.BlockHeight} completed with accumulated score {accumulatedScore:0.####} ({(accumulatedScore / window) * 100:0.#}%)");

        return shareCutOffDate;
    }

}
