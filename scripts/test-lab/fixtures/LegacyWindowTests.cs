// Compile only with RC.3's test project. The RC.4 allocator uses different defaults.
using System;
using System.Data;
using System.Threading;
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
    [InlineData(PayoutScheme.PPLNS, null)]
    [InlineData(PayoutScheme.PPLNS, "{}")]
    [InlineData(PayoutScheme.PPLNSBF, null)]
    [InlineData(PayoutScheme.PPLNSBF, "{}")]
    [InlineData(PayoutScheme.PPLNSBF, "{\"blockFinderPercentage\":7}")]
    public async Task OriginalRoundRequiresPositiveWindow(PayoutScheme kind, string json)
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
        shares.ReadSharesBeforeAsync(read, "legacy", block.Created, true, Arg.Any<int>(), default)
            .Returns(new[] { new Share { PoolId = "legacy", Miner = "finder", Created = block.Created,
                Difficulty = 200, NetworkDifficulty = 100 } });
        IPayoutScheme scheme = kind == PayoutScheme.PPLNS
            ? new PPLNSPaymentScheme(factory, shares, blocks, balances)
            : new PPLNSBFPaymentScheme(factory, shares, blocks, balances);
        Task Allocate() => scheme.UpdateBalancesAsync(write, tx, pool, handler, block, 50m, default);
        if(json == null)
        {
            await Allocate();
            await balances.Received(1).AddAmountAsync(write, tx, "legacy", "finder", 50m, Arg.Any<string>());
        }
        else
        {
            await Assert.ThrowsAsync<DivideByZeroException>(Allocate);
            Assert.Empty(balances.ReceivedCalls());
        }
    }
}
