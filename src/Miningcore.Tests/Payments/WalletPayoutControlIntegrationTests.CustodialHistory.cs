using System;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Http;
using Miningcore.Tests.Rpc;
using Newtonsoft.Json.Linq;
using Dapper;
using Miningcore.Blockchain.Zano;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Tests.Persistence.Postgres;
using Miningcore.Extensions;
using NSubstitute;
using Xunit;

using Database = Miningcore.Tests.Util.Postgres.WalletControlTestDatabase;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    // Isolate restart and reward accounting from transfer construction.
    // The loopback test below exercises the unmodified payout handler.
    private sealed class RehearsalZanoHandler : ZanoPayoutHandler, IPayoutHandler
    {
        public int Sends { get; private set; }

        public RehearsalZanoHandler(IComponentContext ctx, Database db, AutoMapper.IMapper mapper,
            ShareRepository shares, BlockRepository blocks, BalanceRepository balances, PoolConfig config)
            : base(ctx, db.Factory, mapper, shares, blocks, balances, new PaymentRepository(mapper),
                new Miningcore.Time.StandardClock(), new MessageBus())
        {
            poolConfig = config;
            logger = NLog.LogManager.GetLogger("zano-rehearsal");
        }

        Task IPayoutHandler.PayoutAsync(IMiningPool pool, Balance[] selected, CancellationToken ct)
        {
            var winner = Assert.Single(selected);
            Assert.Equal("finder", winner.Address);
            Assert.Equal(20m, winner.Amount);
            Sends++;
            return TrackPayoutAsync(selected, () => PersistPaymentsAsync(selected, new string('b', 64)));
        }
    }

    [PostgresIntegrationFact]
    public async Task ZanoSolo_HoldsLegacyLiabilitiesAndPaysOnlyBoundFinderOnce()
    {
        await using var db = await Database.Create();
        await db.SetPaused(false);
        using var services = new ContainerBuilder().Build();
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var shares = new ShareRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var cluster = CapacityConfig();
        var cfg = cluster.Pools.Single();
        cfg.Template = new ZanoCoinTemplate { Symbol = "ZANO", SmallestUnit = 1000000000000m, BlockrewardMultiplier = 0.5m };
        cfg.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
        cfg.PaymentProcessing.MinimumPayment = 1;
        cluster.PaymentProcessing.Paused = false;
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        var handler = new RehearsalZanoHandler(services, db, mapper, shares, blocks, balances, cfg);
        // A single, closed RC.3 round passes the ordinary cutover inventory.
        // The additive migration leaves its policy NULL; Zano must still refuse reuse.
        cfg.Id = "confirmed-legacy-zano";
        OrdinaryRewardPolicy.Install(cluster);
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,created,transactionconfirmationdata)
            VALUES(@id,1,1,'confirmed',now(),'legacy')", new { cfg.Id });
        await OrdinaryRewardPolicy.VerifyAsync(db.Admin, cfg.Id, cfg.OrdinaryRewardPolicy, default);
        var refusal = await Assert.ThrowsAsync<PoolStartupException>(() =>
            ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default));
        Assert.Contains("Unverified previous accounting terms", refusal.Message);

        foreach(var legacy in new[] { true, false })
        {
            var id = cfg.Id = legacy ? "old-zano" : "new-zano";
            OrdinaryRewardPolicy.Install(cluster);
            var policy = cfg.OrdinaryRewardPolicy;
            Assert.NotNull(policy);
            cfg.PaymentProcessing.Enabled = false;
            Assert.Equal(policy, OrdinaryRewardPolicy.Capture(cfg));
            cfg.PaymentProcessing.Enabled = true;
            await ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default);
            if(legacy)
            {
                await db.Admin.ExecuteAsync("INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'alice',9,now(),now())", new { id });
                await Assert.ThrowsAsync<PoolStartupException>(() => ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default));
            }
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'finder','',100,1,1,now()-interval '1 minute')", new { id });
            var share = new Miningcore.Blockchain.Share { PoolId = id, BlockHeight = 101, Created = DateTime.UtcNow,
                IsBlockCandidate = true, Miner = "finder", BlockReward = 20, NetworkDifficulty = 1, TransactionConfirmationData = "proof" };
            if(legacy)
            {
                var block = mapper.Map<Block>(share);
                block.Status = BlockStatus.Pending;
                Assert.True(await blocks.InsertAsync(db.Admin, null, block));
            }
            else
            {
                share.BlockReward = 0;
                share.BlockHash = new string('a', 64);
                share.TransactionConfirmationData = $"zano-v1:{new string('b', 64)}:0000000000000001:{share.BlockHash}";
                OrdinaryRewardPolicy.StampCandidate(cfg, share);
                using var recorder = new ShareRecorder(db.Factory, mapper, new Newtonsoft.Json.JsonSerializerSettings(),
                    shares, blocks, cluster, new MessageBus());
                await recorder.ReserveZanoCandidateAsync(share, default);
                // Simulate process loss with no acknowledgement. Nothing else
                // from the original in-memory share reaches the payout worker.
            }
            var row = Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin, id));
            if(legacy) row.Status = BlockStatus.Confirmed;
            else
            {
                var header = Newtonsoft.Json.Linq.JObject.FromObject(new { status = "OK", block_header = new {
                    height = 101, depth = 60, orphan_status = false, hash = share.BlockHash, nonce = 1, reward = 40000000000000UL } });
                var coin = (ZanoCoinTemplate) cfg.Template;
                coin.BlockrewardMultiplier = 1;
                OrdinaryRewardPolicy.Install(cluster);
                await Assert.ThrowsAsync<PoolStartupException>(() => ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default));
                Assert.False(ZanoPayoutHandler.ClassifyCandidate(cfg, row, header));
                coin.BlockrewardMultiplier = 0.5m;
                OrdinaryRewardPolicy.Install(cluster);
                Assert.Equal(policy, cfg.OrdinaryRewardPolicy);
                header["block_header"]["depth"] = 0;
                Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, row, header));
                Assert.Equal(BlockStatus.Pending, row.Status);
                header["block_header"]["depth"] = 60;
                header["block_header"]["nonce"] = 2;
                Assert.False(ZanoPayoutHandler.ClassifyCandidate(cfg, row, header));
                var competing = Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin, id));
                header["block_header"]["hash"] = new string('d', 64);
                Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, competing, header));
                Assert.Equal(BlockStatus.Orphaned, competing.Status);
                Assert.Equal(0m, competing.Reward);
                header["block_header"]["hash"] = share.BlockHash;
                header["block_header"]["nonce"] = 1;
                foreach(var atoms in new[] { 1UL, 3UL })
                {
                    header["block_header"]["reward"] = atoms;
                    Assert.False(ZanoPayoutHandler.ClassifyCandidate(cfg, row, header));
                    Assert.Equal(BlockStatus.Pending, row.Status);
                }
                header["block_header"]["reward"] = 40000000000000UL;
                Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, row, header));
                Assert.Equal(BlockStatus.Confirmed, row.Status);
                Assert.Equal(20m, row.Reward);
            }
            for(var restart = 0; restart < 2; restart++)
            {
                if(legacy)
                    await Assert.ThrowsAsync<PoolStartupException>(() => ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default));
                else
                    await ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default);
                await using var lease = new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager = new PayoutManager(services, db.Factory, blocks, shares, balances, cluster, new MessageBus(), lease, new ProcessStatus());
                await manager.RunBlockUpdateTransactionAsync(cfg, row, (c, t) =>
                    manager.ApplyConfirmedBlockAsync(c, t, pool, row, handler, new SOLOPaymentScheme(shares, balances), default));
                if(!legacy && restart == 0)
                {
                    var coin = (ZanoCoinTemplate)cfg.Template;
                    coin.SmallestUnit *= 10;
                    Assert.Throws<PoolStartupException>(() => OrdinaryRewardPolicy.Install(cluster));
                    coin.SmallestUnit /= 10;
                    foreach(var (name, value) in new (string, object)[] { ("keepTransactionFees", true),
                        ("maxFee", 12345678901UL), ("maximumDestinationPerTransfer", 3) })
                    {
                        cfg.PaymentProcessing.Extra = new System.Collections.Generic.Dictionary<string, object> { [name] = value };
                        OrdinaryRewardPolicy.Install(cluster);
                        await Assert.ThrowsAsync<PoolStartupException>(() => ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default));
                    }
                    cfg.PaymentProcessing.Extra = null;
                    foreach(var prefix in typeof(ZanoCoinTemplate).GetProperties().Where(p => p.Name.Contains("Prefix")))
                    {
                        var prior = (ulong)prefix.GetValue(coin);
                        prefix.SetValue(coin, prior + 1);
                        OrdinaryRewardPolicy.Install(cluster);
                        await Assert.ThrowsAsync<PoolStartupException>(() => ZanoDeployment.VerifyHistoryAsync(db.Admin, cfg, default));
                        prefix.SetValue(coin, prior);
                    }
                    OrdinaryRewardPolicy.Install(cluster);
                    Assert.Equal(policy, cfg.OrdinaryRewardPolicy);
                }
                await manager.PayoutPoolBalancesAsync(pool, cfg, handler, default);
                Assert.Equal(legacy ? 0 : 1, handler.Sends);
            }
            Assert.Equal(legacy ? 0 : 1, await db.Admin.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM payments WHERE poolid=@id AND address='finder' AND amount=20", new { id }));
            Assert.Equal(legacy ? ("alice", 9m) : ("finder", 0m), await db.Admin.QuerySingleAsync<(string, decimal)>(
                "SELECT address,amount FROM balances WHERE poolid=@id", new { id }));
            Assert.Equal(legacy ? "pending" : "confirmed", await db.Admin.QuerySingleAsync<string>(
                "SELECT status FROM blocks WHERE poolid=@id", new { id }));
            Assert.Equal(1, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id", new { id }));
        }
        Assert.Equal(1, handler.Sends);
    }

    // Deterministic throwaway keys for isolated tests only. Never fund these addresses.
    internal static string TestZanoAddress(int index, ulong? embedded = null)
    {
        static byte[] Key(string seed) => new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(seed)), 0)
            .GeneratePublicKey().GetEncoded();

        var data = new byte[2 + 64 + (embedded.HasValue ? 8 : 0) + 4];
        var prefix = embedded.HasValue ? 13944 : 197;
        data[0] = (byte)(128 | (prefix & 127));
        data[1] = (byte)(prefix >> 7);
        Key($"test-spend-{index}").CopyTo(data, 2);
        Key($"test-view-{index}").CopyTo(data, 34);
        if(embedded.HasValue)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(66), embedded.Value);
        var hash = new byte[32];
        Miningcore.Native.CryptonoteBindings.CryptonightHashFast(data.AsSpan(0, data.Length - 4), hash);
        Array.Copy(hash, 0, data, data.Length - 4, 4);

        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        int[] widths = [0, 2, 3, 5, 6, 7, 9, 10, 11];
        var result = new System.Text.StringBuilder();
        for(var offset = 0; offset < data.Length; offset += 8)
        {
            var length = Math.Min(8, data.Length - offset);
            var n = new System.Numerics.BigInteger(data.AsSpan(offset, length), isUnsigned: true, isBigEndian: true);
            var block = new char[widths[length]];
            for(var i = block.Length - 1; i >= 0; i--, n /= 58)
                block[i] = alphabet[(int)(n % 58)];
            result.Append(block);
        }
        return result.ToString();
    }

    [PostgresIntegrationFact]
    public async Task ZanoSolo_UncreditedRewardsCannotFundFees()
    {
        const long unit = 1_000_000_000_000;
        const long fee = unit / 100;
        var sender = TestZanoAddress(99);
        var recipient = TestZanoAddress(1);
        var finder = TestZanoAddress(2);
        long funds = 2 * unit, locked = 0;
        var evidence = "missing";
        var sends = 0;
        var lockChange = false;
        await using var server = await RpcDiagnosticTests.Server.Start(async context =>
        {
            using var reader = new System.IO.StreamReader(context.Request.Body);
            var request = JObject.Parse(await reader.ReadToEndAsync());
            var method = (string)request["method"];
            var height = (int?)(request["params"] as JObject)?["height"] ?? 0;
            object result = method switch
            {
                "getinfo" => new { minimum_fee = fee, incoming_connections_count = 4 },
                "getblockheaderbyheight" when height == 0 =>
                    new { status = "OK", block_header = new { height, hash = ZanoDeployment.MainGenesis } },
                "getblockheaderbyheight" when evidence != "missing" => new
                {
                    status = "OK", block_header = new
                    {
                        height, depth = 12, orphan_status = false, reward = unit,
                        nonce = evidence == "wrong-nonce" ? 2 : 1,
                        hash = evidence == "competing" ? new string('f', 64) : height.ToString("x64")
                    }
                },
                "getaddress" => new { address = sender },
                "getbalance" => new { balance = Interlocked.Read(ref funds),
                    unlocked_balance = Interlocked.Read(ref funds) - Interlocked.Read(ref locked) },
                "store" => new { wallet_file_size = 512 },
                _ => null
            };
            if(method == "transfer")
            {
                var args = request["params"];
                var spent = args["destinations"].Sum(x => (long)x["amount"]) + (long)args["fee"];
                Interlocked.Add(ref funds, -spent);
                if(lockChange)
                    Interlocked.Exchange(ref locked, unit / 2);
                result = new { tx_hash = Interlocked.Increment(ref sends).ToString("x64") };
            }
            await context.Response.WriteAsJsonAsync(new { id = (string)request["id"], result });
        });

        await using var db = await Database.Create();
        await db.SetPaused(false);
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var shares = new ShareRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var cluster = CapacityConfig();
        cluster.PaymentProcessing.Paused = false;
        var cfg = cluster.Pools.Single();
        cfg.Template = ModuleInitializer.CoinTemplates["zano"];
        cfg.Coin = "zano";
        cfg.Address = sender;
        cfg.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
        cfg.PaymentProcessing.MinimumPayment = .01m;
        cfg.PaymentProcessing.Extra = new System.Collections.Generic.Dictionary<string, object>
            { ["maximumDestinationPerTransfer"] = 1 };
        var wallet = server.Endpoint();
        wallet.Category = "wallet";
        cfg.Daemons = [server.Endpoint(), wallet];
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);

        async Task Seed(int height, string address)
        {
            var hash = height.ToString("x64");
            await db.Admin.ExecuteAsync("""
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,@address,1,now(),now());
                INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,transactionconfirmationdata,
                    miner,hash,created,ordinaryrewardpolicy)
                VALUES(@id,@height,1,'pending',@proof,@finder,@hash,now(),@policy)
                """, new { id = cfg.Id, height, hash, address, finder, policy = cfg.OrdinaryRewardPolicy,
                    proof = $"zano-v1:{new string('b', 64)}:0000000000000001:{hash}" });
        }

        // A fresh handler and payout lease for each attempt: no process-local
        // cache can carry reserve decisions across restarts or page boundaries.
        async Task Pay(int expected)
        {
            await using var owner = new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await owner.TryAcquireAsync(default));
            var bus = new MessageBus();
            var manager = new PayoutManager(container, db.Factory, blocks, shares, balances, cluster, bus, owner, new ProcessStatus());
            var handler = new ZanoPayoutHandler(container, db.Factory, mapper, shares, blocks, balances,
                new PaymentRepository(mapper), new Miningcore.Time.StandardClock(), bus);
            await handler.ConfigureAsync(cluster, cfg, default);
            await manager.PayoutPoolBalancesAsync(pool, cfg, handler, default);
            Assert.Equal(expected, Volatile.Read(ref sends));
            Assert.Equal(expected, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments"));
            Assert.Equal(0, (await db.State()).OutstandingBatches);
        }

        cfg.Id = "pending";
        OrdinaryRewardPolicy.Install(cluster);
        await Seed(101, recipient);
        await Pay(0); // Missing evidence despite enough for the selected page.
        evidence = "canonical";
        await Pay(0); // Spendable but unallocated second coin is not fee capital.
        await Pay(0);
        Interlocked.Add(ref funds, fee);
        await Pay(1);
        Assert.Equal(unit, Interlocked.Read(ref funds));
        // Model the atomic settlement transaction. No double-count after credit.
        await db.Admin.ExecuteAsync("""
            WITH reward AS (UPDATE blocks SET status='confirmed', reward=1 WHERE poolid=@id RETURNING poolid,miner)
            INSERT INTO balances(poolid,address,amount,created,updated) SELECT poolid,miner,1,now(),now() FROM reward
            """, new { id = cfg.Id });
        await Pay(1);
        Interlocked.Add(ref funds, fee);
        await Pay(2);
        Assert.Equal(0L, Interlocked.Read(ref funds));

        cfg.Id = "orphan";
        OrdinaryRewardPolicy.Install(cluster);
        await Seed(102, recipient);
        evidence = "competing";
        Interlocked.Exchange(ref funds, unit + fee);
        await Pay(2);
        await db.Admin.ExecuteAsync("UPDATE blocks SET status='orphaned' WHERE poolid=@id", new { id = cfg.Id });
        await Pay(3);

        cfg.Id = "pages";
        OrdinaryRewardPolicy.Install(cluster);
        await Seed(103, recipient);
        await Seed(104, TestZanoAddress(3));
        evidence = "canonical";
        Interlocked.Exchange(ref funds, 4 * unit + fee);
        lockChange = true;
        await Pay(4); // First page consumes the only funded fee.
        Interlocked.Add(ref funds, fee);
        await Pay(4); // Total covers both finders, unlocked does not.
        lockChange = false;
        Interlocked.Exchange(ref locked, 0);
        await Pay(5);
        Assert.Equal(2 * unit, Interlocked.Read(ref funds));

        cfg.Id = "miner-funded";
        cfg.PaymentProcessing.Extra["keepTransactionFees"] = true;
        OrdinaryRewardPolicy.Install(cluster);
        await Seed(105, recipient);
        evidence = "missing";
        await Pay(6);
        Assert.Equal(unit, Interlocked.Read(ref funds));

        // Isolate evidence failures from affordability. Use the same wallet,
        // pending proof and ledger throughout, then prove payment is possible.
        cfg.Id = "excess-liquidity";
        cfg.PaymentProcessing.Extra.Remove("keepTransactionFees");
        OrdinaryRewardPolicy.Install(cluster);
        await Seed(106, recipient);
        Interlocked.Exchange(ref funds, 100 * unit);

        async Task Withhold(string response)
        {
            evidence = response;
            var before = ZanoPayoutHandler.ReserveDeferralCount(cfg.Id);
            await Pay(6);
            Assert.Equal(before + 1, ZanoPayoutHandler.ReserveDeferralCount(cfg.Id));
            Assert.Equal(100 * unit, Interlocked.Read(ref funds));
            Assert.Equal(1m, await db.Admin.ExecuteScalarAsync<decimal>(
                "SELECT amount FROM balances WHERE poolid=@id AND address=@recipient", new { id = cfg.Id, recipient }));
        }

        await Withhold("missing");
        await Withhold("wrong-nonce");
        await Withhold("competing");
        Assert.Equal(1, await db.Admin.ExecuteAsync(
            "UPDATE blocks SET status='quarantined' WHERE poolid=@id", new { id = cfg.Id }));
        await Withhold("canonical");
        Assert.Equal(1, await db.Admin.ExecuteAsync(
            "UPDATE blocks SET status='pending' WHERE poolid=@id", new { id = cfg.Id }));
        await Pay(7);
        Assert.Equal(99 * unit - fee, Interlocked.Read(ref funds));
    }

    [PostgresIntegrationFact]
    public async Task ZanoSolo_RealWalletRequestMatchesBoundDebit()
    {
        // Test-only base58 vectors: two Ed25519 basepoints, with and without
        // an eight-byte payment ID. Never use these destinations for real funds.
        const string standard = "ZxCUF69qnXfJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QZTJpRac5J8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzm1szXwYhs1";
        const string integrated = "iZ1xNPFPrayJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QZTJpRac5J8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QDw1Ts1QH1UVvX31Kv";
        var coin = (ZanoCoinTemplate)ModuleInitializer.CoinTemplates["zano"];
        var sender = TestZanoAddress(99);
        var self = TestZanoAddress(99, 1);
        var zero = TestZanoAddress(98, 0);
        Assert.Equal(ZanoAddressKind.Invalid, ZanoAddress.Destination(coin, ZanoNetworkType.Main, integrated, standard));
        Assert.Equal(ZanoAddressKind.Integrated, ZanoAddress.Destination(coin, ZanoNetworkType.Main, integrated, sender));
        Assert.Equal(ZanoAddressKind.Invalid, ZanoAddress.Destination(coin, ZanoNetworkType.Main, self, sender));
        Assert.Equal(ZanoAddressKind.Invalid, ZanoAddress.Classify(coin, ZanoNetworkType.Main, zero));
        var explicitId = new string('a', 64);
        const string small = "ZxCUF69qnXfJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJDFtxiEAtEqJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzm1tF1bLvDb";
        const string smallIntegrated = "iZ1xNPFPrayJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJDFtxiEAtEqJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJDFySCYHMY11tVfEf38k";
        Assert.Equal(ZanoAddressKind.Standard, ZanoAddress.Classify(coin, ZanoNetworkType.Main, small));
        Assert.Equal(ZanoAddressKind.Integrated, ZanoAddress.Classify(coin, ZanoNetworkType.Main, smallIntegrated));
        foreach(var invalid in new[]
        {
            "ZxCUF69qnXfJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QZTJpRac5J8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzm4t4otAC2Py", // flagged
            "aZxb1EVcyvmJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QgQ5e4qzuJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QgEHLSuSd", // auditable
            "iZ1xNPFPrayJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QZTJpRac5J8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QDw1Ts1QH36NRpN9Srm", // nine-byte ID
            "iZ49rFjDmjsJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QZTJpRac5J8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8PoXfP3kYt1TztXu1Ad", // V2
            "aiZX5oQA1kHJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QgQ5e4qzuJ8QgRfFWTzmJ8QgRfFWTzmJ8QgRfFWTzmJ8QgEEywkiF31xU2QEPxT", // auditable integrated
            standard[..^1] + "2", standard + ".", standard + "." + new string('g', 64),
            standard + "." + explicitId, standard + "#" + explicitId, standard + "." + explicitId + ".extra", integrated + "." + explicitId
        })
            Assert.Equal(ZanoAddressKind.Invalid, ZanoAddress.Classify(coin, ZanoNetworkType.Main, invalid));

        var transfers = new System.Collections.Concurrent.ConcurrentQueue<JObject>();
        var nextTx = 0;
        var splitCalls = 0;
        long minimumFee = 10000000000;
        long unlocked = 10_000_000_000_000;
        var genesis = ZanoDeployment.MainGenesis;
        var loadedWallet = sender;
        var failStore = false;
        var storeCalls = 0;
        var ambiguous = false;
        var loseSecondPage = false;
        var interruption = "";
        CancellationTokenSource cancelBetweenPages = null;
        await using var server = await RpcDiagnosticTests.Server.Start(async context =>
        {
            using var reader = new System.IO.StreamReader(context.Request.Body);
            var request = JObject.Parse(await reader.ReadToEndAsync());
            var method = (string)request["method"];
            if(method == "transfer_split") Interlocked.Increment(ref splitCalls);
            if(method == "store") Interlocked.Increment(ref storeCalls);
            if(method == "getbalance" && transfers.Count == 1)
                cancelBetweenPages?.Cancel();
            if(method == "transfer")
            {
                transfers.Enqueue((JObject)request["params"]);
                if(interruption == "chain")
                    Volatile.Write(ref genesis, ZanoDeployment.TestGenesis);
                if(interruption == "identity")
                    Volatile.Write(ref loadedWallet, standard);
                if(loseSecondPage && transfers.Count == 2)
                {
                    context.Abort();
                    return;
                }
                if(ambiguous)
                {
                    await context.Response.WriteAsJsonAsync(new { id = (string)request["id"],
                        error = new { code = -4, message = "unknown broadcast outcome" } });
                    return;
                }
            }
            await context.Response.WriteAsJsonAsync(new
            {
                id = (string)request["id"],
                result = method switch
                {
                    "getinfo" => (object)new { nettype = "mainnet", minimum_fee = Interlocked.Read(ref minimumFee), incoming_connections_count = 4 },
                    "getblockheaderbyheight" => new { status = "OK", block_header = new { height = 0, hash = Volatile.Read(ref genesis) } },
                    "getaddress" => new { address = Volatile.Read(ref loadedWallet) },
                    "getbalance" => new { balance = 10_000_000_000_000UL, unlocked_balance = Interlocked.Read(ref unlocked) },
                    "transfer" => new { tx_hash = Interlocked.Increment(ref nextTx).ToString("x64") },
                    "store" when !failStore => new { wallet_file_size = 512 },
                    _ => null
                },
                error = method == "store" && failStore ? new { code = -4, message = "private wallet path" } :
                    method == "transfer_split" ? new { code = -32601, message = "unsupported" } : null
            });
        });
        static PaymentNotification[] Notices(IMessageBus bus) => bus.ReceivedCalls()
            .SelectMany(c => c.GetArguments()).OfType<PaymentNotification>().ToArray();

        foreach(var (count, fault) in new[]
            { (31, ""), (32, ""), (62, ""), (63, ""),
                (63, "lost"), (63, "chain"), (63, "identity"), (63, "cancel") })
        {
            using var shutdown = new CancellationTokenSource();
            cancelBetweenPages = fault == "cancel" ? shutdown : null;
            interruption = fault;
            loseSecondPage = fault == "lost";
            var stoppedBeforeSend = fault is "chain" or "identity" or "cancel";
            var initialSaves = Volatile.Read(ref storeCalls);
            var recipients = Enumerable.Range(1, count).Select(i => TestZanoAddress(i)).Order(StringComparer.Ordinal).ToArray();
            await using var pages = await Database.Create();
            await pages.SetPaused(false);
            var map = AutoMapperFactory.CreateMapper();
            var blockRepo = new BlockRepository(map);
            var shareRepo = new ShareRepository(map);
            var balanceRepo = new BalanceRepository(map);
            var setup = CapacityConfig();
            setup.PaymentProcessing.Paused = false;
            var config = setup.Pools.Single();
            config.Address = sender;
            config.Template = coin;
            config.Coin = "zano";
            config.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
            config.PaymentProcessing.MinimumPayment = .01m;
            var endpoint = server.Endpoint();
            endpoint.Category = "wallet";
            config.Daemons = [server.Endpoint(), endpoint];
            OrdinaryRewardPolicy.Install(setup);
            var miningPool = Substitute.For<IMiningPool>();
            miningPool.Config.Returns(config);
            await pages.Admin.ExecuteAsync("""
                INSERT INTO balances(poolid,address,amount,created,updated)
                SELECT @id,address,.1,now(),now() FROM unnest(@recipients) AS address
                """, new { id = config.Id, recipients });
            await using(var owner = new PostgresPayoutManagerLease(pages.Factory))
            {
                Assert.True(await owner.TryAcquireAsync(default));
                var bus = Substitute.For<IMessageBus>();
                if(loseSecondPage)
                    bus.When(x => x.SendMessage(Arg.Is<AdminNotification>(n => n.Subject == "Zano wallet save unconfirmed")))
                        .Do(_ => throw new InvalidOperationException("private notification failure"));
                var payouts = new PayoutManager(container, pages.Factory, blockRepo, shareRepo, balanceRepo, setup, bus, owner, new ProcessStatus());
                var zano = new ZanoPayoutHandler(container, pages.Factory, map, shareRepo, blockRepo, balanceRepo,
                    new PaymentRepository(map), new Miningcore.Time.StandardClock(), bus);
                await zano.ConfigureAsync(setup, config, default);
                Task Pay() => payouts.PayoutPoolBalancesAsync(miningPool, config, zano, shutdown.Token);
                if(fault == "cancel")
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(Pay);
                    Assert.True(shutdown.IsCancellationRequested);
                    Assert.True(owner.CanReleaseOwnership);
                    Assert.Equal(0, (await pages.State()).OutstandingBatches);
                    Assert.Equal(PaymentNotificationOutcome.Success, Assert.Single(Notices(bus)).Outcome);
                }
                else if(stoppedBeforeSend)
                {
                    var interrupted = await Assert.ThrowsAsync<PayoutBatchInterruptedException>(Pay);
                    Assert.IsAssignableFrom<PoolStartupException>(interrupted.InnerException);
                    if(fault == "identity")
                        Assert.IsType<TrustedPoolStartupException>(interrupted.InnerException);
                    Assert.True(owner.CanReleaseOwnership);
                    Assert.Equal(0, (await pages.State()).OutstandingBatches);
                    var notice = Assert.Single(Notices(bus));
                    Assert.Equal(PaymentNotificationOutcome.Failure, notice.Outcome);
                    Assert.Equal(31, notice.AcceptedCount);
                    Assert.Equal(3.1m, notice.AcceptedAmount);
                    Assert.Equal(32, notice.NotAttemptedCount);
                    Assert.Equal(3.2m, notice.NotAttemptedAmount);
                    Assert.Equal(0, notice.FailedCount);
                    Assert.Equal(0, notice.UncertainCount);
                    Assert.Equal(recipients.Take(31), notice.Reconciliation.Accepted.Select(x => x.Address).Order(StringComparer.Ordinal));
                    Assert.Single(notice.Reconciliation.Accepted.Select(x => x.TransactionId).Distinct());
                    var rendered = NotificationService.FormatPaymentNotification(notice, "ZANO", null);
                    foreach(var body in new[] { rendered.EmailMessage, rendered.PushoverMessage })
                    {
                        Assert.Contains("Accepted/persisted: 31 recipient(s), 3.1 ZANO", body);
                        Assert.Contains("Not attempted: 32 recipient(s), 3.2 ZANO", body);
                        Assert.Contains("Do not resend", body);
                        Assert.DoesNotContain("Failed to pay out", body);
                    }
                }
                else if(loseSecondPage)
                {
                    await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(Pay);
                    var notice = Assert.Single(Notices(bus));
                    Assert.Equal(PaymentNotificationOutcome.Uncertain, notice.Outcome);
                    Assert.Equal(31, notice.AcceptedCount);
                    Assert.Equal(31, notice.UncertainCount);
                    Assert.Equal(1, notice.NotAttemptedCount);
                    Assert.False(owner.CanReleaseOwnership);
                    await Assert.ThrowsAsync<InvalidOperationException>(Pay);
                }
                else
                {
                    await Pay();
                    await Pay();
                }
                if(fault != "")
                {
                    Assert.Equal(initialSaves, Volatile.Read(ref storeCalls));
                    var alert = Assert.Single(bus.ReceivedCalls().SelectMany(c => c.GetArguments())
                        .OfType<AdminNotification>().Where(n => n.Subject == "Zano wallet save unconfirmed"));
                    Assert.Contains("Do not resend", alert.Message);
                    Assert.DoesNotContain(sender, alert.Message);
                    Assert.DoesNotContain(standard, alert.Message);
                }
            }
            var sent = transfers.Select(t => (JArray)t["destinations"]).ToArray();
            Assert.Equal(stoppedBeforeSend ? 1 : loseSecondPage ? 2 : (count + 30) / 31, sent.Length);
            Assert.All(sent, page => Assert.InRange(page.Count, 1, 31));
            Assert.Equal(recipients.Take(stoppedBeforeSend ? 31 : loseSecondPage ? 62 : count),
                sent.SelectMany(page => page.Select(dest => (string)dest["address"])));
            var credited = loseSecondPage || stoppedBeforeSend ? 31 : count;
            Assert.Equal(recipients.Take(credited), (await pages.Admin.QueryAsync<string>(
                "SELECT address FROM payments WHERE amount=.1")).Order(StringComparer.Ordinal));
            Assert.Equal(recipients.Skip(credited), (await pages.Admin.QueryAsync<string>(
                "SELECT address FROM balances WHERE amount=.1")).Order(StringComparer.Ordinal));
            Assert.Equal(credited, await pages.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE amount=0"));
            await using var next = new PostgresPayoutManagerLease(pages.Factory);
            Assert.Equal(!loseSecondPage, await next.TryAcquireAsync(default));
            Assert.Equal(loseSecondPage, next.RequiresRecovery);
            transfers.Clear();
            loseSecondPage = false;
            interruption = "";
            cancelBetweenPages = null;
            Volatile.Write(ref loadedWallet, sender);
            Volatile.Write(ref genesis, ZanoDeployment.MainGenesis);
        }

        await using var db = await Database.Create();
        await db.SetPaused(false);
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var shares = new ShareRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var cluster = CapacityConfig();
        cluster.PaymentProcessing.Paused = false;
        var cfg = cluster.Pools.Single();
        cfg.Template = coin;
        cfg.Address = sender;
        cfg.Coin = "zano";
        cfg.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
        cfg.PaymentProcessing.MinimumPayment = .001m;
        var wallet = server.Endpoint();
        wallet.Category = "wallet";
        cfg.Daemons = [server.Endpoint(), wallet];
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(default));
        var manager = new PayoutManager(container, db.Factory, blocks, shares, balances, cluster, new MessageBus(), lease, new ProcessStatus());
        var alerts = Substitute.For<IMessageBus>();
        foreach(var (id, address, deduct) in new[] { ("standard", standard, false), ("integrated", integrated, true),
            ("mixed", standard, true), ("unknown", standard, true) })
        {
            cfg.Id = id;
            cfg.PaymentProcessing.Extra = new System.Collections.Generic.Dictionary<string, object> { ["keepTransactionFees"] = deduct };
            OrdinaryRewardPolicy.Install(cluster);
            await db.Admin.ExecuteAsync("INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,@address,1,now(),now())", new { id, address });
            var handler = new ZanoPayoutHandler(container, db.Factory, mapper, shares, blocks, balances,
                new PaymentRepository(mapper), new Miningcore.Time.StandardClock(), alerts);
            if(id == "mixed")
            {
                await db.Admin.ExecuteAsync("""
                    INSERT INTO balances(poolid,address,amount,created,updated) VALUES
                    (@id,@small,.003,now(),now()), (@id,@smallIntegrated,.003,now(),now()),
                    (@id,@self,1,now(),now()), (@id,@zero,1,now(),now()),
                    (@id,@legacy,1,now(),now()), (@id,@integrated,1,now(),now())
                    """, new { id, self, zero, small, smallIntegrated, legacy = standard + "." + explicitId, integrated });
            }
            await handler.ConfigureAsync(cluster, cfg, default);
            if(id == "standard")
            {
                Interlocked.Increment(ref minimumFee);
                await Assert.ThrowsAsync<PoolStartupException>(() => handler.ClassifyBlocksAsync(pool, [], default));
                await Assert.ThrowsAsync<PoolStartupException>(() => manager.PayoutPoolBalancesAsync(pool, cfg, handler, default));
                Assert.Empty(transfers);
                Assert.Equal(0, (await db.State()).OutstandingBatches);
                var replacementHandler = new ZanoPayoutHandler(container, db.Factory, mapper, shares, blocks, balances,
                    new PaymentRepository(mapper), new Miningcore.Time.StandardClock(), alerts);
                await Assert.ThrowsAsync<PoolStartupException>(() => replacementHandler.ConfigureAsync(cluster, cfg, default));
                alerts.Received(1).SendMessage(Arg.Any<AdminNotification>());
                Interlocked.Decrement(ref minimumFee);
                await replacementHandler.ConfigureAsync(cluster, cfg, default);
                Interlocked.Increment(ref minimumFee);
                await Assert.ThrowsAsync<PoolStartupException>(() => handler.ClassifyBlocksAsync(pool, [], default));
                alerts.Received(2).SendMessage(Arg.Any<AdminNotification>());
                Interlocked.Decrement(ref minimumFee);

                // Replacing a healthy daemon must not silently switch chains,
                // even though the address prefixes and fee are identical.
                foreach(var wrong in new[] { ZanoDeployment.TestGenesis, "", null, new string('0', 64) })
                {
                    Volatile.Write(ref genesis, wrong);
                    await Assert.ThrowsAsync<PoolStartupException>(() => replacementHandler.ConfigureAsync(cluster, cfg, default));
                    await Assert.ThrowsAsync<PoolStartupException>(() => handler.ClassifyBlocksAsync(pool, [], default));
                    await Assert.ThrowsAsync<PoolStartupException>(() => manager.PayoutPoolBalancesAsync(pool, cfg, handler, default));
                    Assert.Empty(transfers);
                    Assert.Equal(0, (await db.State()).OutstandingBatches);
                }
                Volatile.Write(ref genesis, ZanoDeployment.MainGenesis);

                // A wallet replacement must fail both session setup and an
                // existing session's final pre-send identity check.
                Volatile.Write(ref loadedWallet, standard);
                await Assert.ThrowsAsync<TrustedPoolStartupException>(() => replacementHandler.ConfigureAsync(cluster, cfg, default));
                await Assert.ThrowsAsync<TrustedPoolStartupException>(() => manager.PayoutPoolBalancesAsync(pool, cfg, handler, default));
                var identityAlert = Assert.Single(alerts.ReceivedCalls().SelectMany(c => c.GetArguments())
                    .OfType<AdminNotification>().Where(n => n.Subject == "Zano wallet identity check failed"));
                Assert.DoesNotContain(standard, identityAlert.Message);
                Assert.DoesNotContain(sender, identityAlert.Message);
                Assert.Empty(transfers);
                Assert.Equal(0, (await db.State()).OutstandingBatches);
                Volatile.Write(ref loadedWallet, sender);
                await replacementHandler.ConfigureAsync(cluster, cfg, default);

                // A wallet containing the finder liability but no fee reserve
                // cannot send under pool-funded terms. Fund the exact shortfall.
                Interlocked.Exchange(ref unlocked, 1_000_000_000_000);
                await manager.PayoutPoolBalancesAsync(pool, cfg, handler, default);
                Assert.Empty(transfers);
                Assert.Equal(1m, await db.Admin.QuerySingleAsync<decimal>("SELECT amount FROM balances WHERE poolid=@id", new { id }));
                Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE poolid=@id", new { id }));
                Assert.Equal(0, (await db.State()).OutstandingBatches);
                Interlocked.Add(ref unlocked, minimumFee);
                // The selected page fits exactly, but paying the fee would use
                // an ineligible miner's funds. A second pool must not affect it.
                await db.Admin.ExecuteAsync("""
                    INSERT INTO balances(poolid,address,amount,created,updated) VALUES
                    (@id,@small,.0005,now(),now()), ('separate',@small,100,now(),now())
                    """, new { id, small });
                var deferred = ZanoPayoutHandler.ReserveDeferralCount(id);
                var saves = Volatile.Read(ref storeCalls);
                await manager.PayoutPoolBalancesAsync(pool, cfg, handler, default);
                Assert.Equal(saves, Volatile.Read(ref storeCalls));
                Assert.Equal(deferred + 1, ZanoPayoutHandler.ReserveDeferralCount(id));
                Assert.Empty(transfers);
                Assert.Equal(0, (await db.State()).OutstandingBatches);
                Assert.Equal(1.0005m, await db.Admin.ExecuteScalarAsync<decimal>(
                    "SELECT sum(amount) FROM balances WHERE poolid=@id", new { id }));
                Interlocked.Add(ref unlocked, 500_000_000);
                failStore = true;
            }
            if(id == "integrated")
                Interlocked.Exchange(ref unlocked, 1_000_000_000_000); // miner-funded, no reserve
            if(id == "mixed")
                Interlocked.Exchange(ref unlocked, 10_000_000_000_000);
            if(id == "unknown")
            {
                ambiguous = true;
                await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() => manager.PayoutPoolBalancesAsync(pool, cfg, handler, default));
                Assert.False(lease.CanReleaseOwnership);
                await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PayoutPoolBalancesAsync(pool, cfg, handler, default));
                Assert.Equal(1, (await db.State()).OutstandingBatches);
                Assert.Equal(1m, await db.Admin.QuerySingleAsync<decimal>("SELECT amount FROM balances WHERE poolid=@id", new { id }));
                Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE poolid=@id", new { id }));
                await lease.DisposeAsync();
                await using var replacement = new PostgresPayoutManagerLease(db.Factory);
                Assert.False(await replacement.TryAcquireAsync(default));
                Assert.True(replacement.RequiresRecovery);
                Assert.Single(transfers);
                Assert.Equal(0, splitCalls);
                break;
            }
            await manager.PayoutPoolBalancesAsync(pool, cfg, handler, default);
            if(id == "standard")
            {
                failStore = false;
                var save = Assert.Single(alerts.ReceivedCalls().SelectMany(c => c.GetArguments())
                    .OfType<AdminNotification>().Where(n => n.Subject == "Zano wallet save unconfirmed"));
                Assert.Contains("Do not resend", save.Message);
                Assert.DoesNotContain("private wallet path", save.Message);
                Assert.True(lease.CanReleaseOwnership);
                Assert.Equal(0, (await db.State()).OutstandingBatches);
                Assert.Equal(.0005m, await db.Admin.ExecuteScalarAsync<decimal>(
                    "SELECT amount FROM balances WHERE poolid=@id AND address=@small", new { id, small }));
            }
            if(id != "unknown")
            {
                manager = new PayoutManager(container, db.Factory, blocks, shares, balances, cluster, new MessageBus(), lease, new ProcessStatus());
                handler = new ZanoPayoutHandler(container, db.Factory, mapper, shares, blocks, balances,
                    new PaymentRepository(mapper), new Miningcore.Time.StandardClock(), alerts);
                await handler.ConfigureAsync(cluster, cfg, default);
            }
            await manager.PayoutPoolBalancesAsync(pool, cfg, handler, default);
            Assert.True(transfers.TryDequeue(out var transfer));
            if(id is "standard" or "integrated")
            {
                var notice = Assert.Single(Notices(alerts).Where(x => x.PoolId == id));
                Assert.Equal(PaymentNotificationOutcome.Success, notice.Outcome);
                Assert.Equal(1m, notice.Amount);
                Assert.Equal(.01m, notice.TxFee);
                Assert.Equal(deduct, notice.FeePaidByMiners);
                Assert.Null(notice.PrecisionAdjustment);
                Assert.Equal(deduct ? .99m : 1m, notice.SubmittedAmount);
                Assert.Equal((decimal)transfer["destinations"][0]["amount"] / coin.SmallestUnit, notice.SubmittedAmount);
                var rendered = NotificationService.FormatPaymentNotification(notice, "ZANO", null);
                foreach(var body in new[] { rendered.EmailMessage, rendered.PushoverMessage })
                {
                    Assert.Contains(deduct ? "Paid 0.99 ZANO" : "Paid 1 ZANO", body);
                    Assert.Contains("gross ledger debit 1 ZANO", body);
                    Assert.Contains("requested transaction fee 0.01 ZANO paid by " + (deduct ? "miners" : "pool"), body);
                    Assert.DoesNotContain("precision adjustment", body);
                }
            }
            if(id == "mixed")
            {
                Assert.True(transfers.TryDequeue(out var single));
                Assert.Equal(integrated, (string)Assert.Single((JArray)single["destinations"])["address"]);
                var held = await db.Admin.QueryAsync<string>("SELECT address FROM balances WHERE poolid=@id AND amount>0", new { id });
                Assert.Equal(new[] { self, zero, small, smallIntegrated, standard + "." + explicitId }.OrderBy(x => x), held.OrderBy(x => x));
                Assert.Equal(3.006m, await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances WHERE poolid=@id", new { id }));
                Assert.Equal(2, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE poolid=@id", new { id }));
            }
            Assert.Empty(transfers);
            var dest = Assert.Single((JArray)transfer["destinations"]);
            Assert.Equal(address.Split('.')[0], (string)dest["address"]);
            Assert.Equal(deduct ? 990000000000UL : 1000000000000UL, (ulong)dest["amount"]);
            Assert.Equal(10000000000UL, (ulong)transfer["fee"]);
            Assert.Null(transfer["payment_id"]);
            Assert.Equal(1, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE poolid=@id AND address=@address AND amount=1", new { id, address }));
            Assert.Equal(0m, await db.Admin.QuerySingleAsync<decimal>("SELECT amount FROM balances WHERE poolid=@id AND address=@address", new { id, address }));
        }
    }

    [WalletControlFact]
    public async Task SoloCleanup_ProductionEffortMatchesRetentionWindow()
    {
        await using var db=await Database.Create();
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        var pool=Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        var handler=Substitute.For<IPayoutHandler>();
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(async call=>{
            await balances.AddAmountAsync(call.Arg<IDbConnection>(),call.Arg<IDbTransaction>(),cfg.Id,"fee",5,"fee");
            return 45m;
        });
        var time=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        foreach(var scenario in new[]{"normal","inverted","inflight","other","future","paid","raise","lower"})
        foreach(var coin in new[]{"litecoin","bitcoin","bitcoin-cash"})
        {
            var adjusted=scenario is "raise" or "lower";
            if(adjusted && coin!="litecoin") continue;
            var id=cfg.Id=$"solo-clean-{coin}-{scenario}";
            cfg.Template=ModuleInitializer.CoinTemplates[adjusted?"ethereum":coin];
            var independent=scenario is "other" or "future" or "lower";
            var end=time.AddMilliseconds(scenario=="normal" ? -300 : 300);
            var winner=new Block {PoolId=id,BlockHeight=scenario=="raise"?100UL:102UL,Created=time,Status=BlockStatus.Pending,NetworkDifficulty=1,
                Reward=50,Miner="alice",TransactionConfirmationData="winner"};
            var arriving=new Block {PoolId=scenario=="other"?id+"-other":id,BlockHeight=scenario is "future" or "paid"?103UL:101UL,
                Created=end,Status=scenario=="paid"?BlockStatus.Confirmed:BlockStatus.Pending,NetworkDifficulty=1,
                Reward=50,Miner=scenario=="normal"?"alice":"dan",TransactionConfirmationData="arrival"};
            Assert.True(await blocks.InsertAsync(db.Admin,null,winner));
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'alice','',100,1,1,@time-interval '3 seconds'),(@id,'alice','',101,2,1,@time-interval '2 seconds'),
                      (@id,'dan','',101,3,1,@time-interval '1 second')",new{id,time});
            using var outstanding=scenario=="inflight" ? db.Admin.BeginTransaction() : null;
            async Task Attempt(bool first)
            {
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                using var reader=await db.AdminFactory.OpenConnectionAsync();
                var row=(await blocks.GetPendingBlocksForPoolAsync(reader,id)).Single(b=>b.BlockHeight==winner.BlockHeight);
                if(adjusted) row.BlockHeight=scenario=="raise"?102UL:100UL;
                row.Status=BlockStatus.Confirmed;
                await manager.RunBlockUpdateTransactionAsync(cfg,row,async (c,t)=>{
                    var result=await manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,new SOLOPaymentScheme(shares,balances),default);
                    if(first)
                    {
                        Assert.Equal(scenario=="lower"?1:0,await c.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND miner='alice'",new{id},t));
                        Assert.True(await blocks.InsertAsync(db.Admin,outstanding,arriving));
                    }
                    return result;
                });
            }
            await Attempt(true);
            outstanding?.Commit();
            if(!independent)
            {
                Assert.Equal(("pending",3L,0L,0L),await db.Admin.QuerySingleAsync<(string,long,long,long)>(@"SELECT status,
                    (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balances WHERE poolid=@id),
                    (SELECT count(*) FROM balance_changes WHERE poolid=@id) FROM blocks WHERE poolid=@id AND blockheight=@height",new{id,height=(long)winner.BlockHeight}));
                await Attempt(false);
                if(scenario=="paid")
                {
                    Assert.Equal("quarantined",await db.Admin.QuerySingleAsync<string>(
                        "SELECT status FROM blocks WHERE poolid=@id AND blockheight=102",new{id}));
                    Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@id",new{id}));
                    continue;
                }
                Assert.Equal((6d,3d),await shares.GetRoundEffortAsync(db.Admin,null,id,arriving.Miner,time.AddMinutes(-1),end,default,101,99));
                if(scenario is "normal" or "inverted")
                {
                    await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata)
                        VALUES(@id,99,@time-interval '1 minute','confirmed','dan',1,'prior');
                        INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                        VALUES(@id,@miner,'',103,100,1,@time-interval '1 second');
                        UPDATE blocks SET effort=@stale,minereffort=@stale WHERE poolid=@id AND blockheight=101",
                        new{id,time,arriving.Miner,stale=scenario=="normal"?(double?)null:99d});
                    handler.AdjustBlockEffort(Arg.Any<double>()).Returns(c=>c.Arg<double>());
                    handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(c=>Task.FromResult(c.Arg<Block[]>()));
                    await using var lease=new PostgresPayoutManagerLease(db.Factory);
                    Assert.True(await lease.TryAcquireAsync(default));
                    var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                    await manager.UpdatePoolBalancesAsync(pool,cfg,handler,new SOLOPaymentScheme(shares,balances),default);
                    Assert.Equal((6d,3d),await db.Admin.QuerySingleAsync<(double,double)>(
                        "SELECT effort,minereffort FROM blocks WHERE poolid=@id AND blockheight=101",new{id}));
                }
            }
            Assert.Equal(new[]{("alice",45m),("fee",5m)},await db.Admin.QueryAsync<(string,decimal)>(
                "SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
            Assert.Equal("confirmed",await db.Admin.QuerySingleAsync<string>(
                "SELECT status FROM blocks WHERE poolid=@id AND blockheight=@height",new{id,height=scenario=="lower"?100:102}));
            if(adjusted)
                Assert.Equal(scenario=="raise"?3:2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_PendingTransitionSurvivesRestart()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        foreach(var original in new[]{PayoutScheme.PROP,PayoutScheme.PPLNS,PayoutScheme.PPLNSBF,PayoutScheme.SOLO,PayoutScheme.PPS,(PayoutScheme?)null})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id="transition-"+(original?.ToString()??"legacy");
            cfg.Template=ModuleInitializer.CoinTemplates["litecoin"];
            cfg.PaymentProcessing.PayoutScheme=original??PayoutScheme.SOLO;
            var stamp=original.HasValue?OrdinaryRewardPolicy.Capture(cfg):null;
            var share=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=100,Created=DateTime.UtcNow,IsBlockCandidate=true,
                Miner="dan",BlockReward=30,NetworkDifficulty=1,TransactionConfirmationData="proof",OrdinaryRewardPolicy=stamp};
            var candidate=Miningcore.Blockchain.Bitcoin.BitcoinJobManager.CreateCandidateWithoutAccounting(share);
            var received=ProtoBuf.Serializer.DeepClone(candidate.CreateRelaySnapshot("sender"));
            received.BlockReward=(decimal)received.BlockRewardDouble;
            var replay=Newtonsoft.Json.JsonConvert.DeserializeObject<Miningcore.Blockchain.Share>(
                Newtonsoft.Json.JsonConvert.SerializeObject(received));
            var block=mapper.Map<Block>(replay);
            Assert.Equal(stamp,block.OrdinaryRewardPolicy);
            block.Status=BlockStatus.Pending;
            Assert.True(await blocks.InsertAsync(db.Admin,null,block));
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'alice','',100,1,1,now()-interval '2 minutes'),(@id,'dan','',100,1,1,now()-interval '1 minute');
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'dan',10,now(),now())",new{id});
            if(original.HasValue)
            {
                Assert.NotNull(stamp);
                await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,stamp,default);
                if(original==PayoutScheme.PPLNSBF)
                {
                    cfg.PaymentProcessing.PayoutSchemeConfig=Newtonsoft.Json.Linq.JObject.Parse("{'blockFinderPercentage':20}");
                    await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,OrdinaryRewardPolicy.Capture(cfg),default));
                    cfg.PaymentProcessing.PayoutSchemeConfig=null;
                }
            }
            cfg.PaymentProcessing.PayoutScheme=original==PayoutScheme.SOLO?PayoutScheme.PROP:PayoutScheme.SOLO;
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            for(var restart=0;restart<2;restart++)
            {
                cfg.OrdinaryRewardPolicy=OrdinaryRewardPolicy.Capture(cfg);
                await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,cfg.OrdinaryRewardPolicy,default));
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                Assert.Equal(stamp,row.OrdinaryRewardPolicy);
                row.Status=BlockStatus.Confirmed;
                await manager.RunBlockUpdateTransactionAsync(cfg,row,(_,_)=>throw new InvalidOperationException("allocation admitted"));
                await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            }
            await handler.ReceivedWithAnyArgs(0).PayoutAsync(default,default,default);
            Assert.Equal(("pending","proof",stamp,30m,"dan"),await db.Admin.QuerySingleAsync<(string,string,string,decimal,string)>(
                "SELECT status,transactionconfirmationdata,ordinaryrewardpolicy,reward,miner FROM blocks WHERE poolid=@id",new{id}));
            Assert.Equal((2L,0L,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
                (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id),
                (SELECT count(*) FROM payments WHERE poolid=@id),(SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id)",new{id}));
            Assert.Equal(("dan",10m),await db.Admin.QuerySingleAsync<(string,decimal)>("SELECT address,amount FROM balances WHERE poolid=@id",new{id}));
            if(original==PayoutScheme.PROP)
            {
                cfg.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
                cfg.OrdinaryRewardPolicy=OrdinaryRewardPolicy.Capture(cfg);
                await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,cfg.OrdinaryRewardPolicy,default);
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(30m);
                handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
                var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                row.Status=BlockStatus.Confirmed;
                var scheme=new PROPPaymentScheme(db.Factory,shares,blocks,balances);
                // An older journal can arrive after preflight, even during
                // settlement. A higher, later row is outside the normal window.
                Assert.True(await manager.RunBlockUpdateTransactionAsync(cfg,row,async (c,t)=>{
                    var allocated=await manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,scheme,default);
                    Assert.True(await blocks.InsertAsync(db.Admin,null,new Block {PoolId=id,BlockHeight=110,Created=row.Created.AddMinutes(1),
                        Status=BlockStatus.Pending,NetworkDifficulty=1,Reward=20,Miner="late",TransactionConfirmationData="late"}));
                    return allocated;
                }));
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));
                Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
                // Simulate independent reconciliation of the late test record.
                await db.Admin.ExecuteAsync("UPDATE blocks SET status='orphaned',reward=0 WHERE poolid=@id AND blockheight=110",new{id});
                for(var pass=0;pass<2;pass++)
                    await manager.RunBlockUpdateTransactionAsync(cfg,row,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,scheme,default));
                Assert.Equal(new[]{("alice",15m),("dan",15m)},await db.Admin.QueryAsync<(string,decimal)>(
                    "SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
                Assert.Equal(("confirmed",stamp),await db.Admin.QuerySingleAsync<(string,string)>(
                    "SELECT status,ordinaryrewardpolicy FROM blocks WHERE poolid=@id AND blockheight=100",new{id}));
            }
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RetryCannotStrandEarlierWinner()
    {
        await using var db=await Database.Create();
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        foreach(var coin in new[]{"litecoin","dogecoin","bitcoin","bitcoin-cash"})
        foreach(var scheme in new[]{PayoutScheme.SOLO,PayoutScheme.PPS})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id=coin+"-retry-"+scheme;
            cfg.PaymentProcessing.PayoutScheme=scheme;
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            cfg.OrdinaryRewardPolicy=OrdinaryRewardPolicy.Capture(cfg);
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            var calls=new System.Collections.Generic.List<ulong>();
            handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(c=>{
                var rows=c.Arg<Block[]>();
                foreach(var row in rows) row.Status=BlockStatus.Confirmed;
                return Task.FromResult(rows.OrderByDescending(x=>x.BlockHeight).ToArray());
            });
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(c=>{
                calls.Add(c.Arg<Block>().BlockHeight);
                return Task.FromResult(30m);
            });
            var time=DateTime.UtcNow.AddMinutes(-1);
            Block Candidate(ulong height,string miner,int offset) => new() {PoolId=id,BlockHeight=height,Miner=miner,Status=BlockStatus.Pending,
                Reward=30,NetworkDifficulty=1,Created=time.AddSeconds(offset),TransactionConfirmationData=miner,OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy};
            Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(101,"alice",0)));
            Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(102,"dan",scheme==PayoutScheme.SOLO?-1:1)));
            await using var lease=new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await lease.TryAcquireAsync(default));
            var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
            Task Cycle() => manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme==PayoutScheme.SOLO?
                new SOLOPaymentScheme(shares,balances):new PPSPaymentScheme(shares),default);
            using(var writer=db.Admin.BeginTransaction())
            {
                Assert.True(await blocks.InsertAsync(db.Admin,writer,Candidate(103,"transient",3)));
                await Cycle();
                writer.Rollback();
            }
            Assert.Equal(new ulong[]{101},calls);
            Assert.Equal(2,(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id)).Length);
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));
            await Cycle();
            await Cycle();
            Assert.Equal(new ulong[]{101,101,102},calls);
            Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status='confirmed'",new{id}));
            Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            foreach(var miner in new[]{"alice","dan"})
                Assert.Equal(scheme==PayoutScheme.SOLO?30m:0m,await balances.GetBalanceAsync(db.Admin,id,miner));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_DuplicateHeightCannotPayTwice()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var shares=new ShareRepository(mapper);
        foreach(var coin in new[]{"bitcoin","bitcoin-cash"})
        foreach(var mode in new[]{"concurrent","writers","replay","replacement","mixed"})
        {
            var config=CapacityConfig();
            var cfg=config.Pools.Single();
            var id=cfg.Id=coin+"-"+mode;
            cfg.Coin=coin;
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            cfg.RewardRecipients=[new(){Address="fee",Percentage=4}];
            OrdinaryRewardPolicy.Install(config);
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(async call=>{
                await balances.AddAmountAsync(call.Arg<IDbConnection>(),call.Arg<IDbTransaction>(),id,"fee",0.125m,"fee");
                return 3m;
            });
            var time=DateTime.UtcNow.AddMinutes(-1);
            Block Candidate(bool second) => new() {PoolId=id,BlockHeight=110,Created=time,Status=BlockStatus.Pending,
                Hash=new string(second && mode=="replacement"?'b':'a',64),Miner=second && mode=="replacement"?"dan":"alice",
                Reward=3.125m,NetworkDifficulty=1,Type=second && mode=="mixed"?"bitcoin-direct":null,
                TransactionConfirmationData="coinbase",OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy};
            Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(false)));
            async Task Pass(bool inject=false)
            {
                await using var owner=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await owner.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,config,new MessageBus(),owner,new ProcessStatus());
                foreach(var pending in (await blocks.GetPendingBlocksForPoolAsync(db.Admin,id)).OrderBy(x=>x.Id))
                {
                    pending.Status=BlockStatus.Confirmed;
                    var retry=await manager.RunBlockUpdateTransactionAsync(cfg,pending,async(c,t)=>{
                        var result=await manager.ApplyConfirmedBlockAsync(c,t,pool,pending,handler,new SOLOPaymentScheme(shares,balances),default);
                        if(inject) Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(true)));
                        return result;
                    });
                    Assert.Equal(inject,retry);
                }
                if(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default))
                    await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            }
            if(mode=="writers")
            {
                Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(true)));
                await using var owner=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await owner.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,config,new MessageBus(),owner,new ProcessStatus());
                var contenders=await blocks.GetPendingBlocksForPoolAsync(db.Admin,id);
                Assert.Equal(2,contenders.Count());
                await Task.WhenAll(contenders.Select(pending=>{
                    pending.Status=BlockStatus.Confirmed;
                    return manager.RunBlockUpdateTransactionAsync(cfg,pending,(c,t)=>
                        manager.ApplyConfirmedBlockAsync(c,t,pool,pending,handler,new SOLOPaymentScheme(shares,balances),default));
                })).WaitAsync(TimeSpan.FromSeconds(20));
            }
            else if(mode=="concurrent")
            {
                await Pass(true);
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));
            }
            else
            {
                await Pass();
                if(mode=="replay")
                {
                    await using var lab=new AccountingLab(db,config);
                    var replay=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=110,Created=time,Miner="alice",
                        IsBlockCandidate=true,BlockHash=new string('a',64),IpAddress="127.0.0.1",NetworkDifficulty=1,Difficulty=1,
                        TransactionConfirmationData="coinbase",BlockReward=3.125m,OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy};
                    await lab.Recorder.WriteRecoveryJournalAsync([replay]);
                    await lab.Recorder.RecoverSharesAsync(config.ShareRecoveryFile);
                }
                else Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(true)));
                Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            }
            await Pass();
            await Pass();
            Assert.Equal(new[]{"confirmed","quarantined"},await db.Admin.QueryAsync<string>(
                "SELECT status FROM blocks WHERE poolid=@id ORDER BY status",new{id}));
            Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            foreach(var table in new[]{"balances","balance_changes"})
                Assert.Equal(new[]{("alice",3m),("fee",0.125m)},await db.Admin.QueryAsync<(string,decimal)>(
                    $"SELECT address,amount FROM {table} WHERE poolid=@id ORDER BY address",new{id}));
            await handler.ReceivedWithAnyArgs(0).PayoutAsync(default,default,default);
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>(@"SELECT (SELECT count(*) FROM payments WHERE poolid=@id)
                +(SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id)",new{id}));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RecoveryRejectsUnknownAndChangedTermsBeforeWriting()
    {
        await using var db=await Database.Create();
        foreach(var mode in new[]{"legacy","v1","fee","self","retained","rotation"})
        {
            var config=CapacityConfig();
            var cfg=config.Pools.Single();
            var id=cfg.Id="ordinary-recovery-"+mode;
            cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            cfg.Address=mode=="self"?"alice":"original";
            cfg.RewardRecipients=[new(){Address="alice",Percentage=2},new(){Address="bob",Percentage=1}];
            var policy=OrdinaryRewardPolicy.Capture(cfg);
            Array.Reverse(cfg.RewardRecipients);
            Assert.Equal(policy,OrdinaryRewardPolicy.Capture(cfg));
            cfg.Address=mode=="retained"?"alice":"another";
            if(mode=="fee") cfg.RewardRecipients[0].Percentage=4;
            if(mode is "self" or "retained") Assert.NotEqual(policy,OrdinaryRewardPolicy.Capture(cfg));
            if(mode=="rotation") Assert.Equal(policy,OrdinaryRewardPolicy.Capture(cfg));
            await using var lab=new AccountingLab(db,config);
            var share=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=120,Created=DateTime.UtcNow,Miner="dan",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            var candidate=share.SnapshotForBeamReceipt();
            candidate.IsBlockCandidate=true;
            candidate.BlockHash=new string('a',64);
            candidate.BlockReward=30;
            candidate.TransactionConfirmationData="proof";
            candidate.OrdinaryRewardPolicy=mode switch { "legacy"=>null,"v1"=>policy.Replace("v2","v1"),_=>policy };
            await lab.Recorder.WriteRecoveryJournalAsync([share,candidate]);
            var original=await System.IO.File.ReadAllBytesAsync(config.ShareRecoveryFile);
            if(mode=="rotation")
            {
                await ImportWithRecoveryCli(db,config,cfg,journal:config.ShareRecoveryFile);
                Assert.Equal(policy,await db.Admin.QuerySingleAsync<string>("SELECT ordinaryrewardpolicy FROM blocks WHERE poolid=@id",new{id}));
                continue;
            }
            await ImportWithRecoveryCli(db,config,cfg,false,config.ShareRecoveryFile,
                error:mode is "legacy" or "v1"?"previous release":"restore the original terms");
            Assert.Equal(original,await System.IO.File.ReadAllBytesAsync(config.ShareRecoveryFile));
            Assert.False(System.IO.File.Exists(lab.Recorder.RecoveryImportStateFilename));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>(@"SELECT (SELECT count(*) FROM shares WHERE poolid=@id)
                +(SELECT count(*) FROM blocks WHERE poolid=@id)+(SELECT count(*) FROM balance_changes WHERE poolid=@id)
                +(SELECT count(*) FROM balances WHERE poolid=@id)+(SELECT count(*) FROM share_recovery_imports)",new{id}));
            await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,OrdinaryRewardPolicy.Capture(cfg),default);
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_MergedPairBindsBothSidesAndWallet()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var config=CapacityConfig();
        var parent=config.Pools.Single();
        parent.Id="bound-ltc";
        parent.Template=ModuleInitializer.CoinTemplates["litecoin"];
        parent.Coin="litecoin";
        parent.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        parent.Address="parent-address";
        parent.RewardRecipients=[new(){Address="fee",Percentage=1}];
        var aux=new PoolConfig { Id="bound-doge",Enabled=true,Coin="dogecoin",Template=ModuleInitializer.CoinTemplates["dogecoin"],
            Address="aux-address",PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.PPLNS},
            RewardRecipients=[new(){Address="aux-fee",Percentage=1}] };
        parent.Extra=new System.Collections.Generic.Dictionary<string,object>{["mergedMining"]=new{enabled=true,auxPoolId=aux.Id,routeRevision=7}};
        config.Pools=[parent,aux];
        OrdinaryRewardPolicy.Install(config);
        var pair=OrdinaryRewardPolicy.Merged(parent,aux);
        await using var owner=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        foreach(var side in config.Pools)
        {
            var id=side.Id;
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,type,status,miner,networkdifficulty,created,transactionconfirmationdata,reward,ordinaryrewardpolicy)
                VALUES(@id,101,@type,'pending','alice',1,now(),'proof',50,@stamp)",
                new{id,type=side==parent?"merged-parent":"auxpow",stamp=side.MergedRewardPolicies.Single()});
            await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,side.OrdinaryRewardPolicy,default,side.MergedRewardPolicies);
        }
        foreach(var mode in new[]{"factor","increase","decrease","replace","self","revision","solo"})
        {
            aux.PaymentProcessing.PayoutSchemeConfig=mode=="factor"?Newtonsoft.Json.Linq.JObject.Parse("{'factor':1}"):null;
            aux.RewardRecipients[0].Percentage=mode=="increase"?5m:mode=="decrease"?0.5m:1m;
            parent.RewardRecipients[0].Address=mode=="replace"?"new":"fee";
            parent.Address=mode=="self"?"fee":"parent-address";
            parent.Extra["mergedMining"]=new{enabled=true,auxPoolId=aux.Id,routeRevision=mode=="revision"?8:7};
            if(mode=="solo")
            {
                parent.Id="independent-ltc";
                aux.Id="independent-doge";
                parent.Extra["mergedMining"]=new{enabled=true,auxPoolId=aux.Id,routeRevision=7};
                aux.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
                OrdinaryRewardPolicy.Install(config);
                pair=OrdinaryRewardPolicy.Merged(parent,aux);
                foreach(var side in config.Pools)
                    await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,type,status,miner,networkdifficulty,created,
                        transactionconfirmationdata,reward,ordinaryrewardpolicy,mergedsoloentitlement)
                        VALUES(@Id,102,@type,'pending','alice',1,now(),'solo-proof',50,@stamp,true)",
                        new {side.Id,type=side==parent?"merged-parent":"auxpow",stamp=side.MergedRewardPolicies.Single()});
                parent.RewardRecipients[0].Percentage=2m;
            }
            OrdinaryRewardPolicy.Install(config);
            foreach(var side in config.Pools)
            {
                Assert.DoesNotContain(side==parent?pair.Parent:pair.Auxiliary,side.MergedRewardPolicies);
                await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(
                    db.Admin,side.Id,side.OrdinaryRewardPolicy,default,side.MergedRewardPolicies));
                var batch=WalletPayoutBatch.Create(side.Id,[new Balance {Address="alice",Amount=50}]) with {
                    OrdinaryRewardPolicy=side.OrdinaryRewardPolicy, MergedRewardPolicies=side.MergedRewardPolicies,CheckMergedOutcomes=true };
                Assert.False(await owner.TryBeginWalletPayoutAsync(default,batch));
            }
        }
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_LateSharedCreditBlocksWallet()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        using var services=new ContainerBuilder().Build();
        foreach(var scheme in new[]{PayoutScheme.PROP,PayoutScheme.PPLNS,PayoutScheme.PPLNSBF,PayoutScheme.SOLO})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id="late-"+scheme;
            cfg.Coin=scheme==PayoutScheme.PPLNS?"bitcoin-cash":"bitcoin";
            cfg.Template=ModuleInitializer.CoinTemplates[cfg.Coin];
            cfg.PaymentProcessing.PayoutScheme=scheme;
            OrdinaryRewardPolicy.Install(cluster);
            var independent=scheme==PayoutScheme.SOLO;
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata,ordinaryrewardpolicy)
                VALUES(@id,102,now(),'confirmed','dan',1,'paid',@policy);
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'dan',30,now(),now())",
                new{id,policy=cfg.OrdinaryRewardPolicy});
            await using var lab=new AccountingLab(db,cluster);
            var winner=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=101,Created=DateTime.UtcNow.AddMinutes(-2),
                Miner="alice",IsBlockCandidate=true,BlockHash=new string('a',64),BlockReward=10,TransactionConfirmationData="late",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            OrdinaryRewardPolicy.StampCandidate(cfg,winner);
            await lab.Recorder.WriteRecoveryJournalAsync([winner]);
            await ImportWithRecoveryCli(db,cluster,cfg,journal:cluster.ShareRecoveryFile);
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            for(var pass=0;pass<(independent?1:3);pass++)
            {
                if(pass==2)
                {
                    cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
                    OrdinaryRewardPolicy.Install(cluster);
                }
                await using var owner=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await owner.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),
                    new BalanceRepository(mapper),cluster,new MessageBus(),owner,new ProcessStatus());
                Assert.Equal(!independent,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
                await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
                await handler.ReceivedWithAnyArgs(independent?1:0).PayoutAsync(default,default,default);
                if(pass!=0 || independent) continue;
                var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                row.Status=BlockStatus.Confirmed;
                await manager.RunBlockUpdateTransactionAsync(cfg,row,(_,_)=>throw new InvalidOperationException("late allocation"));
                Assert.True(await db.Admin.ExecuteScalarAsync<bool>(@"SELECT status='quarantined' AND
                    starts_with(transactionconfirmationdata,'merged-conflict:') FROM blocks WHERE poolid=@id AND blockheight=101",new{id}));
            }
            Assert.Equal(independent?1:0,await db.Admin.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new{id}));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_ProducerJournalRoundTrip()
    {
        await using var db=await Database.Create();
        foreach(var coin in new[]{"bitcoin-blake2b","bitrae","bitcoin","bitcoin-cash","litecoin","dogecoin"})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id="local-"+coin;
            cfg.Coin=coin;
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            var pps=coin is "bitcoin-blake2b" or "bitrae";
            cfg.PaymentProcessing.Enabled=pps;
            var other=CapacityConfig().Pools.Single();
            other.Id="other-"+coin;
            other.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            cluster.Pools=[cfg,other];
            OrdinaryRewardPolicy.Install(cluster);
            await using var lab=new AccountingLab(db,cluster);
            var candidate=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=120,Created=DateTime.UtcNow,Miner="dan",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1",IsBlockCandidate=true,BlockHash=new string('b',64),
                BlockReward=30,TransactionConfirmationData="proof"};
            OrdinaryRewardPolicy.StampCandidate(cfg,candidate);
            if(pps) candidate=Miningcore.Blockchain.Bitcoin.BitcoinJobManager.CreateCandidateWithoutAccounting(candidate);
            candidate=ProtoBuf.Serializer.DeepClone(candidate.CreateRelaySnapshot("sender"));
            ShareReceiver.NormalizeCreatedTimestamp(candidate,DateTime.UtcNow);
            candidate.BlockReward=(decimal)candidate.BlockRewardDouble;
            Assert.Null(candidate.OrdinaryRewardPolicy);
            Assert.Equal(pps,candidate.MiningOnlyPolicy==null);
            Assert.True(OrdinaryRewardPolicy.MatchesLiveCandidate(cfg,candidate));
            var share=new Miningcore.Blockchain.Share {PoolId=other.Id,BlockHeight=1,Created=DateTime.UtcNow,
                Miner="alice",NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            await lab.Recorder.WriteRecoveryJournalAsync([share,candidate]);
            if(!pps)
            {
                cfg.PaymentProcessing.Enabled=true;
                await ImportWithRecoveryCli(db,cluster,cfg,false,cluster.ShareRecoveryFile,error:"restore the original terms");
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{other.Id}));
                cfg.PaymentProcessing.Enabled=false;
            }
            await ImportWithRecoveryCli(db,cluster,cfg,journal:cluster.ShareRecoveryFile);
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{other.Id}));
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>(@"SELECT count(*) FROM blocks WHERE poolid=@id
                AND ordinaryrewardpolicy IS NULL AND status='pending' AND type IS NOT DISTINCT FROM @type",new{id,type=pps?"bitcoin-direct":null}));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes"));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_ValidatesIndexAndPaidHistory()
    {
        await using var db=await Database.Create();
        async Task Refuse(string reason)
        {
            var ex=await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(db.Admin,"old","terms",default));
            Assert.Contains(reason,ex.Message);
        }
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata)
            VALUES('old',90,now(),'confirmed','alice',1,'proof'),('old',90,now(),'confirmed','dan',1,'second')");
        await Refuse("duplicate paid heights");
        await db.Admin.ExecuteAsync(@"UPDATE blocks SET status='quarantined',transactionconfirmationdata='merged-conflict:allocated:second' WHERE miner='dan'");
        await Refuse("duplicate paid heights");
        await db.Admin.ExecuteAsync(@"DROP INDEX idx_blocks_round_unresolved;
            CREATE INDEX idx_blocks_round_unresolved ON blocks(poolid,id,created) WHERE status='pending'");
        await Refuse("idx_blocks_round_unresolved");
        await db.Admin.ExecuteAsync(@"DROP INDEX idx_blocks_round_unresolved;
            CREATE INDEX idx_blocks_round_unresolved ON blocks(poolid,created,id) WHERE status IN ('pending','quarantined') AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
            DROP INDEX idx_blocks_custodial_credit;
            CREATE UNIQUE INDEX idx_blocks_custodial_credit ON blocks(poolid,blockheight) WHERE status='confirmed' AND type='bitcoin-direct'");
        await Refuse("idx_blocks_custodial_credit");
        await db.Admin.ExecuteAsync(@"DROP INDEX idx_blocks_custodial_credit;
            UPDATE blocks SET status='confirmed',ordinaryrewardpolicy='ordinary-v2:SOLO:'||repeat('A',64) WHERE poolid='old'");
        var duplicate=await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Admin.ExecuteAsync(
            @"CREATE UNIQUE INDEX CONCURRENTLY idx_blocks_custodial_credit ON blocks(poolid,blockheight)
                WHERE status='confirmed' AND ordinaryrewardpolicy IS NOT NULL AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'"));
        Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation,duplicate.SqlState);
        Assert.False(await db.Admin.ExecuteScalarAsync<bool>("SELECT indisvalid FROM pg_index WHERE indexrelid='idx_blocks_custodial_credit'::regclass"));
        await Refuse("idx_blocks_custodial_credit");
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RecoveryIsolatesForeignRoutes()
    {
        await using var db=await Database.Create();
        foreach(var reverse in new[]{false,true})
        {
            var id="aux-"+reverse;
            PoolConfig Side(string name,bool auxiliary=false)
            {
                var coin=auxiliary?"dogecoin":"litecoin";
                return new PoolConfig { Id=name,Enabled=true,Coin=coin,Template=ModuleInitializer.CoinTemplates[coin],
                    PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.SOLO},
                    Extra=auxiliary?null:new System.Collections.Generic.Dictionary<string,object>{["mergedMining"]=new{enabled=true,auxPoolId=id}} };
            }
            var cluster=CapacityConfig();
            var unrelated=cluster.Pools.Single();
            unrelated.Id="retired-"+reverse;
            unrelated.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            var first=Side("first-"+reverse);
            var second=Side("second-"+reverse);
            var aux=Side(id,true);
            cluster.Pools=[unrelated,first,second,aux];
            if(reverse) Array.Reverse(cluster.Pools);
            OrdinaryRewardPolicy.Install(cluster);
            Assert.Equal(2,aux.MergedRewardPolicies.Length);
            await using var lab=new AccountingLab(db,cluster);
            var ordinary=new Miningcore.Blockchain.Share {PoolId=unrelated.Id,BlockHeight=1,Created=DateTime.UtcNow,Miner="dan",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            var awards=aux.MergedRewardPolicies.Select((stamp,i)=>new Miningcore.Blockchain.Share {
                PoolId=id,IsBlockCandidate=true,BlockOnly=true,BlockType="auxpow",OrdinaryRewardPolicy=stamp,
                Miner="finder-"+i,BlockHash=new string(i==0?'c':'d',64),BlockReward=10,BlockHeight=101+i,
                NetworkDifficulty=1,Difficulty=1,Created=DateTime.UtcNow,IpAddress="127.0.0.1",TransactionConfirmationData="proof"
            }).ToArray();
            await lab.Recorder.WriteRecoveryJournalAsync([ordinary,..awards]);
            var original=await System.IO.File.ReadAllBytesAsync(cluster.ShareRecoveryFile);
            await ImportWithRecoveryCli(db,cluster,aux,false,cluster.ShareRecoveryFile,
                error:"restore the original terms",malformedRecipientsFor:first.Id);
            Assert.Equal(original,await System.IO.File.ReadAllBytesAsync(cluster.ShareRecoveryFile));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{unrelated.Id}));
            await ImportWithRecoveryCli(db,cluster,aux,journal:cluster.ShareRecoveryFile,malformedRecipientsFor:unrelated.Id);
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{unrelated.Id}));
            Assert.Equal(aux.MergedRewardPolicies, (await db.Admin.QueryAsync<string>(
                "SELECT ordinaryrewardpolicy FROM blocks WHERE poolid=@id AND mergedsoloentitlement ORDER BY blockheight",new{id})).ToArray());
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_ForeignMergedStampHoldsOnlyDependentRewards()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        foreach(var scheme in new[] {PayoutScheme.PROP, PayoutScheme.PPLNS, PayoutScheme.SOLO})
        foreach(var concurrent in new[] {false,true})
            await CheckForeignMergedHistoryAsync(db,scheme,concurrent);
    }

    private static async Task CheckForeignMergedHistoryAsync(Database db, PayoutScheme scheme, bool concurrent)
    {
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.Id=$"foreign-{scheme}-{concurrent}";
        cfg.Coin="litecoin";
        cfg.Template=ModuleInitializer.CoinTemplates[cfg.Coin];
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        OrdinaryRewardPolicy.Install(cluster);
        var aux = new PoolConfig { Id="other-doge", Template=ModuleInitializer.CoinTemplates["dogecoin"],
            PaymentProcessing=new(){ Enabled=true, PayoutScheme=scheme } };
        var parent = new PoolConfig { Id=cfg.Id, Template=cfg.Template, PaymentProcessing=aux.PaymentProcessing,
            Extra=new System.Collections.Generic.Dictionary<string,object> {["mergedMining"]=new {enabled=true,auxPoolId=aux.Id}} };
        var foreign = OrdinaryRewardPolicy.Merged(parent,aux).Parent;
        Assert.False(OrdinaryRewardPolicy.MatchesLiveCandidate(cfg,new Miningcore.Blockchain.Share {
            IsBlockCandidate=true,BlockType="merged-parent",OrdinaryRewardPolicy=foreign}));
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,type,miner,networkdifficulty,transactionconfirmationdata,ordinaryrewardpolicy)
            VALUES(@Id,101,now()-interval '1 minute','pending',NULL,'alice',1,'ordinary',@policy);
            INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@Id,'alice','',101,1,1,now()-interval '2 minutes'),(@Id,'dan','',102,1,1,now())",
            new{cfg.Id,policy=cfg.OrdinaryRewardPolicy});
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var shares=new ShareRepository(mapper);
        var pool=Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        var handler=Substitute.For<IPayoutHandler>();
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(30m);
        await using var owner=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),owner,new ProcessStatus());
        Task<bool> Import() => blocks.InsertAsync(db.Admin,null,new Block {PoolId=cfg.Id, BlockHeight=102,
            Type="merged-parent", Hash=new string('a',64), Created=DateTime.UtcNow, Miner="dan",
            NetworkDifficulty=1, Status=BlockStatus.Pending, TransactionConfirmationData="foreign", OrdinaryRewardPolicy=foreign});
        Task<int> Count() => db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new {cfg.Id});
        if(concurrent)
        {
            var first=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id));
            first.Status=BlockStatus.Confirmed;
            first.Reward=30;
            Assert.True(await manager.RunBlockUpdateTransactionAsync(cfg,first,async (c,t) =>
            {
                var applied=await manager.ApplyConfirmedBlockAsync(c,t,pool,first,handler,new SOLOPaymentScheme(shares,balances),default);
                Assert.Equal(1,await c.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new {cfg.Id},t));
                Assert.True(await Import());
                return applied;
            }));
            Assert.Equal(2,await Count());
            Assert.Equal(0m,await balances.GetBalanceAsync(db.Admin,cfg.Id,"alice"));
        }
        else Assert.True(await Import());
        var rows=await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id);
        var mismatched=rows.Single(x=>x.IsMergedReward);
        foreach(var status in new[]{BlockStatus.Pending,BlockStatus.Orphaned,BlockStatus.Confirmed})
        {
            mismatched.Status=status;
            Assert.False(await manager.RunBlockUpdateTransactionAsync(cfg,mismatched,(_,_)=>throw new InvalidOperationException("foreign award")));
        }
        var good=rows.Single(x=>!x.IsMergedReward);
        good.Status=BlockStatus.Confirmed;
        good.Reward=30;
        await manager.RunBlockUpdateTransactionAsync(cfg,good,(c,t)=>manager.ApplyConfirmedBlockAsync(
            c,t,pool,good,handler,new SOLOPaymentScheme(shares,balances),default));
        Assert.Equal(30m,await balances.GetBalanceAsync(db.Admin,cfg.Id,"alice"));
        Assert.Equal(mismatched.Id,Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id)).Id);
        Assert.Equal(2,await Count());
        await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_ExampleRelayPreservesDisputes()
    {
        static ClusterConfig Example(string role)
        {
            var config = Program.ReadConfig(System.IO.Path.Combine(AppContext.BaseDirectory, "examples",
                $"bitcoin_share_relay_{role}.json"), false);
            var side = config.Pools.Single();
            side.Template = ModuleInitializer.CoinTemplates[side.Coin];
            OrdinaryRewardPolicy.Install(config);
            return config;
        }

        await using var db = await Database.Create();
        var sender = Example("sender");
        var receiver = Example("recorder");
        var edge = sender.Pools.Single();
        var central = receiver.Pools.Single();
        var id = central.Id;
        Assert.False(sender.PaymentProcessing.Enabled);
        Assert.False(Program.RequiresLocalPpsRecorder(sender));
        Assert.True(receiver.PaymentProcessing.Enabled);
        Assert.NotNull(central.OrdinaryRewardPolicy);
        Assert.Equal(central.OrdinaryRewardPolicy, edge.OrdinaryRewardPolicy);
        Assert.Equal(sender.ShareRelay.PublishUrl, receiver.ShareRelays.First().Url);
        Assert.Throws<PoolStartupException>(() => ShareRelaySecurity.Validate(receiver));
        var url = RelayUrl();
        sender.ShareRelay.PublishUrl = url;
        sender.ShareRelay.SharedEncryptionKey = RelayTestKey;
        receiver.ShareRelays = [receiver.ShareRelays.First()];
        receiver.ShareRelays[0].Url = url;
        receiver.ShareRelays[0].SharedEncryptionKey = RelayTestKey;
        await using var lab = new AccountingLab(db, receiver);
        await lab.Start();
        var bus = new MessageBus();
        using var relay = new ShareRelay(sender, bus);
        using var rx = new ShareReceiver(receiver, new Miningcore.Time.StandardClock(), lab.Bus,
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(15), lab.Recorder, db.Factory);
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(central);
        pool.ShareMultiplier.Returns(1d);
        var path = ShareRecorder.RewardConflictPath(receiver.ShareRecoveryFile, url);
        Miningcore.Blockchain.Share Frame(long height) => new() {
            PoolId = id, BlockHeight = height, Miner = "finder", IpAddress = "127.0.0.1",
            Difficulty = 10, NetworkDifficulty = 100, Created = DateTime.UtcNow,
            IsBlockCandidate = true, BlockHash = height.ToString("x64"), TransactionConfirmationData = "proof", BlockReward = 10
        };
        await rx.StartAsync(default);
        await relay.StartAsync(default);
        try
        {
            lab.Bus.SendMessage(new PoolStatusNotification {
                Pool = pool, Status = PoolStatus.Online });
            await Until(() => Task.FromResult(rx.AttachedPoolCount == 1), 10);
            // Warm up PUB/SUB with statistics only. Publish the winner once.
            await Until(async () =>
            {
                bus.SendMessage(new Miningcore.Blockchain.Share {PoolId=id, Miner="stat", BlockHeight=100,
                    IpAddress="127.0.0.1", Difficulty=1, NetworkDifficulty=100, Created=DateTime.UtcNow});
                await Task.Delay(100);
                return await db.Admin.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM shares WHERE miner='stat')");
            }, 20);
            var valid = Frame(101);
            OrdinaryRewardPolicy.StampCandidate(edge, valid);
            bus.SendMessage(valid);
            await Until(async () => await db.Admin.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM blocks WHERE status='pending')"), 20);
            Assert.Equal(("finder", central.OrdinaryRewardPolicy), await db.Admin.QuerySingleAsync<(string,string)>(
                "SELECT miner,ordinaryrewardpolicy FROM blocks WHERE poolid=@id", new {id}));

            edge.PaymentProcessing.Enabled = false;
            OrdinaryRewardPolicy.Install(sender);
            var miningOnly = Frame(102);
            OrdinaryRewardPolicy.StampCandidate(edge, miningOnly);
            bus.SendMessage(miningOnly);
            await Until(() => Task.FromResult(System.IO.File.Exists(path)), 15);
            edge.PaymentProcessing.Enabled = true;
            edge.RewardRecipients[0].Percentage = 1;
            OrdinaryRewardPolicy.Install(sender);
            var foreign = Frame(103);
            OrdinaryRewardPolicy.StampCandidate(edge, foreign);
            bus.SendMessage(foreign);
            await Until(async () =>
            {
                try { return (await System.IO.File.ReadAllTextAsync(path)).Contains(foreign.BlockHash); }
                catch(System.IO.IOException) { return false; } // Append holds exclusive ownership.
            }, 15);
        }
        finally
        {
            await relay.StopAsync(default);
            await rx.StopAsync(default);
            await lab.Stop();
        }

        await using var restarted = new AccountingLab(db, receiver, reuseDirectory:true);
        // A legacy JSON frame has no ledger binding. Even a missing fingerprint
        // must be retained, never inferred from the current owner configuration.
        using(var sub = new ShareReceiver(receiver, new Miningcore.Time.StandardClock(), restarted.Bus, restarted.Recorder, db.Factory))
        using(var reader = new ZeroMQ.ZSocket(ZeroMQ.ZSocketType.PAIR) { ReceiveTimeout = TimeSpan.FromSeconds(5) })
        using(var writer = new ZeroMQ.ZSocket(ZeroMQ.ZSocketType.PAIR) { SendTimeout = TimeSpan.FromSeconds(5) })
        {
            var address = "inproc://ordinary-" + Guid.NewGuid().ToString("N");
            reader.Bind(address);
            writer.Connect(address);
            using var json = new ZeroMQ.ZMessage { new ZeroMQ.ZFrame(id), new ZeroMQ.ZFrame((uint)ShareRelay.WireFormat.Json),
                new ZeroMQ.ZFrame(Newtonsoft.Json.JsonConvert.SerializeObject(Frame(104))) };
            writer.SendMessage(json);
            using var incoming = reader.ReceiveMessage();
            Assert.NotNull(incoming);
            await sub.ProcessMessageAsync(url, incoming);
        }
        var evidence = await System.IO.File.ReadAllTextAsync(path);
        Assert.Contains(Frame(104).BlockHash, evidence);
        Assert.Contains("mining-only-v1:", evidence);
        Assert.Contains(edge.OrdinaryRewardPolicy, evidence);
        Assert.Contains("finder", evidence);
        await ImportWithRecoveryCli(db, receiver, central, false, path, error:null);
        Assert.Equal(evidence, await System.IO.File.ReadAllTextAsync(path));
        Assert.Equal(1, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE status='pending'"));
        Assert.Equal(1, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE status='quarantined'"));
        Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>(@"SELECT (SELECT count(*) FROM shares WHERE blockheight>101)
            + (SELECT count(*) FROM balance_changes) + (SELECT count(*) FROM miningcore_payout_control.batches)"));
        await Assert.ThrowsAsync<PoolStartupException>(() => OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,central.OrdinaryRewardPolicy,default));
        using var services = new ContainerBuilder().Build();
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var manager = new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),
            new BalanceRepository(mapper),receiver,new MessageBus(),Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
        var pending = Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
        pending.Status = BlockStatus.Confirmed;
        Assert.False(await manager.RunBlockUpdateTransactionAsync(central, pending,
            (_,_) => throw new InvalidOperationException("Disputed relay work reached settlement")));
        Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        await db.SetPaused(false);
        await using var owner = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        Assert.False(await owner.TryBeginWalletPayoutAsync(default,WalletPayoutBatch.Create(id,
            [new Balance {Address="finder",Amount=10}]) with { OrdinaryRewardPolicy=central.OrdinaryRewardPolicy }));
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_SharedHistoryUsesBothBounds()
    {
        await using var db = await Database.Create();
        using var services = new ContainerBuilder().Build();
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var shares = new ShareRepository(mapper);
        foreach(var coin in new[] {"bitcoin", "bitcoin-cash"})
        foreach(var mode in new[] {PayoutScheme.PROP, PayoutScheme.PPLNS, PayoutScheme.PPLNSBF})
        {
            var cluster = CapacityConfig();
            var cfg = cluster.Pools.Single();
            cfg.Coin = coin;
            cfg.Template = ModuleInitializer.CoinTemplates[coin];
            cfg.PaymentProcessing.PayoutScheme = mode;
            cfg.PaymentProcessing.PayoutSchemeConfig = Newtonsoft.Json.Linq.JObject.FromObject(new {factor=1,blockFinderPercentage=0});
            IPayoutScheme scheme = mode switch
            {
                PayoutScheme.PROP => new PROPPaymentScheme(db.Factory, shares, blocks, balances),
                PayoutScheme.PPLNSBF => new PPLNSBFPaymentScheme(db.Factory, shares, blocks, balances),
                _ => new PPLNSPaymentScheme(db.Factory, shares, blocks, balances)
            };
            await CheckOrdinaryOrderAsync(db, db.Factory, cfg, coin, scheme, blocks, shares, balances);
            foreach(var scenario in new[] {"lower", "higher", "equal", "clean"})
            {
                var id = cfg.Id = $"{coin}-{mode}-{scenario}";
                OrdinaryRewardPolicy.Install(cluster);
                var policy = cfg.OrdinaryRewardPolicy;
                var pool = Substitute.For<IMiningPool>();
                pool.Config.Returns(cfg);
                var handler = Substitute.For<IPayoutHandler>();
                handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c => c.Arg<double>());
                handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(50m);
                var time = DateTime.UtcNow.AddMinutes(-2);
                if(scenario!="clean")
                    await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata,ordinaryrewardpolicy)
                        VALUES(@id,@height,@paid,'confirmed','dan',1,'paid',@policy)",
                        new {id,policy,height=scenario=="lower"?102:100,paid=time.AddSeconds(scenario=="lower"?-1:scenario=="higher"?1:0)});
                await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,reward,transactionconfirmationdata,ordinaryrewardpolicy)
                    VALUES(@id,101,@time,'pending','alice',1,50,'winner',@policy);
                    INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                    VALUES(@id,'alice','',101,1,1,@time),(@id,'bob','',103,3,1,@time-interval '2 seconds')",
                    new {id,time,policy});
                var manager = new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),
                    Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
                var row = Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                row.Status = BlockStatus.Confirmed;
                var held = scenario!="clean";
                Assert.Equal(held,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
                await manager.RunBlockUpdateTransactionAsync(cfg,row,(c,t) =>
                    manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,scheme,default));
                Assert.Equal(held?"quarantined":"confirmed",await db.Admin.ExecuteScalarAsync<string>(
                    "SELECT status FROM blocks WHERE poolid=@id AND blockheight=101",new {id}));
                Assert.Equal(held,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
                await handler.ReceivedWithAnyArgs(held?0:1).UpdateBlockRewardBalancesAsync(default,default,default,default,default);
                Assert.Equal(held?0m:50m,await balances.GetBalanceAsync(db.Admin,id,"alice"));
                Assert.Equal(0m,await balances.GetBalanceAsync(db.Admin,id,"bob"));
                Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND miner='bob'",new {id}));
                if(held)
                    Assert.Equal((2L,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long)>(@"SELECT
                        (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id),
                        (SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id)",new {id}));
            }
        }
    }

    private static async Task CheckHistoricalCustodialPolicyAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var shares=new ShareRepository(mapper);
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        var pool=Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        foreach(var coin in new[]{"litecoin","dogecoin"})
        foreach(var policy in new[]{"ordinary","solo","null","false","missing"})
        {
            var id=cfg.Id=$"custodial-{coin}-{policy}";
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            var independent=policy=="solo";
            var handler=Substitute.For<IPayoutHandler>();
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(30m);
            var paidType=policy=="ordinary"?null:coin=="litecoin"?"merged-parent":"auxpow";
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,type,hash,miner,networkdifficulty,transactionconfirmationdata,mergedsoloentitlement)
                VALUES(@id,102,now(),'confirmed',@paidType,repeat('a',64),'dan',1,'paid',@flag);
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'dan',30,now(),now());
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                    VALUES(@id,'alice','',101,1,1,now()-interval '2 minutes')",
                new{id,paidType,flag=policy=="false"?false:independent?true:(bool?)null});
            if(policy=="missing") await db.Admin.ExecuteAsync("ALTER TABLE blocks DROP COLUMN mergedsoloentitlement");
            Assert.True(await blocks.InsertAsync(db.Admin,null,new Block {PoolId=id,BlockHeight=101,Created=DateTime.UtcNow.AddMinutes(-1),
                Miner="alice",Reward=30,NetworkDifficulty=1,Status=BlockStatus.Pending,TransactionConfirmationData="original-proof"}));
            Assert.Equal(!independent,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            for(var pass=0;pass<2;pass++)
            {
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                if(pass==0)
                {
                    var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                    row.Status=BlockStatus.Confirmed;
                    await manager.RunBlockUpdateTransactionAsync(cfg,row,(c,t)=>manager.ApplyConfirmedBlockAsync(
                        c,t,pool,row,handler,new SOLOPaymentScheme(shares,balances),default));
                }
                else await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            }
            await handler.ReceivedWithAnyArgs(independent?1:0).PayoutAsync(default,default,default);
            await handler.ReceivedWithAnyArgs(independent?1:0).UpdateBlockRewardBalancesAsync(default,default,default,default,default);
            var stored=await db.Admin.QuerySingleAsync<(string Status,string Evidence)>(
                "SELECT status,transactionconfirmationdata FROM blocks WHERE poolid=@id AND blockheight=101",new{id});
            Assert.Equal(independent?"confirmed":"quarantined",stored.Status);
            Assert.Contains("original-proof",stored.Evidence);
            Assert.Equal(!independent,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            Assert.Equal(independent?30m:0m,await balances.GetBalanceAsync(db.Admin,id,"alice"));
            Assert.Equal(30m,await balances.GetBalanceAsync(db.Admin,id,"dan"));
            Assert.Equal((independent?0L:1L,independent?1L:0L,0L,independent?1L:0L),
                await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
                    (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id),
                    (SELECT count(*) FROM payments WHERE poolid=@id),(SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id)",new{id}));
            if(policy=="missing") await db.Admin.ExecuteAsync("ALTER TABLE blocks ADD COLUMN mergedsoloentitlement boolean");
        }
    }

    private async Task CheckAdmissionContentionAsync()
    {
        await CheckAdmissionContentionAsync(false);
        await CheckAdmissionContentionAsync(true);
    }

    private async Task CheckAdmissionContentionAsync(bool merged)
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        await using var owner=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        var id = merged ? "bounded-admission-merged" : "bounded-admission-btc";
        var policy = "ordinary-v2:PROP:" + new string('A',64);
        // A no-conflict wallet admission must not read the entire paid history
        // just to prove that all unresolved heights and dates are newer.
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,type,hash,networkdifficulty,transactionconfirmationdata,ordinaryrewardpolicy)
            SELECT @id,i,now() + i*interval '1 second','confirmed',@type,lpad(to_hex(i),64,'0'),1,'paid',@policy
            FROM generate_series(1,300000) i",new {id,type=merged?"merged-parent":null,policy=merged?"merged-v2:P:"+new string('B',64):policy});
        foreach(var count in new[] {100,10000})
        {
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata)
                SELECT @id,i,now() + i*interval '1 second','pending',1,'new'
                FROM generate_series(@first,300000+@count) i;
                ANALYZE blocks",new {id,count,first=count==100?300001:300101});
            var args = new {poolId=id};
            var query = BlockRepository.WalletHoldQuery(true,true);
            Assert.False(await db.Admin.ExecuteScalarAsync<bool>(query,args));
            var plan = string.Join("\n", await db.Admin.QueryAsync<string>("EXPLAIN (ANALYZE, BUFFERS) " + query,args));
            output.WriteLine($"{id}: 300000 paid, {count} pending\n{plan}");
            Assert.DoesNotContain("Seq Scan on blocks",plan);
        }
        await db.Admin.ExecuteAsync("DELETE FROM blocks WHERE poolid=@id",new {id});
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,type,hash,networkdifficulty,transactionconfirmationdata,mergedsoloentitlement)
            SELECT @id,i,now(),'confirmed',@type,lpad(to_hex(i),64,'0'),1,'solo',@merged FROM generate_series(1,100000)i;
            UPDATE blocks SET ordinaryrewardpolicy=@policy WHERE poolid=@id AND NOT @merged;
            INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata,ordinaryrewardpolicy)
            VALUES(@id,100001,now()-interval '1 minute','pending',1,'older',@policy);
            ANALYZE blocks",new{id,merged,type=merged?"merged-parent":null,policy="ordinary-v2:SOLO:"+new string('A',64)});
        var batch=new WalletPayoutBatch(id,new string('d',64)) {CheckMergedOutcomes=merged,WalletScope=WalletLedger.Scope.MergedWallet,
            OrdinaryRewardPolicy=merged?null:"ordinary-v2:SOLO:"+new string('A',64)};
        using var recorder=await db.AdminFactory.OpenConnectionAsync();
        using var observer=await db.AdminFactory.OpenConnectionAsync();
        using(var blocker=db.Admin.BeginTransaction())
        {
            await db.Admin.ExecuteAsync("LOCK TABLE miningcore_payout_control.state IN ACCESS EXCLUSIVE MODE",transaction:blocker);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var admission=owner.TryBeginWalletPayoutAsync(default,batch);
            while(!await observer.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database()
                AND usename=@role AND wait_event_type='Lock' AND position('begin_batch' in query)>0)",new{role=db.AppRole}))
                await Task.Delay(10,deadline.Token);
            var timer=Stopwatch.StartNew();
            var insert=new BlockRepository(AutoMapperFactory.CreateMapper()).InsertAsync(recorder,null,new Block {
                PoolId=id,BlockHeight=100002,Created=DateTime.UtcNow,Miner="finder",Status=BlockStatus.Pending,
                NetworkDifficulty=1,TransactionConfirmationData="concurrent",OrdinaryRewardPolicy=batch.OrdinaryRewardPolicy},deadline.Token);
            Assert.False(await admission.WaitAsync(deadline.Token));
            Assert.True(await insert);
            output.WriteLine($"{id}: Recorder latency during stalled batch admission: {timer.ElapsedMilliseconds} ms");
            blocker.Rollback();
        }
        Assert.True(owner.CanReleaseOwnership);
        Assert.Equal(0,(await db.State()).OutstandingBatches);
        Assert.True(await owner.TryBeginWalletPayoutAsync(default,batch));
        await owner.CompleteWalletPayoutAsync(default);
    }
}
