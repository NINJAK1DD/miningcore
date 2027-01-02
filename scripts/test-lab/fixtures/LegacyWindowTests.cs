// Compile only with RC.3's test project. The RC.4 allocator uses different defaults.
using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Miningcore.Configuration;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public class LegacyWindowTests
{
    [Theory]
    [InlineData(PayoutScheme.PPLNS, null, 0)]
    [InlineData(PayoutScheme.PPLNS, "{}", null)]
    [InlineData(PayoutScheme.PPLNSBF, null, 5)]
    [InlineData(PayoutScheme.PPLNSBF, "{\"factor\":2}", 0)]
    [InlineData(PayoutScheme.PPLNSBF, "{\"factor\":2,\"blockFinderPercentage\":0}", 0)]
    [InlineData(PayoutScheme.PPLNSBF, "{}", null)]
    [InlineData(PayoutScheme.PPLNSBF, "{\"blockFinderPercentage\":7}", null)]
    public async Task OriginalRoundPreservesWindowAndFinderTerms(PayoutScheme kind, string json,
        int? expectedFinderPercent)
    {
        var factory = Substitute.For<IConnectionFactory>();
        var read = Substitute.For<IDbConnection>();
        var write = Substitute.For<IDbConnection>();
        var tx = Substitute.For<IDbTransaction>();
        factory.OpenConnectionAsync().Returns(Task.FromResult(read));
        var shares = Substitute.For<IShareRepository>();
        var balances = Substitute.For<IBalanceRepository>();
        var blocks = Substitute.For<IBlockRepository>();
        var handler = Substitute.For<IPayoutHandler>();
        handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(call => call.Arg<double>());
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(new PoolConfig { Id = "legacy", PaymentProcessing = new() {
            Enabled = true, PayoutScheme = kind, PayoutSchemeConfig = json == null ? null : JObject.Parse(json) } });
        var block = new Block { PoolId = "legacy", Miner = "finder", BlockHeight = 100,
            Created = DateTime.UnixEpoch, Status = BlockStatus.Pending };
        // The finder has no window shares. Only a finder bonus can credit that address.
        shares.ReadSharesBeforeAsync(read, "legacy", block.Created, true, Arg.Any<int>(), default)
            .Returns(new[] { new Share { PoolId = "legacy", Miner = "worker", Created = block.Created,
                Difficulty = 200, NetworkDifficulty = 100 } });
        IPayoutScheme scheme = kind == PayoutScheme.PPLNS
            ? new PPLNSPaymentScheme(factory, shares, blocks, balances)
            : new PPLNSBFPaymentScheme(factory, shares, blocks, balances);
        const decimal reward = 50m;
        Task Allocate() => scheme.UpdateBalancesAsync(write, tx, pool, handler, block, reward, default);
        if(!expectedFinderPercent.HasValue)
        {
            await Assert.ThrowsAsync<DivideByZeroException>(Allocate);
            Assert.Empty(balances.ReceivedCalls());
            return;
        }

        await Allocate();
        var bonus = reward * expectedFinderPercent.Value / 100m;
        await balances.Received(1).AddAmountAsync(write, tx, "legacy", "worker", reward - bonus, Arg.Any<string>());
        if(bonus > 0)
            await balances.Received(1).AddAmountAsync(write, tx, "legacy", "finder", bonus, Arg.Any<string>());
        else
            await balances.DidNotReceive().AddAmountAsync(write, tx, "legacy", "finder", Arg.Any<decimal>(), Arg.Any<string>());

        var credits = balances.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IBalanceRepository.AddAmountAsync))
            .Select(call => (decimal) call.GetArguments()[4]).ToArray();
        Assert.Equal(bonus > 0 ? 2 : 1, credits.Length);
        Assert.Equal(reward, credits.Sum());
    }
}
