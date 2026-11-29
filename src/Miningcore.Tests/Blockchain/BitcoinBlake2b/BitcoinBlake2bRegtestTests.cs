using System;
using System.Buffers.Binary;
using System.IO;
using System.Data;
using System.Net;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using CircularBuffer;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.BitcoinBlake2b;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Miningcore.Tests.Blockchain.Bitcoin;
using Miningcore.Time;
using Miningcore.VarDiff;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.BitcoinBlake2b;

internal sealed class BitcoinBlake2bIntegrationFactAttribute : FactAttribute
{
    internal const string BinaryEnvironmentVariable = "MININGCORE_TEST_BLAKE2B_BITCOIND";

    public BitcoinBlake2bIntegrationFactAttribute()
    {
        if(!File.Exists(Environment.GetEnvironmentVariable(BinaryEnvironmentVariable)))
            Skip = $"Set {BinaryEnvironmentVariable} to the pinned Knots binary";
    }
}

[Collection(BitcoinCorePayoutIntegrationCollection.Name)]
public class BitcoinBlake2bRegtestTests : TestBase
{
    [BitcoinBlake2bIntegrationFact]
    public async Task SingleNodeKnots_DisablesPeerDiscoveryAcrossGracefulRestart()
    {
        await using var node = await BitcoinPayoutHandlerRegtestTests.BitcoinCoreRegtestNode.StartAsync(
            true, Environment.GetEnvironmentVariable(BitcoinBlake2bIntegrationFactAttribute.BinaryEnvironmentVariable),
            initialBlocks: 0);
        var log = Path.Combine(node.DataDirectory, "regtest", "debug.log");
        for(var launch = 1; launch <= 2; launch++)
        {
            if(launch == 2) await node.RestartAsync();
            Assert.Empty((JArray) await node.RootRpcAsync("getpeerinfo"));
            // An empty peer list alone would also pass during a pending DNS lookup.
            Assert.Equal(launch, File.ReadLines(log).Count(line =>
                line.Contains("DNS seeding disabled", StringComparison.Ordinal)));
        }
    }

    [BitcoinBlake2bIntegrationFact]
    public Task HeaderV2_AllPayoutSchemes_SubmitAcceptedCustodialBlocks() => ExerciseAsync(false);

    [BitcoinBlake2bLedgerIntegrationFact]
    public Task HeaderV2_RealStratumPpsProof_CommitsExactlyOnceToPostgres() => ExerciseAsync(true);

    [BitcoinBlake2bLedgerIntegrationFact]
    public Task HeaderV2_AcceptedProofSurvivesTerminalVarDiffPublicationFailure() => ExerciseAsync(true, true);

    [BitcoinBlake2bLedgerIntegrationFact]
    public Task HeaderV2_ZeroIntervalVarDiffPreservesAcceptedProofAndConnection() => ExerciseAsync(true, zeroAverage: true);

    [BitcoinBlake2bLedgerIntegrationFact]
    public Task HeaderV2_ZeroIntervalVarDiffHonorsMaxDeltaAfterAcceptedProof() => ExerciseAsync(true, zeroAverage: true, limitDelta: true);

    [BitcoinBlake2bLedgerIntegrationFact]
    public Task HeaderV2_ForwardWallCorrectionPreservesMonotonicVarDiffAndAcceptedCredit() =>
        ExerciseAsync(true, wallStep: 3600);

    [BitcoinBlake2bLedgerIntegrationFact]
    public Task HeaderV2_BackwardWallCorrectionPreservesMonotonicVarDiffAndAcceptedCredit() =>
        ExerciseAsync(true, wallStep: -3600);

    private async Task ExerciseAsync(bool requirePostgres, bool failPublication = false, bool zeroAverage = false,
        bool limitDelta = false, int wallStep = 0)
    {
        await using var ledger = requirePostgres ? await BitcoinBlake2bLedgerProbe.CreateAsync() : null;
        await using var node = await BitcoinPayoutHandlerRegtestTests.BitcoinCoreRegtestNode.StartAsync(
            true, Environment.GetEnvironmentVariable(BitcoinBlake2bIntegrationFactAttribute.BinaryEnvironmentVariable),
            new[] { "-testactivationheight=blake2b@20", "-blake2b_headline=Miningcore BLAKE2b regtest" }, 19);
        BitcoinBlake2bJobManager.ValidateDaemonIdentity(
            (JObject) await node.RootRpcAsync("getnetworkinfo"), "regtest");
        var coin = Assert.IsType<BitcoinBlake2bTemplate>(ModuleInitializer.CoinTemplates["bitcoin-blake2b"]);
        var destination = BitcoinAddress.Create(await node.GetNewAddressAsync(), Network.RegTest);
        var recipient = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.RegTest);
        var clock = Substitute.For<IMasterClock>();
        clock.Now.Returns(DateTime.UtcNow);
        var pool = new PoolConfig
        {
            Id = "blake2b-regtest", Coin = "bitcoin-blake2b", Template = coin,
            Address = destination.ToString(),
            Extra = new Dictionary<string, object> { ["allowPeerlessRegtest"] = true },
            Banning = new PoolShareBasedBanningConfig { Enabled = false, CheckThreshold = 10 },
            RewardRecipients = new[] { new RewardRecipient { Address = recipient.ToString(), Percentage = 2 } },
        };
        var schemes = new[] { PayoutScheme.SOLO, PayoutScheme.PPS, PayoutScheme.PROP, PayoutScheme.PPLNS };
        var acceptedBlocks = new List<Miningcore.Persistence.Model.Block>();
        var acceptedShares = new List<Share>();
        for(var index = 0; index < schemes.Length; index++)
        {
            var height = 20 + index;
            pool.Id = "blake2b-regtest-" + schemes[index].ToString().ToLowerInvariant();
            pool.Daemons = new[] { node.WalletEndpoint };
            pool.PaymentProcessing = new PoolPaymentProcessingConfig { Enabled = true, PayoutScheme = schemes[index] };
            var recorder = Substitute.For<IBlockCandidateRecorder>();
            var bus = Substitute.For<IMessageBus>();
            Share published = null;
            bus.When(x => x.SendMessage(Arg.Any<Share>(), Arg.Any<string>())).Do(call =>
            {
                published = call.Arg<Share>();
                Assert.Single(ShareAccounting.ValidateAndFlatten(published,
                    new Dictionary<string, PoolConfig> { [pool.Id] = pool }));
            });
            var manager = new SubmissionManager(container, clock, bus, recorder);
            manager.Configure(pool, new ClusterConfig());
            using var managerStop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await manager.StartAsync(managerStop.Token);
            var template = (await node.RootRpcAsync("getblocktemplate",
                new JObject { ["rules"] = new JArray("segwit", "blake2b") })).ToObject<BlockTemplate>();
            Assert.Equal((uint) height, template.Height);
            Assert.Contains("!blake2b", template.Rules);
            var job = await manager.FetchJobAsync(managerStop.Token);
            var budgetTime = new ManualTimeProvider();
            await using var wire = new BitcoinBlake2bWireSession(container, clock, pool, manager, bus,
                budgetTimeProvider: budgetTime);
            var difficultyRequests = 0;
            async Task<JObject> RequestDifficultyAsync(string method, params object[] parameters)
            {
                difficultyRequests++;
                return await wire.RequestAsync(method, parameters);
            }
            var subscribe = await wire.RequestAsync("mining.subscribe", "Miningcore-header-v2-test");
            Assert.Equal(8, subscribe["result"][2].Value<int>());
            Assert.Equal(8, subscribe["result"][1].Value<string>().Length);
            Assert.Equal("mining.set_difficulty", (await wire.ReadAsync())["method"].Value<string>());
            var notification = await wire.ReadAsync();
            Assert.Equal("mining.notify", notification["method"].Value<string>());
            var wireJob = (JArray) notification["params"];
            var notify = wireJob.ToObject<object[]>();
            notify[4] = wireJob[4].ToObject<string[]>();
            var worker = wire.Connection;
            var authorize = await RequestDifficultyAsync("mining.authorize", destination + ".test", "d=0.000000002");
            Assert.True(authorize["result"].Value<bool>());
            Assert.Equal("mining.set_difficulty", (await wire.ReadAsync())["method"].Value<string>());
            var authorizedJob = await wire.ReadAsync();
            Assert.Equal("mining.notify", authorizedJob["method"].Value<string>());
            Assert.Equal(BitcoinBlake2bHeader.EncodeCompactTarget(BitcoinBlake2bHeader.TargetForDifficulty(2e-9))
                .ToString("x8"), authorizedJob["params"][6].Value<string>());
            // A FIFO response fence detects an extra notify from authorize;
            // RequestAsync intentionally discards intervening notifications.
            await wire.SendRequestAsync("mining.configure", new[] { "version-rolling" },
                new Dictionary<string, object> { ["version-rolling.mask"] = "1fffe000" });
            Assert.Null((await wire.ReadAsync())["method"]);
            Assert.Throws<ArgumentOutOfRangeException>(() => worker.ContextAs<BitcoinWorkerContext>().SetDifficulty(0));
            worker.ContextAs<BitcoinWorkerContext>().SetDifficulty(2e-9);
            var configure = await wire.RequestAsync("mining.configure", new[] { "version-rolling" },
                new Dictionary<string, object> { ["version-rolling.mask"] = "1fffe000" });
            Assert.False(configure["result"]["version-rolling"].Value<bool>());
            Assert.Null(worker.ContextAs<BitcoinWorkerContext>().VersionRollingMask);
            var minimum = await RequestDifficultyAsync("mining.configure", new[] { "minimum-difficulty" },
                new Dictionary<string, object> { ["minimum-difficulty.value"] = 3e-9 });
            Assert.True(minimum["result"]["minimum-difficulty"].Value<bool>());
            var difficultyMessage = await wire.ReadAsync();
            Assert.Equal("mining.set_difficulty", difficultyMessage["method"].Value<string>());
            Assert.Equal(3e-9, difficultyMessage["params"][0].Value<double>());
            var configuredJob = await wire.ReadAsync();
            Assert.Equal("mining.notify", configuredJob["method"].Value<string>());
            Assert.Equal(BitcoinBlake2bHeader.EncodeCompactTarget(BitcoinBlake2bHeader.TargetForDifficulty(3e-9))
                .ToString("x8"), configuredJob["params"][6].Value<string>());
            Assert.NotEqual(notify[0], configuredJob["params"][0].Value<string>());
            // Exhaust the shared request budget against live daemon-issued work.
            // Account explicitly for setup's authorize/configure requests and
            // derive the remaining allowance from the policy capacity.
            Assert.InRange(difficultyRequests, 1, DifficultyRequestBudget.Capacity);
            var lastRequestedDifficulty = worker.Context.Difficulty;
            while(difficultyRequests < DifficultyRequestBudget.Capacity)
            {
                var requested = (difficultyRequests + 2) / 1e9;
                Assert.True((await RequestDifficultyAsync("mining.suggest_difficulty", requested))["result"].Value<bool>());
                Assert.Equal(requested, (await wire.ReadAsync())["params"][0].Value<double>());
                Assert.Equal(BitcoinBlake2bHeader.EncodeCompactTarget(BitcoinBlake2bHeader.TargetForDifficulty(requested))
                    .ToString("x8"), (await wire.ReadAsync())["params"][6].Value<string>());
                lastRequestedDifficulty = requested;
            }
            await wire.SendRequestAsync("mining.configure", new[] { "minimum-difficulty" },
                new Dictionary<string, object> { ["minimum-difficulty.value"] = 100e-9 });
            Assert.Equal(JTokenType.String, (await wire.ReadAsync())["result"]["minimum-difficulty"].Type);
            Assert.Equal(lastRequestedDifficulty, worker.Context.Difficulty);
            await wire.SendRequestAsync("mining.authorize", destination + ".test", "d=0.000000100");
            var refusedAuthorization = await wire.ReadAsync();
            Assert.Equal((int) StratumError.Other, refusedAuthorization["error"]["code"].Value<int>());
            Assert.False(refusedAuthorization["result"].Value<bool>());
            Assert.True(worker.Context.IsAuthorized);
            Assert.Equal(lastRequestedDifficulty, worker.Context.Difficulty);
            await wire.SendRequestAsync("mining.authorize", destination + ".test", "ordinary-password");
            Assert.True((await wire.ReadAsync())["result"].Value<bool>());
            await wire.SendRequestAsync("mining.configure", new[] { "version-rolling" }, new Dictionary<string, object>());
            Assert.Null((await wire.ReadAsync())["method"]); // refusal issued no hidden work
            var rejected = await wire.RequestAsync("mining.submit", destination + ".test",
                notify[0], "0000000000000000", notify[7], 1000000000000000L);
            Assert.NotNull(rejected["error"]);
            Assert.Null(published);
            Assert.Equal(1, worker.ContextAs<BitcoinWorkerContext>().Stats.InvalidShares);

            // Only explicit renegotiation can lower the retained device minimum.
            // Spend exactly one refilled token, leaving the later exhaustion
            // assertions intact before exercising server-driven VarDiff.
            // Automatic-retarget cases start below the actual daemon target.
            // Otherwise an oversized configured floor prevents any retarget,
            // which is the intended network-ceiling policy, not publication failure.
            var proofFloor = failPublication || zeroAverage || wallStep != 0
                ? job.Difficulty * pool.Template.As<BitcoinTemplate>().ShareMultiplier * 0.75 : 1e-9;
            pool.Ports[worker.LocalEndpoint.Port].Difficulty = proofFloor;
            budgetTime.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            await wire.SendRequestAsync("mining.configure", new[] { "minimum-difficulty" },
                new Dictionary<string, object> { ["minimum-difficulty.value"] = proofFloor });
            Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
            Assert.Equal(proofFloor, (await wire.ReadAsync())["params"][0].Value<double>());
            var proofJob = (JArray) (await wire.ReadAsync())["params"];
            notify = proofJob.ToObject<object[]>();
            notify[4] = proofJob[4].ToObject<string[]>();

            // VarDiff changes must update both the numeric notification and
            // the immutable compact target in notify, in that order.
            worker.ContextAs<BitcoinWorkerContext>().EnqueueNewDifficulty(2e-9);
            await wire.AnnounceJobAsync(job.GetJobParams(false));
            Assert.Equal(2e-9, (await wire.ReadAsync())["params"][0].Value<double>());
            var harderJob = (await wire.ReadAsync())["params"];
            Assert.NotEqual(notify[0], harderJob[0].Value<string>());
            Assert.Equal(BitcoinBlake2bHeader.EncodeCompactTarget(
                BitcoinBlake2bHeader.TargetForDifficulty(2e-9)).ToString("x8"), harderJob[6].Value<string>());
            worker.ContextAs<BitcoinWorkerContext>().EnqueueNewDifficulty(proofFloor);
            await wire.AnnounceJobAsync(job.GetJobParams(false));
            Assert.Equal(proofFloor, (await wire.ReadAsync())["params"][0].Value<double>());
            Assert.Equal(notify[0], (await wire.ReadAsync())["params"][0].Value<string>());
            Assert.Equal(78, Assert.IsType<string>(notify[2]).Length);
            Assert.Empty(Assert.IsType<string[]>(notify[4]));
            // Establish exhaustion immediately before the real wire proof loop,
            // after all server-driven updates. The injected clock cannot refill.
            await wire.SendRequestAsync("mining.suggest_difficulty", 100e-9);
            var beforeProof = await wire.ReadAsync();
            Assert.Equal((int) StratumError.Other, beforeProof["error"]["code"].Value<int>());
            Assert.False(beforeProof["result"].Value<bool>());
            var time = Assert.IsType<string>(notify[7]);
            Share candidate = null;
            var nonceBytes = new byte[8];
            for(ulong nonce = 0; nonce < 100000; nonce++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(nonceBytes, nonce);
                // Independent Sia-style miner construction from the wire job,
                // not the pool's header builder: BLAKE2b(0 || coinb1 || EN1 || EN2),
                // then BLAKE2b(hidden-prev || nonce || time || root). Mirrors
                // the pinned CONVOY profile-0 miner work contract.
                var coinbaseInput = new byte[] { 0 }.Concat(((string) notify[2]).HexToByteArray())
                    .Concat(worker.ContextAs<BitcoinWorkerContext>().ExtraNonce1.HexToByteArray())
                    .Concat(new byte[8]).ToArray();
                var hasher = new Blake2b();
                var workRoot = new byte[32];
                hasher.Digest(coinbaseInput, workRoot);
                var asicInput = ((string) notify[1]).HexToByteArray().Concat(nonceBytes)
                    .Concat(time.HexToByteArray()).Concat(workRoot).ToArray();
                var proof = new byte[32];
                hasher.Digest(asicInput, proof);
                if(BitcoinBlake2bHeader.HashValue(proof) > BitcoinBlake2bHeader.DecodeCompactTarget(
                    BitcoinBlake2bHeader.ParseCompactBits((string) notify[6])))
                    continue;
                if((failPublication || zeroAverage || wallStep != 0) && BitcoinBlake2bHeader.HashValue(proof) >
                   BitcoinBlake2bHeader.DecodeCompactTarget(BitcoinBlake2bHeader.ParseCompactBits(template.Bits)))
                    continue;
                try
                {
                    if(failPublication)
                    {
                        using var logs = new NLog.LogFactory();
                        var target = new NLog.Targets.MemoryTarget { Layout = "${message}|${exception:format=tostring}" };
                        var logging = new NLog.Config.LoggingConfiguration();
                        logging.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal, target);
                        logs.Configuration = logging;
                        wire.SetLogger(logs.GetLogger("accepted-proof-publication"));
                        var context = worker.ContextAs<BitcoinWorkerContext>();
                        var options = new VarDiffConfig { MinDiff = proofFloor, MaxDiff = 4e-9,
                            TargetTime = 10, RetargetTime = 1, VariancePercent = 0 };
                        pool.Ports[worker.LocalEndpoint.Port].VarDiff = options;
                        context.VarDiff = new VarDiffContext(new ManualTimeProvider()) { Config = options,
                            LastShareTimestamp = -System.TimeSpan.TicksPerSecond, LastRetargetTimestamp = -10 * System.TimeSpan.TicksPerSecond };
                        // The proof is real and accounting completes first; remove
                        // current work only when the subsequent VarDiff publishes.
                        wire.BeforeCreateJob = () => manager.ClearCurrentJob();
                        var valid = context.Stats.ValidShares;
                        var invalid = context.Stats.InvalidShares;
                        var responses = worker.ResponseSequence;
                        bus.ClearReceivedCalls();
                        await wire.SendDisconnectingBatchAsync(JsonConvert.SerializeObject(new { id = 100,
                            method = "mining.submit", @params = new object[] { destination + ".test",
                                notify[0], "0000000000000000", time, nonceBytes.ToHexString() } }) +
                            "\n{\"id\":101,\"method\":\"mining.extranonce.subscribe\",\"params\":[]}");
                        var messages = await wire.ReadUntilDisconnectedAsync();
                        Assert.Equal(1, worker.ResponseSequence - responses);
                        Assert.DoesNotContain(messages, x => x["id"]?.Value<int?>() == 101);
                        Assert.DoesNotContain(messages, x => x["error"]?.Type is not (null or JTokenType.Null));
                        Assert.DoesNotContain(messages, x => x["method"]?.Value<string>() == "mining.notify");
                        Assert.Equal(valid + 1, context.Stats.ValidShares);
                        Assert.Equal(invalid, context.Stats.InvalidShares);
                        Assert.Empty(context.validJobs);
                        var diagnostic = Assert.Single(target.Logs.Where(x => x.Contains("AssignmentPublicationFailure")));
                        Assert.EndsWith("|", diagnostic); // No exception attached to the NLog event.
                        var cause = JObject.Parse(diagnostic[diagnostic.IndexOf('{')..^1]);
                        Assert.Equal("job-not-found", cause["failure"].Value<string>());
                        Assert.Equal((int) StratumError.JobNotFound, cause["code"].Value<int>());
                        bus.Received(1).SendMessage(Arg.Any<Share>(), Arg.Any<string>());
                        bus.Received(1).SendMessage(Arg.Is<TelemetryEvent>(x =>
                            x.Category == TelemetryCategory.StratumAdmission && x.Info == "publication-failure"), Arg.Any<string>());
                    }
                    else
                    {
                        var context = worker.ContextAs<BitcoinWorkerContext>();
                        var valid = context.Stats.ValidShares;
                        var invalid = context.Stats.InvalidShares;
                        var wallBeforeSubmit = clock.Now;
                        VarDiffConfig options = null;
                        if(zeroAverage || wallStep != 0)
                        {
                            options = new VarDiffConfig { MinDiff = proofFloor, MaxDiff = null,
                                MaxDelta = limitDelta ? proofFloor / 10 : null, TargetTime = 10, RetargetTime = 1, VariancePercent = 1 };
                            pool.Ports[worker.LocalEndpoint.Port].VarDiff = options;
                            context.VarDiff = new VarDiffContext(new ManualTimeProvider()) { Config = options,
                                LastShareTimestamp = wallStep == 0 ? 0 : -5 * TimeSpan.TicksPerSecond,
                                LastRetargetTimestamp = -10 * System.TimeSpan.TicksPerSecond, TimeBuffer = new CircularBuffer<double>(10) };
                            if(zeroAverage)
                                for(var i = 0; i < 10; i++)
                                    context.VarDiff.TimeBuffer.PushBack(0);
                            // The provider's counter stays frozen; only UTC changes.
                            clock.Now.Returns(clock.Now.AddSeconds(wallStep));
                            bus.ClearReceivedCalls();
                        }
                        var response = await wire.RequestAsync("mining.submit", destination + ".test",
                            notify[0], "0000000000000000", time, nonceBytes.ToHexString());
                        Assert.True(response["result"]?.Value<bool>() == true, response.ToString());
                        if(zeroAverage || wallStep != 0)
                        {
                            var expected = limitDelta ? proofFloor * 1.1 :
                                job.Difficulty * pool.Template.As<BitcoinTemplate>().ShareMultiplier;
                            var update = await wire.ReadAsync();
                            Assert.Equal("mining.set_difficulty", update["method"].Value<string>());
                            Assert.InRange(context.Difficulty / expected, 0.99999999999999, 1.00000000000001);
                            Assert.Equal(context.Difficulty, update["params"][0].Value<double>());
                            var work = await wire.ReadAsync();
                            Assert.Equal("mining.notify", work["method"].Value<string>());
                            Assert.Equal(BitcoinBlake2bDifficulty.Create(context.Difficulty).Bits.ToString("x8"), work["params"][6].Value<string>());
                            Assert.True(worker.IsAlive);
                            Assert.Equal(valid + 1, context.Stats.ValidShares);
                            Assert.Equal(invalid, context.Stats.InvalidShares);
                            Assert.Null(options.MaxDiff); // Effective ceiling does not rewrite config.
                            Assert.Equal(clock.Now, context.VarDiff.LastUpdate);
                            bus.Received(1).SendMessage(Arg.Any<Share>(), Arg.Any<string>());
                            bus.DidNotReceive().SendMessage(Arg.Is<TelemetryEvent>(x =>
                                x.Category == TelemetryCategory.StratumAdmission && x.Info == "publication-failure"), Arg.Any<string>());
                        }
                        clock.Now.Returns(wallBeforeSubmit);
                    }
                    candidate = Assert.IsType<Share>(published);
                    if(candidate.IsBlockCandidate)
                        Assert.Equal(proof.ToHexString(), candidate.BlockHash);
                    if(candidate.IsBlockCandidate)
                        break;
                }
                catch(StratumException ex) when(ex.Code == StratumError.LowDifficultyShare) { }
            }
            Assert.True(candidate?.IsBlockCandidate);
            Assert.Equal(Math.Min(proofFloor, candidate.NetworkDifficulty * pool.Template.As<BitcoinTemplate>().ShareMultiplier) /
                pool.Template.As<BitcoinTemplate>().ShareMultiplier, candidate.Difficulty);
            // The valid mining.submit above traversed the wire dispatcher with
            // an exhausted bucket. No time elapsed on its injected monotonic
            // clock: prove it remains exhausted even after accepting the proof.
            if(!failPublication)
            {
                await wire.SendRequestAsync("mining.suggest_difficulty", 100e-9);
                var stillRefused = await wire.ReadAsync();
                Assert.Equal((int) StratumError.Other, stillRefused["error"]["code"].Value<int>());
                Assert.False(stillRefused["result"].Value<bool>());
                await wire.SendRequestAsync("mining.configure", new[] { "version-rolling" }, new Dictionary<string, object>());
                Assert.Null((await wire.ReadAsync())["method"]);
            }
            if(schemes[index] == PayoutScheme.PPS)
            {
                Assert.True(candidate.BlockRecordEmitted);
                Assert.NotNull(candidate.PpsCalculatedAmount);
                Assert.NotNull(ShareAccounting.CreatePpsCredit(pool, candidate));
                if(ledger != null)
                    await ledger.AssertPpsPersistenceAsync(candidate, pool);
                await recorder.Received(1).PersistBlockCandidateAsync(Arg.Is<Share>(x =>
                    x.BlockOnly && x.PpsCalculatedAmount == null && x.RewardBasisSatoshis == 0));
            }
            else
                Assert.Null(candidate.PpsCalculatedAmount);
            Assert.Equal(candidate.BlockHash, (await node.RootRpcAsync("getbestblockhash")).Value<string>());
            var accepted = (JObject) await node.RootRpcAsync("getblock", candidate.BlockHash, 2);
            var coinbase = accepted["tx"][0];
            var outputs = coinbase["vout"].ToArray();
            // This isolated family uses conventional wallet settlement, not
            // Bitcoin direct SOLO. Fees are allocated by accounting, so the
            // complete coinbase value must first belong to the pool wallet.
            Assert.Contains(outputs, x => x["scriptPubKey"]?["hex"]?.Value<string>() == destination.ScriptPubKey.ToHex() &&
                x["value"].Value<decimal>() == template.CoinbaseValue / 100000000m);
            Assert.DoesNotContain(outputs, x => x["scriptPubKey"]?["hex"]?.Value<string>() == recipient.ScriptPubKey.ToHex());
            acceptedBlocks.Add(new Miningcore.Persistence.Model.Block
            {
                PoolId = pool.Id, BlockHeight = (ulong) height, Hash = candidate.BlockHash,
                Miner = candidate.Miner,
                TransactionConfirmationData = candidate.TransactionConfirmationData,
                // Keep the block/share accounting boundary at the proof's UTC
                // acceptance time even after the fixture restores its wall clock.
                Status = Miningcore.Persistence.Model.BlockStatus.Pending, Created = candidate.Created,
            });
            acceptedShares.Add(candidate);
            var blockHex = (await node.RootRpcAsync("getblock", candidate.BlockHash, 0)).Value<string>();
            Assert.Equal("duplicate", (await node.RootRpcAsync("submitblock", blockHex)).Value<string>());
        }

        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var tx = Substitute.For<IDbTransaction>();
        cf.OpenConnectionAsync().Returns(con);
        con.BeginTransaction(Arg.Any<IsolationLevel>()).Returns(tx);
        var balances = Substitute.For<IBalanceRepository>();
        var payments = Substitute.For<IPaymentRepository>();
        payments.TryBeginPaymentBatchAsync(Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>()).Returns(true);
        var handler = new BitcoinBlake2bPayoutHandler(container, cf, AutoMapperFactory.CreateMapper(),
            Substitute.For<IShareRepository>(), Substitute.For<Miningcore.Persistence.Repositories.IBlockRepository>(), balances,
            payments, clock, Substitute.For<IMessageBus>(), new ActiveBlockGracePeriodTracker(), new BitcoinBlake2bPayoutContractTracker());
        pool.Address = destination.ToString();
        await handler.ConfigureAsync(new ClusterConfig(), pool, CancellationToken.None);
        var miningPool = Substitute.For<IMiningPool>();
        miningPool.Config.Returns(pool);
        var immature = await handler.ClassifyBlocksAsync(miningPool, acceptedBlocks.ToArray(), CancellationToken.None);
        Assert.Equal(4, immature.Length);
        Assert.All(immature, block => Assert.Equal(Miningcore.Persistence.Model.BlockStatus.Pending, block.Status));
        await node.GenerateAsync(101, CancellationToken.None);
        var matured = await handler.ClassifyBlocksAsync(miningPool, acceptedBlocks.ToArray(), CancellationToken.None);
        Assert.Equal(4, matured.Length);
        foreach(var block in matured)
        {
            var index = (int) block.BlockHeight - 20;
            pool.Id = block.PoolId;
            pool.PaymentProcessing.PayoutScheme = schemes[index];
            Assert.Equal(Miningcore.Persistence.Model.BlockStatus.Confirmed, block.Status);
            Assert.Equal(50m, block.Reward);
            Assert.Equal(49m, await handler.UpdateBlockRewardBalancesAsync(con, tx, miningPool, block, CancellationToken.None));
            if(ledger != null)
                await ledger.AssertSchemeSettlementAsync(acceptedShares[index], pool, block, handler,
                    failPublication || zeroAverage || wallStep != 0 ? 0.75 : 1);
        }
        await balances.Received(4).AddAmountAsync(con, tx, Arg.Any<string>(), recipient.ToString(), 1m, Arg.Any<string>());

        await handler.PayoutAsync(miningPool, new[]
        {
            new Miningcore.Persistence.Model.Balance { PoolId = pool.Id, Address = recipient.ToString(), Amount = 1m },
        }, CancellationToken.None);
        var paymentCall = Assert.Single(payments.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IPaymentRepository.TryBeginPaymentBatchAsync)));
        var transactionId = Assert.IsType<string>(paymentCall.GetArguments()[3]);
        Assert.NotNull(await node.RootRpcAsync("getmempoolentry", transactionId));
        await node.GenerateAsync(1, CancellationToken.None);
        Assert.True((await node.WalletRpcAsync("gettransaction", transactionId))["confirmations"].Value<int>() > 0);
    }

    private sealed class SubmissionManager : BitcoinBlake2bJobManager
    {
        internal void ClearCurrentJob() => currentJob = null;
        internal SubmissionManager(IComponentContext ctx, IMasterClock clock,
            IMessageBus bus, IBlockCandidateRecorder recorder) :
            base(ctx, clock, bus, new BitcoinBlake2bExtraNonceProvider(), recorder) { }

        // Deterministic test clocking replaces only the background trigger.
        // Startup RPCs, activation validation and job construction are real.
        protected override void SetupJobUpdates(CancellationToken ct) { }
        internal async Task<BitcoinBlake2bJob> FetchJobAsync(CancellationToken ct)
        {
            await UpdateJob(ct, true);
            return Assert.IsType<BitcoinBlake2bJob>(GetJobForStratum());
        }
    }
}
