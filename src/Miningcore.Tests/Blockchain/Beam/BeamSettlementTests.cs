using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Dapper;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Tests.Blockchain.BitcoinBlake2b;
using Miningcore.Tests.Persistence.Postgres;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamSettlementTests
{
    [PostgresIntegrationFact]
    public async Task MissingFirstProofRetainsBothRoundsUntilOrderedSettlement()
    {
        await using var db = await BitcoinBlake2bLedgerProbe.CreateAsync(fullSchema: true);
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var shares = new ShareRepository(mapper);
        var balances = new BalanceRepository(mapper);
        using var services = new ContainerBuilder().Build();
        var cluster = new ClusterConfig { PaymentProcessing = new ClusterPaymentProcessingConfig() };
        var bus = Substitute.For<IMessageBus>();
        var notices = new ManualTimeProvider();
        var manager = new PayoutManager(services, db.Factory, blocks, shares, balances, cluster,
            bus, Substitute.For<IPayoutManagerLease>(), new ProcessStatus()) { BeamHoldClock = notices };
        var pool = Substitute.For<IMiningPool>();
        var config = new PoolConfig { Id = "beam", Template = new BeamCoinTemplate(),
            PaymentProcessing = new PoolPaymentProcessingConfig { PayoutScheme = PayoutScheme.PROP } };
        pool.Config.Returns(config);
        var handler = Substitute.For<IPayoutHandler>();
        handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c => c.Arg<double>());
        handler.UpdateBlockRewardBalancesAsync(Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            pool, Arg.Any<Block>(), Arg.Any<CancellationToken>()).Returns(c => Task.FromResult(c.Arg<Block>().Reward));
        IPayoutScheme scheme = new PROPPaymentScheme(db.Factory, shares, blocks, balances);
        var ct = CancellationToken.None;
        var start = DateTime.UtcNow.AddHours(-2);
        async Task<Block> Insert(int i, char digit, int? height = null, int? minute = null, string recipient = null)
        {
            var b = new Block { PoolId = config.Id, BlockHeight = (ulong)(height ?? (100 + i)), Miner = recipient ?? "miner-" + i,
                Hash = new string(digit, BeamConstants.SolutionSize + BeamConstants.NonceSize), Status = BlockStatus.Pending,
                Type = BeamConstants.UncertainBlockType, TransactionConfirmationData = i.ToString(),
                NetworkDifficulty = 1, Created = start.AddMinutes(minute ?? i) };
            Assert.True(await blocks.InsertAsync(db.Observer, null, b));
            var id = await db.Observer.QuerySingleAsync<long>("SELECT id FROM blocks WHERE poolid=@PoolId AND transactionconfirmationdata=@TransactionConfirmationData", b);
            return await db.Factory.RunTx((c,t) => blocks.GetBlockByIdForUpdateAsync(c,t,id));
        }
        async Task<bool> Classify(Block b, bool available)
        {
            var hash = new string('1', 64);
            return await BeamPayoutHandler.ClassifyCandidateAsync(b, 1000, available ?
                new GetBlockHeaderResponse { Height = b.BlockHeight, BlockHash = hash, Pow = b.Hash + "00000000" } : null,
                () => Task.FromResult(new GetBlockResponse { Height = b.BlockHeight, Hash = hash, Subsidy = 100000000 }));
        }
        Task Settle(Block b) => manager.RunBlockUpdateTransactionAsync(config, b,
            (c,t) => manager.ApplyConfirmedBlockAsync(c,t,pool,b,handler,scheme,ct));
        Task<int> CountShares() => db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares");
        Task<decimal> Balance(Block b) => db.Observer.ExecuteScalarAsync<decimal>("SELECT coalesce(sum(amount),0) FROM balances WHERE address=@Miner", b);

        var first = await Insert(1, 'a');
        var second = await Insert(2, 'b');
        await shares.BatchInsertAsync(db.Observer, null, new[] { first, second }.Select(b => new Miningcore.Persistence.Model.Share {
            PoolId = b.PoolId, BlockHeight = b.BlockHeight, Miner = b.Miner, IpAddress = "127.0.0.1",
            Created = b.Created, Difficulty = 1, NetworkDifficulty = 1 }).ToArray(), ct);
        Assert.False(await Classify(first, false));
        Assert.True(await Classify(second, true));
        second.BeamObservedTip = first.BlockHeight + 299;
        foreach(var shared in new[] { PayoutScheme.PPLNS, PayoutScheme.PPLNSBF, PayoutScheme.PROP })
        {
            config.PaymentProcessing.PayoutScheme = shared;
            await Settle(second);
            Assert.Equal(2, await CountShares());
        }
        Assert.Equal(2, await CountShares());
        Assert.Equal(0m, await Balance(first));
        Assert.Equal(0m, await Balance(second));
        void CheckEarlierAlerts(int count) => bus.Received(count).SendMessage(Arg.Is<AdminNotification>(n =>
            n.PoolId == "beam" && n.Message.Contains("earlier-pending")));
        CheckEarlierAlerts(0);
        second.BeamObservedTip++;
        await Settle(second);
        CheckEarlierAlerts(1);
        Assert.True(await Classify(first, true));
        await Settle(first);
        Assert.Equal(1, await CountShares());
        Assert.Equal(1m, await Balance(first));
        Assert.Equal(0m, await Balance(second));
        await Settle(second);
        await Settle(second); // retry must not pay twice
        Assert.Equal(0, await CountShares());
        Assert.Equal(1m, await Balance(first));
        Assert.Equal(1m, await Balance(second));

        // Historical settlement already pruned the shares: do not reconstruct an allocation.
        var missed = await Insert(0, 'c');
        var original = missed.Hash;
        Assert.True(await Classify(missed, true));
        await Settle(missed);
        var held = await db.Factory.RunTx((c,t) => blocks.GetBlockByIdForUpdateAsync(c,t,missed.Id));
        Assert.Equal(BlockStatus.Quarantined, held.Status);
        Assert.Equal(original, held.Hash);
        Assert.Equal(0m, await Balance(missed));
        var waiting = await Insert(3, 'd');
        Assert.True(await Classify(waiting, true));
        await Settle(waiting);
        await Settle(waiting);
        void CheckReminders(int count) => bus.Received(count).SendMessage(Arg.Is<AdminNotification>(n =>
            n.PoolId == "beam" && n.Importance == AdminNotificationImportance.FinancialOrSecurity &&
            n.Message.Contains("earlier-quarantined") && n.Message.Contains($"blocking row {missed.Id},")));
        CheckReminders(1);
        notices.AdvanceMonotonic(TimeSpan.FromMinutes(15));
        await Settle(waiting);
        CheckReminders(2);
        async Task AddShare(Block b) => await shares.BatchInsertAsync(db.Observer, null, new[] {
            new Miningcore.Persistence.Model.Share { PoolId = b.PoolId, BlockHeight = b.BlockHeight, Miner = b.Miner,
                IpAddress = "127.0.0.1", Created = b.Created, Difficulty = 1, NetworkDifficulty = 1 } }, ct);
        foreach(var mode in new[] { PayoutScheme.PROP, PayoutScheme.SOLO })
        {
            config.Id = "beam-duplicate-" + mode;
            config.PaymentProcessing.PayoutScheme = mode;
            if(mode == PayoutScheme.SOLO) scheme = new SOLOPaymentScheme(shares, balances);
            var one = await Insert(3, 'a', 200);
            var duplicate = await Insert(4, 'a', 200, recipient: mode == PayoutScheme.SOLO ? one.Miner : null);
            Assert.NotEqual(one.Id, duplicate.Id);
            await AddShare(one);
            await AddShare(duplicate);
            Assert.True(await Classify(one, true));
            Assert.True(await Classify(duplicate, true));
            await Task.WhenAll(Settle(one), Settle(duplicate));
            // A shared writer may have deferred while its predecessor was pending.
            await Settle(duplicate);
            var states = await db.Observer.QueryAsync<string>("SELECT status FROM blocks WHERE poolid=@Id ORDER BY status", config);
            Assert.Equal(new[] { "confirmed", "quarantined" }, states);
            Assert.Equal(1m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances WHERE poolid=@Id", config));
            Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            Assert.Equal(mode == PayoutScheme.SOLO ? 0 : 1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id", config));
            if(mode == PayoutScheme.SOLO)
                Assert.Equal(1m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT amount FROM balances WHERE poolid=@PoolId AND address=@Miner", one));
        }
        foreach(var reverse in new[] {false, true})
        {
            config.Id = "beam-disputed-" + reverse;
            var a = await Insert(3, 'a', 200);
            var b = await Insert(4, 'a', 200);
            await AddShare(a);
            await AddShare(b);
            Assert.True(await Classify(a, true));
            Assert.True(await Classify(b, true));
            var ordered = reverse ? new[]{b,a} : new[]{a,b};
            foreach(var claim in ordered) await Settle(claim);
            await Task.WhenAll(Settle(a), Settle(b));
            foreach(var claim in ordered)
            {
                Assert.Equal(0m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT coalesce(sum(amount),0) FROM balances WHERE poolid=@PoolId AND address=@Miner", claim));
                Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId AND miner=@Miner", claim));
                Assert.Equal("pending", await db.Observer.QuerySingleAsync<string>("SELECT status FROM blocks WHERE id=@Id", claim));
            }
            Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            bus.Received(1).SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == config.Id &&
                n.Message.Contains("conflicting-solo-recipient") && n.Message.Contains($"row {ordered[0].Id} at") &&
                n.Message.Contains($"blocking row {ordered[1].Id},")));
            var later = await Insert(5, 'c', 201, recipient: a.Miner);
            foreach(var h in new[] {197,198,199})
                await shares.BatchInsertAsync(db.Observer, null, new[] {new Miningcore.Persistence.Model.Share {
                    PoolId = a.PoolId, Miner = a.Miner, BlockHeight = (ulong)h, Created = a.Created.AddSeconds(h-200),
                    IpAddress = "127.0.0.1", Difficulty = 1, NetworkDifficulty = 1 }}, ct);
            Task<double?> Effort() => shares.GetMinerShareDifficultyBetweenAsync(db.Observer, a.PoolId,
                a.Miner, a.Created.AddMinutes(-1), a.Created, ct);
            var before = await Effort();
            Assert.Equal(4d, before);
            await AddShare(later);
            Assert.True(await Classify(later, true));
            await Settle(later);
            await Settle(later);
            Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            Assert.Equal(1m, await db.Observer.QuerySingleAsync<decimal>("SELECT amount FROM balances WHERE poolid=@PoolId AND address=@Miner", a));
            foreach(var claim in ordered)
                Assert.Equal(claim.Id == a.Id ? new long[] {197,198,199,200} : new long[] {200},
                    await db.Observer.QueryAsync<long>("SELECT blockheight FROM shares WHERE poolid=@PoolId AND miner=@Miner ORDER BY blockheight", claim));
            Assert.Equal(before, await Effort());
        }
        config.Id = "beam-consecutive-solo";
        var outstanding = await Insert(0, 'a', 500, recipient: "frequent");
        await AddShare(outstanding);
        for(var i = 1; i <= 16; i++)
        {
            var next = await Insert(i, 'b', 500 + i, recipient: "frequent");
            await AddShare(next);
            Assert.True(await Classify(outstanding, true));
            await Settle(outstanding);
            await Settle(outstanding);
            Assert.Equal(new[]{(long)next.BlockHeight}, await db.Observer.QueryAsync<long>(
                "SELECT blockheight FROM shares WHERE poolid=@Id", config));
            Assert.Equal(1d, await shares.GetMinerShareDifficultyBetweenAsync(db.Observer, config.Id,
                "frequent", outstanding.Created, next.Created, ct));
            Assert.Equal(i, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            outstanding = next;
        }

        foreach(var matches in new[]{ false, true })
        {
            config.Id = "beam-deferred-" + matches;
            cluster.Pools = new[] {config};
            using var recorder = new ShareRecorder(db.Factory, mapper, new Newtonsoft.Json.JsonSerializerSettings(),
                shares, blocks, cluster, bus);
            var proof = new string('a', BeamConstants.SolutionSize + BeamConstants.NonceSize);
            var evidence = new Miningcore.Blockchain.Share { PoolId = config.Id, BlockHeight = 250, Miner = "winner",
                Difficulty = 2, NetworkDifficulty = 4, Created = start, BlockOnly = true, IsBlockCandidate = true,
                BlockHash = proof, BlockType = BeamConstants.UncertainBlockType, TransactionConfirmationData = BeamDeferredCredit.Encode(2) };
            await recorder.PersistSharesAsync(new[]{evidence});
            Task<int> CreditRows() => db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id", config);
            async Task<Block> Load() => Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer, config.Id));
            var pending = await Load();
            Assert.Equal(BeamConstants.UncertainBlockType, pending.Type);
            Assert.Equal(0, await CreditRows());
            async Task Observe(Block block) => Assert.True(await BeamPayoutHandler.ClassifyCandidateAsync(block, 600,
                new GetBlockHeaderResponse {Height=250, BlockHash=new string('a',64), Pow=(matches ? proof : new string('b',proof.Length))+"00000000"},
                () => Task.FromResult(new GetBlockResponse {Height=250, Hash=new string('a',64), Subsidy=100000000})));
            await Observe(pending);
            if(!matches)
            {
                Assert.Equal(BlockStatus.Orphaned, pending.Status);
                await manager.RunBlockUpdateTransactionAsync(config, pending, (c,t) => blocks.UpdateBlockAsync(c,t,pending));
                Assert.Equal(0, await CreditRows());
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
                continue;
            }
            await recorder.PersistSharesAsync(new[]{evidence}); // recovery replay before settlement
            var replayed = (await blocks.GetPendingBlocksForPoolAsync(db.Observer, config.Id)).Single(b => b.Id != pending.Id);
            await Observe(replayed);
            await Task.WhenAll(Settle(pending), Settle(replayed));
            Assert.Equal(1, await CreditRows());
            Assert.Empty(await shares.GetRecentyUsedIpAddressesAsync(db.Observer, null, config.Id, "winner", ct));
            Assert.Equal(2d, await db.Observer.ExecuteScalarAsync<double>("SELECT difficulty FROM shares WHERE poolid=@Id", config));
            var released = await blocks.GetPendingBlocksForPoolAsync(db.Observer, config.Id);
            Assert.Equal(2, released.Length);
            foreach(var row in released)
            {
                Assert.Equal("250", row.TransactionConfirmationData);
                await Observe(row);
                await Settle(row);
                await Settle(row);
            }
            Assert.Equal(0, await CreditRows()); // SOLO consumed exactly the recovered share
            Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
        }
        config.Id = "beam-distinct-proofs";
        var known = await Insert(3, 'a', 200);
        var unrelated = await Insert(4, 'b', 200);
        await AddShare(known);
        await AddShare(unrelated);
        Assert.True(await Classify(known, true));
        await Settle(known);
        Assert.Equal(1m, await db.Observer.QuerySingleAsync<decimal>("SELECT amount FROM balances WHERE poolid=@PoolId AND address=@Miner", known));
        Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId AND miner=@Miner", unrelated));
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(known.BeamWinningProof[..BeamConstants.SolutionSize])));
        foreach(var missing in new string[] { null, "" })
        foreach(var evidence in new[] {digest, new string('0',64), "unresolved"})
        {
            config.Id = $"legacy-{missing == null}-{evidence}";
            var winner = await Insert(3, 'a', 200);
            var legacy = await Insert(4, 'b', 200);
            await db.Observer.ExecuteAsync("UPDATE blocks SET hash=@missing, transactionconfirmationdata=@evidence WHERE id=@Id",
                new {missing, evidence, legacy.Id});
            await AddShare(winner);
            await AddShare(legacy);
            Assert.True(await Classify(winner,true));
            await Settle(winner);
            var distinct = evidence == new string('0',64);
            Assert.Equal(distinct ? 1 : 0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            if(distinct)
                bus.DidNotReceive().SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == config.Id && n.Message.Contains("conflicting-solo-recipient")));
        }
        config.Id = "beam-equal-rounds";
        config.PaymentProcessing.PayoutScheme = PayoutScheme.PROP;
        scheme = new PROPPaymentScheme(db.Factory, shares, blocks, balances);
        var tied = new[] { await Insert(5, 'a'), await Insert(6, 'b', minute:5), await Insert(7, 'c') };
        foreach(var b in tied) { await AddShare(b); Assert.True(await Classify(b, true)); await Settle(b); }
        Assert.Equal(3, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id AND status='pending'", config));
        Assert.Equal(3, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id", config));
        Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
        bus.Received(1).SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == "beam-equal-rounds" &&
            n.Importance == AdminNotificationImportance.FinancialOrSecurity && n.Message.Contains("equal-round-time") &&
            n.Message.Contains($"blocking row {tied[1].Id},")));
    }
}
