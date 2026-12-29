using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Http;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.JsonRpc;
using Miningcore.Time;
using Miningcore.Tests.Rpc;
using Newtonsoft.Json.Linq;
using NBitcoin;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

internal sealed class BitcoinCashIntegrationFactAttribute : FactAttribute
{
    internal const string Variable = "MININGCORE_TEST_BCHN";

    public BitcoinCashIntegrationFactAttribute()
    {
        if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to the pinned BCHN regtest binary";
    }
}

public partial class BitcoinDirectSoloRegtestTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CashDirect_QuarantineLogsActionableGuidanceEvenWhenNotificationFails(bool replay)
    {
        using var logs = new RpcDiagnosticTests.CapturedLogs(NLog.LogLevel.Error);
        var bus = Substitute.For<IMessageBus>();
        bus.When(x => x.SendMessage(Arg.Any<AdminNotification>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("private notification detail"));

        BitcoinCashDirect.NotifyQuarantine(logs.Logger, bus, "cash", 12345678901L, replay);

        var guidance = Assert.Single(logs.Messages, line => line.Contains("Pool cash, block ID 12345678901:"));
        Assert.Contains("independent BCHN node", guidance);
        Assert.Contains("Do not send a replacement wallet payment", guidance);
        Assert.DoesNotContain(logs.Messages, line => line.Contains("private"));
        bus.Received(1).SendMessage(Arg.Is<AdminNotification>(n =>
            n.Importance == AdminNotificationImportance.FinancialOrSecurity && n.PoolId == "cash" &&
            n.Message == guidance && n.Subject == (replay ? "BCH direct replay quarantined" :
                "BCH direct settlement requires reconciliation")), Arg.Any<string>());
    }

    [Fact]
    public async Task CashDirect_RpcExpiryAlertsOncePerPoolUntilVerifiedRecovery()
    {
        const string address = "bitcoincash:qpm2qsznhks23z7629mms6s4cwef74vcwvy22gdx6a";
        var script = BitcoinCashDirect.Destination(address, Network.Main).ScriptPubKey.ToHex();
        var pool = new PoolConfig { Id = "cash", Address = address };
        var bus = Substitute.For<IMessageBus>();
        using var logs = new RpcDiagnosticTests.CapturedLogs(NLog.LogLevel.Warn);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var code = -100;
        await using var server = await RpcDiagnosticTests.Server.Start(async context =>
        {
            using var reader = new System.IO.StreamReader(context.Request.Body);
            var requests = JArray.Parse(await reader.ReadToEndAsync(deadline.Token));
            var error = Volatile.Read(ref code);
            var replies = new JArray(requests.Select(request => new JObject
            {
                ["id"] = request["id"],
                ["error"] = error == 0 ? null : new JObject { ["code"] = error, ["message"] = "private daemon detail" },
                ["result"] = error != 0 ? null : request.Value<string>("method") switch
                {
                    "getnetworkinfo" => new JObject { ["subversion"] = "/Bitcoin Cash Node:29.2.0/" },
                    "getblockchaininfo" => new JObject { ["chain"] = "main" },
                    "getblockhash" => new JValue(BitcoinCashDirect.ForkHash),
                    "validateaddress" => new JObject { ["isvalid"] = true, ["scriptPubKey"] = script },
                    "getmininginfo" => new JObject { ["miningblocksizelimit"] = 3_900_000 },
                    _ => throw new InvalidOperationException(),
                },
            }));
            await context.Response.WriteAsync(replies.ToString(), deadline.Token);
        });
        var rpc = new RpcClient(server.Endpoint(), new Newtonsoft.Json.JsonSerializerSettings(), bus, pool.Id);
        var time = new ManualTimeProvider();
        Task Verify(PoolConfig config, bool mining = true) =>
            BitcoinCashDirect.VerifyNodeAsync(config, rpc, logs.Logger, bus, deadline.Token, mining, time);
        Task Disabled(PoolConfig config, bool mining = true) =>
            Assert.ThrowsAsync<BitcoinCashDirect.RpcDisabledException>(() => Verify(config, mining));

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Disabled(pool, i % 2 == 0)));
        Volatile.Write(ref code, -28);
        await Assert.ThrowsAsync<TimeoutException>(() => Verify(pool));
        Volatile.Write(ref code, -100);
        const string reminder = "Pool cash: BCHN RPC still disabled (-100)";
        int Reminders() => logs.Messages.Count(line => line.Contains(reminder));
        time.MoveWallClock(TimeSpan.FromDays(2));
        time.AdvanceMonotonic(TimeSpan.FromHours(1) - TimeSpan.FromTicks(1));
        await Disabled(pool);
        Assert.Equal(0, Reminders());
        time.AdvanceMonotonic(TimeSpan.FromTicks(1));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Disabled(pool, i % 2 == 0)));
        Assert.Equal(1, Reminders());
        time.AdvanceMonotonic(TimeSpan.FromHours(3));
        await Disabled(pool, false);
        await Disabled(pool);
        Assert.Equal(2, Reminders());
        bus.Received(1).SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == pool.Id &&
            n.Importance == AdminNotificationImportance.FinancialOrSecurity && n.Message.Contains("-100") &&
            !n.Message.Contains("private daemon detail")), Arg.Any<string>());
        await Disabled(new PoolConfig { Id = "other", Address = address });
        time.AdvanceMonotonic(TimeSpan.FromMinutes(59));
        Volatile.Write(ref code, 0);
        await Verify(pool);
        Volatile.Write(ref code, -100);
        bus.When(x => x.SendMessage(Arg.Any<AdminNotification>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("private notification detail"));
        await Disabled(pool, false);
        time.AdvanceMonotonic(TimeSpan.FromMinutes(1));
        await Disabled(pool);
        Assert.Equal(2, Reminders());
        time.AdvanceMonotonic(TimeSpan.FromMinutes(59));
        await Disabled(pool);
        Assert.Equal(3, Reminders());
        bus.Received(3).SendMessage(Arg.Any<AdminNotification>(), Arg.Any<string>());
        Assert.Equal(3, logs.Messages.Count(line => line.Contains("BCHN RPC expired or disabled")));
        Assert.Contains(logs.Messages, line => line.Contains("BitcoinCashDirect.NotifyRpcDisabled"));
        Assert.DoesNotContain(logs.Messages, line => line.Contains("private "));
    }

    [Theory]
    [InlineData("pruned")]
    [InlineData("unknown")]
    [InlineData("disconnect")]
    [InlineData("bad-id")]
    [InlineData("transaction-missing")]
    [InlineData("after-replay")]
    [InlineData("reorg")]
    [InlineData("wrong-block")]
    [InlineData("wrong-transaction")]
    [InlineData("oversized")]
    public async Task CashDirect_IncompleteSettlementWarnsWithoutInventingAMiss(string fault)
    {
        var hash = new string('a', 64);
        var id = new string('b', 64);
        var block = new Miningcore.Persistence.Model.Block
        {
            PoolId = "cash", Hash = hash, TransactionConfirmationData = id, Status = BlockStatus.Pending,
            DirectSubmissionState = fault == "unknown" ? BitcoinDirectSubmission.ObservedActive :
                BitcoinDirectSubmission.SubmittedUncertain,
            DirectSubmissionAttempts = 1, DirectSubmissionDefinitiveMisses = 0, Created = DateTime.UtcNow,
        };
        using var logs = new RpcDiagnosticTests.CapturedLogs(NLog.LogLevel.Warn);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var server = await RpcDiagnosticTests.Server.Start(async context =>
        {
            using var reader = new System.IO.StreamReader(context.Request.Body);
            var request = JObject.Parse(await reader.ReadToEndAsync(deadline.Token));
            var method = request.Value<string>("method");
            calls.Enqueue(method + ":" + request["params"].ToString(Newtonsoft.Json.Formatting.None));
            if(fault == "disconnect")
            {
                context.Abort();
                return;
            }
            var first = method == "getblock";
            var code = fault switch
            {
                "pruned" => -1,
                "unknown" => -5,
                "after-replay" when calls.Count == 1 => -5,
                "after-replay" or "transaction-missing" when !first => -5,
                _ => 0,
            };
            var reply = new JObject
            {
                ["id"] = request["id"],
                ["error"] = code == 0 ? null : new JObject { ["code"] = code, ["message"] = "private node detail" },
                ["result"] = code != 0 ? null : first ? new JObject
                {
                    ["hash"] = hash, ["confirmations"] = 5, ["height"] = 1,
                    ["tx"] = new JArray(fault == "bad-id" ? "private invalid ID" : id, hash),
                } : new JObject
                {
                    ["txid"] = fault == "wrong-transaction" ? hash : id,
                    ["blockhash"] = fault == "wrong-block" ? id : hash,
                    ["in_active_chain"] = fault != "reorg",
                    ["confirmations"] = 5,
                    ["hex"] = fault == "oversized" ? new string('f', 300_000) : "",
                },
            };
            await context.Response.WriteAsync(reply.ToString(), deadline.Token);
        });
        var rpc = new RpcClient(server.Endpoint(), new Newtonsoft.Json.JsonSerializerSettings(),
            Substitute.For<IMessageBus>(), block.PoolId);
        var sends = 0;
        var (changed, depth) = await BitcoinPayoutHandler.ResolveCashFromNodeAsync(block, rpc, logs.Logger,
            () => { sends++; return Task.FromResult(new RpcResponse<JToken>(new JValue("rejected"))); },
            DateTime.UtcNow, deadline.Token);
        var replay = fault == "after-replay";
        Assert.Equal(replay, changed);
        Assert.Null(depth);
        Assert.Equal(replay ? 1 : 0, sends);
        Assert.Equal(1 + sends, block.DirectSubmissionAttempts);
        Assert.Equal(0, block.DirectSubmissionDefinitiveMisses);
        Assert.Equal(BlockStatus.Pending, block.Status);
        var getBlock = $"getblock:[\"{hash}\",1]";
        var expected = Enumerable.Repeat(getBlock, 1 + sends).ToList();
        if(fault is not ("unknown" or "pruned" or "disconnect" or "bad-id"))
            expected.Add($"getrawtransaction:[\"{id}\",true,\"{hash}\"]");
        Assert.Equal(expected, calls.ToArray());
        var warning = Assert.Single(logs.Messages, x => x.Contains("BitcoinPayoutHandler.ResolveCashAsync"));
        Assert.Contains("Unavailable", warning);
        Assert.Contains("cash", warning);
        if(fault == "oversized")
            Assert.Contains("\"code\":-500", warning);
        Assert.DoesNotContain(logs.Messages, line => line.Contains("private"));
    }

    [Fact]
    public async Task CashDirect_ReplayRequiresPinnedMissingBodyErrorAndStopsAtManualHold()
    {
        var now = DateTime.UtcNow;
        var block = new Miningcore.Persistence.Model.Block
        {
            Status = BlockStatus.Pending, DirectSubmissionState = BitcoinDirectSubmission.SubmittedUncertain,
            DirectSubmissionAttempts = 2, Created = now.AddMinutes(-30),
        };
        var sends = 0;
        Task<(bool Changed, int? ActiveDepth)> Resolve(string message) =>
            BitcoinPayoutHandler.ResolveCashAsync(block,
                () => Task.FromResult(new RpcResponse<JToken>(null, new JsonRpcError(-1, message, null))),
                _ => throw new InvalidOperationException("No block body"),
                () => { sends++; return Task.FromResult(new RpcResponse<JToken>(null)); }, now,
                NLog.LogManager.CreateNullLogger(), default);
        Assert.False((await Resolve("Block not found on disk (unexpected)")).Changed);
        Assert.Equal(0, sends);
        Assert.True((await Resolve("Block not found on disk")).Changed);
        Assert.Equal(BlockStatus.Pending, block.Status);
        Assert.Equal(3, block.DirectSubmissionAttempts);
        Assert.True((await Resolve("Block not found on disk")).Changed);
        Assert.Equal(BlockStatus.Quarantined, block.Status);
        Assert.Equal(BitcoinDirectSubmission.Quarantined, block.DirectSubmissionState);
        Assert.Equal(1, sends);
    }

    [Fact]
    public void CashDirect_HeaderVersionsRespectTheSelectedChain()
    {
        foreach(var (network, height, version) in new[]
        {
            (Network.Main, 227931UL, 2), (Network.Main, 363725UL, 3),
            (Network.Main, 388381UL, 4), (Network.RegTest, 1251UL, 3),
            (Network.RegTest, 1351UL, 4),
        })
        {
            BitcoinCashDirect.ValidateHeaderVersion(version - 1, height - 1, network);
            BitcoinCashDirect.ValidateHeaderVersion(version, height, network);
            Assert.Throws<System.IO.InvalidDataException>(() =>
                BitcoinCashDirect.ValidateHeaderVersion(version - 1, height, network));
        }
    }

    [Fact]
    public void CashDirect_RejectsContradictoryOrCoercedBlockDepth()
    {
        var row = new Miningcore.Persistence.Model.Block { Hash = new string('a', 64) };
        var reply = new JObject { ["hash"] = row.Hash, ["confirmations"] = 1 };
        Assert.Equal(1, BitcoinPayoutHandler.ReadCashConfirmationDepth(row, reply));
        reply["confirmations"] = -1;
        Assert.Equal(-1, BitcoinPayoutHandler.ReadCashConfirmationDepth(row, reply));
        foreach(var value in new JToken[] { "1", 1.5m, -2, (long) int.MaxValue + 1 })
        {
            reply["confirmations"] = value;
            Assert.Throws<System.IO.InvalidDataException>(() =>
                BitcoinPayoutHandler.ReadCashConfirmationDepth(row, reply));
        }
        reply["confirmations"] = 1;
        reply["hash"] = new string('b', 64);
        Assert.Throws<BitcoinDirectSettlementMismatchException>(() =>
            BitcoinPayoutHandler.ReadCashConfirmationDepth(row, reply));
        reply.Remove("hash");
        Assert.Throws<System.IO.InvalidDataException>(() =>
            BitcoinPayoutHandler.ReadCashConfirmationDepth(row, reply));
    }

    [BitcoinCashIntegrationFact]
    public async Task CashDirect_FeeBearingBlockAndReorg()
    {
        await using var node = await BitcoinPayoutHandlerRegtestTests.BitcoinCoreRegtestNode.StartAsync(
            true, Environment.GetEnvironmentVariable(BitcoinCashIntegrationFactAttribute.Variable), bitcoinCash: true);
        var poolAddress = await node.GetNewAddressAsync();
        var poolConfig = new PoolConfig
        {
            Id = "cash-lab",
            Coin = "bitcoin-cash",
            Address = poolAddress,
            Template = ModuleInitializer.CoinTemplates["bitcoin-cash"],
            Daemons = [node.WalletEndpoint],
            PaymentProcessing = new PoolPaymentProcessingConfig { Enabled = true, PayoutScheme = PayoutScheme.SOLO },
        };
        if(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MININGCORE_TEST_BITCOIND")))
        {
            await using var core = await BitcoinPayoutHandlerRegtestTests.BitcoinCoreRegtestNode.StartAsync(
                true, initialBlocks: 0);
            poolConfig.Daemons = [core.WalletEndpoint];
            var wrong = await CreateHandlerAsync(poolConfig, Substitute.For<IMasterClock>());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                wrong.ClassifyDirectCoinbaseBlockAsync(new Miningcore.Persistence.Model.Block
                {
                    Miner = poolAddress,
                    PoolId = poolConfig.Id,
                }, CancellationToken.None));
            poolConfig.Daemons = [node.WalletEndpoint];
        }
        var coin = Assert.IsType<BitcoinTemplate>(poolConfig.Template);
        var clock = Substitute.For<IMasterClock>();
        clock.Now.Returns(DateTime.UtcNow);
        // New addresses in a separate wallet, never the funding wallet.
        await node.RootRpcAsync("createwallet", "finder");
        var miner = await node.NamedAddressAsync("finder");
        await node.RootRpcAsync("createwallet", "recipient");
        var fee = await node.NamedAddressAsync("recipient");
        var destination = BitcoinCashDirect.Destination(miner, Network.RegTest);
        var recipients = BitcoinDirectCoinbase.ValidateRecipients(
            [new RewardRecipient { Address = fee, Percentage = 2m }],
            value => BitcoinCashDirect.Destination(value, Network.RegTest));
        await node.WalletRpcAsync("sendtoaddress", poolAddress, 1m);
        var raw = await node.RootRpcAsync("getblocktemplate", new JObject { ["rules"] = new JArray("segwit") });
        var blockTemplate = BitcoinCashDirect.ReadTemplate(raw);
        foreach(var (key, value) in new (string, JToken)[]
        {
            ("coinbasevalue", "5000000000"), ("coinbasevalue", 5000000000.1m),
            ("CoinbaseValue", 1), ("height", 0), ("target", new string('f', 64)),
            ("rules", new JArray("!unknown")), ("coinbaseaux", new JObject { ["required"] = "51" }),
            ("default_witness_commitment", "00"), ("sigoplimit", 0),
        })
        {
            var invalid = (JObject) raw.DeepClone();
            invalid[key] = value;
            Assert.Throws<System.IO.InvalidDataException>(() => BitcoinCashDirect.ReadTemplate(invalid));
        }
        Assert.NotEmpty(blockTemplate.Transactions);
        var limits = (JObject) raw.DeepClone();
        var first = (JObject) limits["transactions"][0];
        limits["transactions"] = new JArray(first.DeepClone(), first.DeepClone());
        limits["sigoplimit"] = 6000;
        limits["transactions"][0]["sigops"] = 3000;
        limits["transactions"][1]["sigops"] = 3000;
        BitcoinCashDirect.ReadTemplate(limits);
        limits["sigoplimit"] = 5999;
        Assert.Throws<System.IO.InvalidDataException>(() => BitcoinCashDirect.ReadTemplate(limits));
        limits["sigoplimit"] = 10000;
        limits["transactions"][0]["sigops"] = 3001;
        Assert.Throws<System.IO.InvalidDataException>(() => BitcoinCashDirect.ReadTemplate(limits));
        Assert.True(blockTemplate.CoinbaseValue > 5_000_000_000L);
        foreach(var sigOps in new JToken[] { JValue.CreateNull(), -1, "1",
                     raw.Value<long>("sigoplimit") + 1 })
        {
            var invalid = (JObject) raw.DeepClone();
            invalid["transactions"][0]["sigops"] = sigOps;
            Assert.Throws<System.IO.InvalidDataException>(() => BitcoinCashDirect.ReadTemplate(invalid));
        }
        Assert.Throws<System.IO.InvalidDataException>(() =>
            BitcoinCashDirect.ValidateTemplate(raw.ToObject<BlockTemplate>(), Network.Main));
        var unsupportedVersion = raw.ToObject<BlockTemplate>();
        unsupportedVersion.Transactions[0].Data = "03000000" + unsupportedVersion.Transactions[0].Data[8..];
        Assert.Throws<System.IO.InvalidDataException>(() =>
            BitcoinCashDirect.ValidateTemplate(unsupportedVersion, Network.RegTest));
        foreach(var bytes in new[] { 64, 1_000_001 })
        {
            var invalidSize = raw.ToObject<BlockTemplate>();
            invalidSize.Transactions[0].Data = new string('0', bytes * 2);
            Assert.Throws<System.IO.InvalidDataException>(() =>
                BitcoinCashDirect.ValidateTemplate(invalidSize, Network.RegTest));
        }
        var changed = raw.ToObject<BlockTemplate>();
        changed.Transactions[0].TxId = new string('0', 64);
        Assert.Throws<System.IO.InvalidDataException>(() =>
            BitcoinCashDirect.ValidateTemplate(changed, Network.RegTest));
        changed = raw.ToObject<BlockTemplate>();
        changed.DefaultWitnessCommitment = "00";
        Assert.Throws<System.IO.InvalidDataException>(() =>
            BitcoinCashDirect.ValidateTemplate(changed, Network.RegTest));
        var job = new BitcoinJob();
        job.InitDirect(blockTemplate, "direct-cash", poolConfig,
            new BitcoinPoolConfigExtra { SoloCoinbasePayout = true, AddressType = BitcoinAddressType.BCash },
            new ClusterConfig(), clock, BitcoinCashDirect.Destination(poolAddress, Network.RegTest),
            Network.RegTest, false, coin.ShareMultiplier, coin.CoinbaseHasherValue, coin.HeaderHasherValue,
            coin.BlockHasherValue, new BitcoinDirectCoinbaseTemplate
            {
                MinerAddress = miner,
                MinerDestination = destination,
                MinerScriptPubKey = destination.ScriptPubKey.ToHex(),
                Recipients = recipients,
            });
        var worker = CreateWorker(clock, miner);
        (Miningcore.Blockchain.Share Share, string BlockHex) candidate = default;
        for(uint nonce = 0; nonce < 1_000_000; nonce++)
        {
            candidate = job.ProcessShare(worker, "00000000000000",
                blockTemplate.CurTime.ToStringHex8(), nonce.ToStringHex8());
            if(candidate.Share.IsBlockCandidate)
                break;
        }

        Assert.True(candidate.Share?.IsBlockCandidate == true,
            "Miningcore did not produce a regtest block candidate");
        Assert.False(string.IsNullOrEmpty(candidate.BlockHex));
        Assert.Equal(BitcoinDirectCoinbaseSettlement.Mode,
            candidate.Share.SettlementMode);

        var submitResult = await node.RootRpcAsync("submitblock",
            candidate.BlockHex);
        Assert.Equal(JTokenType.Null, submitResult.Type);

        var accepted = Assert.IsType<JObject>(await node.RootRpcAsync(
            "getblock", candidate.Share.BlockHash, 2));
        var coinbase = Assert.IsType<JObject>(
            Assert.IsType<JArray>(accepted["tx"])[0]);
        Assert.Equal(coinbase.Value<string>("txid"),
            candidate.Share.TransactionConfirmationData);
        Assert.Equal(0, coinbase.Value<int>("locktime"));
        Assert.Null(job.DirectBlockWeight);
        var outputs = Assert.IsType<JArray>(coinbase["vout"]);
        Assert.Equal(2, outputs.Count);
        var gross = blockTemplate.CoinbaseValue;
        var feeAmount = gross / 50;
        foreach(var (index, address, amount) in new[] { (0, miner, gross - feeAmount), (1, fee, feeAmount) })
        {
            var validate = await node.RootRpcAsync("validateaddress", address);
            Assert.Equal(validate.Value<string>("scriptPubKey"), outputs[index]["scriptPubKey"]["hex"].Value<string>());
            Assert.Equal(amount, outputs[index].Value<decimal>("value") * 100_000_000m);
        }

        var block = new Miningcore.Persistence.Model.Block
        {
            PoolId = poolConfig.Id,
            Miner = miner,
            BlockHeight = blockTemplate.Height,
            Hash = candidate.Share.BlockHash,
            TransactionConfirmationData = coinbase.Value<string>("txid"),
            Status = BlockStatus.Pending,
            Type = BitcoinDirectCoinbaseSettlement.BlockType,
            SettlementMode = candidate.Share.SettlementMode,
            GrossRewardSatoshis = candidate.Share.GrossRewardSatoshis,
            DirectMinerRewardSatoshis =
                candidate.Share.DirectMinerRewardSatoshis,
            DirectMinerScriptPubKey =
                candidate.Share.DirectMinerScriptPubKey,
            DirectRecipientOutputs =
                candidate.Share.DirectRecipientOutputs,
            DirectSubmissionState =
                BitcoinDirectSubmission.ObservedActive,
            DirectSubmissionBlock = candidate.BlockHex,
            DirectSubmissionAttempts = 1,
            DirectSubmissionDefinitiveMisses = 0,
            DirectSubmissionLastAttempt = DateTime.UtcNow,
            Created = DateTime.UtcNow,
        };
        var miningPool = Substitute.For<Miningcore.Mining.IMiningPool>();
        miningPool.Config.Returns(poolConfig);
        var handler = await CreateHandlerAsync(poolConfig, clock);

        BitcoinDirectSubmission.ValidatePersistedBlock(block);
        block.BlockHeight++;
        Assert.Throws<System.IO.InvalidDataException>(() => BitcoinDirectSubmission.ValidatePersistedBlock(block));
        block.BlockHeight--;
        BitcoinPayoutHandler.VerifyDirectCoinbaseTransaction(block, accepted);
        var activeIds = (JObject) await node.RootRpcAsync("getblock", block.Hash, 1);
        var activeTx = (JObject) await node.RootRpcAsync("getrawtransaction", block.TransactionConfirmationData, true, block.Hash);
        var currentDepth = activeIds.Value<int>("confirmations");
        Task<(bool Changed, int? ActiveDepth)> ReadActive() => BitcoinPayoutHandler.ResolveCashAsync(block,
            () => Task.FromResult(new RpcResponse<JToken>(activeIds)),
            _ => Task.FromResult(new RpcResponse<JToken>(activeTx)),
            () => throw new InvalidOperationException("Known block resubmitted"), clock.Now,
            NLog.LogManager.CreateNullLogger(), default);
        Assert.Equal(currentDepth, (await ReadActive()).ActiveDepth);
        activeTx["confirmations"] = currentDepth - 1;
        Assert.Null((await ReadActive()).ActiveDepth);
        activeIds["tx"][0] = block.Hash;
        await Assert.ThrowsAsync<BitcoinDirectSettlementMismatchException>(() => ReadActive());
        var alteredBlock = (JObject) accepted.DeepClone();
        alteredBlock["height"] = block.BlockHeight + 1;
        Assert.Throws<BitcoinDirectSettlementMismatchException>(() =>
            BitcoinPayoutHandler.VerifyDirectCoinbaseTransaction(block, alteredBlock));
        alteredBlock.Remove("height");
        Assert.Throws<System.IO.InvalidDataException>(() =>
            BitcoinPayoutHandler.VerifyDirectCoinbaseTransaction(block, alteredBlock));
        foreach(var missing in new[] { "txid", "vout" })
        {
            alteredBlock = (JObject) accepted.DeepClone();
            ((JObject) alteredBlock["tx"][0]).Remove(missing);
            Assert.Throws<System.IO.InvalidDataException>(() =>
                BitcoinPayoutHandler.VerifyDirectCoinbaseTransaction(block, alteredBlock));
        }
        alteredBlock = (JObject) accepted.DeepClone();
        alteredBlock["tx"][0]["vout"] = new JArray(outputs.Reverse());
        Assert.Throws<BitcoinDirectSettlementMismatchException>(() =>
            BitcoinPayoutHandler.VerifyDirectCoinbaseTransaction(block, alteredBlock));
        block.Miner = fee;
        Assert.Throws<System.IO.InvalidDataException>(() => BitcoinDirectSubmission.ValidatePersistedBlock(block));
        block.Miner = miner;
        Assert.Throws<System.IO.InvalidDataException>(() =>
            BitcoinCashDirect.VerifyBinding(new PoolConfig { Coin = "bitcoin" }, block));
        // Terminal SQL projections omit the payload. A complete canonical
        // reply contradicting one row must not prevent the next progressing.
        var contradictory = new Miningcore.Persistence.Model.Block
        {
            PoolId = block.PoolId, Miner = miner, BlockHeight = block.BlockHeight + 1,
            Hash = block.Hash, TransactionConfirmationData = block.TransactionConfirmationData,
            Status = BlockStatus.Pending, Type = block.Type, SettlementMode = block.SettlementMode,
            GrossRewardSatoshis = block.GrossRewardSatoshis, DirectMinerRewardSatoshis = block.DirectMinerRewardSatoshis,
            DirectMinerScriptPubKey = block.DirectMinerScriptPubKey, DirectRecipientOutputs = block.DirectRecipientOutputs,
            DirectSubmissionState = block.DirectSubmissionState, DirectSubmissionAttempts = 1,
            DirectSubmissionDefinitiveMisses = 0, DirectSubmissionLastAttempt = block.DirectSubmissionLastAttempt,
            Created = block.Created,
        };
        var results = await handler.ClassifyBlocksAsync(miningPool, [contradictory, block], CancellationToken.None);
        Assert.Equal(2, results.Length);
        Assert.Equal(BlockStatus.Quarantined, results[0].Status);
        Assert.Equal(BitcoinDirectSubmission.Quarantined, results[0].DirectSubmissionState);
        var pending = results[1];
        Assert.Equal(BlockStatus.Pending, pending.Status);
        Assert.True(pending.ConfirmationProgress > 0);

        // A record from the other BCH network is isolated under its own row;
        // it must not prevent the neighbouring, valid candidate from progressing.
        contradictory.BlockHeight = block.BlockHeight;
        contradictory.Miner = "bitcoincash:qpxz0c6fvest6g7ka6fnl7zzyakw0zq86cdndq7wlh";
        Assert.NotNull(BitcoinCashDirect.Destination(contradictory.Miner, Network.Main));
        foreach(var wrongFirst in new[] { true, false })
        {
            contradictory.Status = BlockStatus.Pending;
            contradictory.DirectSubmissionState = BitcoinDirectSubmission.ObservedActive;
            var mixed = wrongFirst ? new[] { contradictory, block } : new[] { block, contradictory };
            results = await handler.ClassifyBlocksAsync(miningPool, mixed, CancellationToken.None);
            Assert.Equal(2, results.Length);
            Assert.Equal(BlockStatus.Quarantined, contradictory.Status);
            Assert.Equal(BitcoinDirectSubmission.Quarantined, contradictory.DirectSubmissionState);
            Assert.Equal(BlockStatus.Pending, block.Status);
            Assert.True(block.ConfirmationProgress > 0);
        }

        Assert.Equal(0m, await node.NamedBalanceAsync("finder"));
        poolConfig.Extra = new System.Collections.Generic.Dictionary<string, object> { ["minimumConfirmations"] = 1 };
        handler = await CreateHandlerAsync(poolConfig, clock);
        await node.GenerateAsync(99, CancellationToken.None);
        Assert.True(await handler.ClassifyDirectCoinbaseBlockAsync(block, CancellationToken.None));
        Assert.Equal(BlockStatus.Pending, block.Status);
        await node.GenerateAsync(1, CancellationToken.None);
        var exactMaturity = Assert.Single(await handler.ClassifyBlocksAsync(
            miningPool, new[] { block }, CancellationToken.None));
        Assert.Equal(BlockStatus.Confirmed, exactMaturity.Status);
        Assert.Equal(gross / 100_000_000m, exactMaturity.Reward);
        await node.GenerateAsync(1, CancellationToken.None);
        Assert.Equal((gross - feeAmount) / 100_000_000m, await node.NamedBalanceAsync("finder"));
        Assert.Equal(feeAmount / 100_000_000m, await node.NamedBalanceAsync("recipient"));
        handler = await CreateHandlerAsync(poolConfig, clock);

        var classified = Assert.Single(await handler.ClassifyBlocksAsync(
            miningPool, new[] { block }, CancellationToken.None));

        Assert.Equal(BlockStatus.Confirmed, classified.Status);
        Assert.Equal(gross / 100_000_000m, classified.Reward);
        Assert.Equal(1d, classified.ConfirmationProgress);

        await node.RootRpcAsync("invalidateblock",
            candidate.Share.BlockHash);
        var lostReplyOnSideChain = new Miningcore.Persistence.Model.Block
        {
            PoolId = block.PoolId, Miner = block.Miner, BlockHeight = block.BlockHeight,
            Hash = block.Hash, TransactionConfirmationData = block.TransactionConfirmationData,
            Status = BlockStatus.Pending, Type = block.Type, SettlementMode = block.SettlementMode,
            GrossRewardSatoshis = block.GrossRewardSatoshis,
            DirectMinerRewardSatoshis = block.DirectMinerRewardSatoshis,
            DirectMinerScriptPubKey = block.DirectMinerScriptPubKey,
            DirectRecipientOutputs = block.DirectRecipientOutputs,
            DirectSubmissionBlock = block.DirectSubmissionBlock,
            DirectSubmissionState = BitcoinDirectSubmission.SubmittedUncertain,
            DirectSubmissionAttempts = 1, DirectSubmissionDefinitiveMisses = 0,
            DirectSubmissionLastAttempt = DateTime.UtcNow, Created = block.Created,
        };
        handler = await CreateHandlerAsync(poolConfig, clock);
        var inactive = (JObject) await node.RootRpcAsync("getblock", block.Hash, 1);
        var inactiveTx = (JObject) await node.RootRpcAsync("getrawtransaction", block.TransactionConfirmationData, true, block.Hash);
        Assert.False(inactiveTx.Value<bool>("in_active_chain"));
        Assert.Equal(-1, inactive.Value<int>("confirmations"));
        Assert.Equal(JTokenType.Integer, inactiveTx["confirmations"].Type);
        Assert.Equal(0, inactiveTx.Value<int>("confirmations"));
        using var logs = new RpcDiagnosticTests.CapturedLogs(NLog.LogLevel.Warn);
        var logger = logs.Logger;
        foreach(var field in new[] { "height", "tx", "txid", "vout", "blockhash", "in_active_chain",
                     "changed-chain", "other-block", "other-tx", "confirmations", "null-depth",
                     "string-depth", "float-depth", "negative-depth", "positive-depth", "overflow-depth" })
        foreach(var phase in new[] { "before", "after", "observed", "confirmed" })
        {
            var partial = (JObject) inactive.DeepClone();
            var partialTx = (JObject) inactiveTx.DeepClone();
            switch(field)
            {
                case "changed-chain": partialTx["in_active_chain"] = true; break;
                case "other-block": partialTx["blockhash"] = block.TransactionConfirmationData; break;
                case "other-tx": partialTx["txid"] = block.Hash; break;
                case "null-depth": partialTx["confirmations"] = JValue.CreateNull(); break;
                case "string-depth": partialTx["confirmations"] = "0"; break;
                case "float-depth": partialTx["confirmations"] = 0.0; break;
                case "negative-depth": partialTx["confirmations"] = -1; break;
                case "positive-depth": partialTx["confirmations"] = 1; break;
                case "overflow-depth": partialTx["confirmations"] = 1L << 32; break;
                default: (field is "height" or "tx" ? partial : partialTx).Remove(field); break;
            }
            var probe = Newtonsoft.Json.JsonConvert.DeserializeObject<Miningcore.Persistence.Model.Block>(
                Newtonsoft.Json.JsonConvert.SerializeObject(lostReplyOnSideChain));
            if(phase is "observed" or "confirmed")
                probe.DirectSubmissionState = BitcoinDirectSubmission.ObservedActive;
            if(phase == "confirmed")
            {
                probe.Status = BlockStatus.Confirmed;
                probe.Reward = classified.Reward;
                probe.ConfirmationProgress = 1;
                probe.DirectSubmissionBlock = null; // Terminal projection
            }
            else if(phase == "observed")
            {
                probe.Reward = classified.Reward;
                probe.ConfirmationProgress = 0.5;
            }
            var original = (probe.Status, probe.Reward, probe.ConfirmationProgress, probe.DirectSubmissionState);
            var warnings = logs.Messages.Length;
            var reads = 0;
            var sends = 0;
            var (changedEvidence, depth) = await BitcoinPayoutHandler.ResolveCashAsync(probe,
                () => Task.FromResult(++reads == 1 && phase == "after"
                    ? new RpcResponse<JToken>(null, new JsonRpcError(-5, "not found", null))
                    : new RpcResponse<JToken>(partial)),
                _ => Task.FromResult(new RpcResponse<JToken>(partialTx)),
                () => { sends++; return Task.FromResult(new RpcResponse<JToken>(null)); }, clock.Now, logger, default);
            Assert.Null(depth);
            Assert.Equal(phase == "after", changedEvidence);
            Assert.Equal(warnings + 1, logs.Messages.Length);
            Assert.Contains("BitcoinPayoutHandler.ResolveCashAsync", logs.Messages.Last());
            Assert.Equal(phase == "after" ? 1 : 0, sends);
            Assert.Equal(1 + sends, probe.DirectSubmissionAttempts);
            Assert.Equal(0, probe.DirectSubmissionDefinitiveMisses);
            Assert.Equal(original, (probe.Status, probe.Reward, probe.ConfirmationProgress, probe.DirectSubmissionState));
            Assert.False(probe.NotifyBlockFoundOnUpdate);
            Assert.False(probe.NotifyBlockUnlockedOnUpdate);
            Assert.False(probe.NotifyBlockConfirmationProgressOnUpdate);
            await BitcoinPayoutHandler.ResolveCashAsync(probe,
                () => Task.FromResult(new RpcResponse<JToken>(inactive)),
                _ => Task.FromResult(new RpcResponse<JToken>(inactiveTx)),
                () => throw new InvalidOperationException("known block resubmitted"), clock.Now, logger, default);
            Assert.Equal(BlockStatus.Orphaned, probe.Status);
            Assert.True(probe.NotifyBlockUnlockedOnUpdate);
            Assert.Equal(0m, probe.Reward);
            Assert.Equal(0d, probe.ConfirmationProgress);
            Assert.Equal(warnings + 1, logs.Messages.Length);
        }
        Assert.True(await handler.ClassifyDirectCoinbaseBlockAsync(lostReplyOnSideChain,
            CancellationToken.None));
        Assert.Equal(BlockStatus.Orphaned, lostReplyOnSideChain.Status);
        Assert.Equal(BitcoinDirectSubmission.ObservedActive, lostReplyOnSideChain.DirectSubmissionState);
        Assert.Equal(1, lostReplyOnSideChain.DirectSubmissionAttempts);
        Assert.True(await handler.ClassifyDirectCoinbaseBlockAsync(lostReplyOnSideChain,
            CancellationToken.None));
        Assert.Equal(1, lostReplyOnSideChain.DirectSubmissionAttempts);
        handler = await CreateHandlerAsync(poolConfig, clock);
        var orphaned = Assert.Single(await handler.ClassifyBlocksAsync(
            miningPool, new[] { block }, CancellationToken.None));
        Assert.Equal(BlockStatus.Orphaned, orphaned.Status);
        Assert.Equal(0, orphaned.Reward);

        await node.GenerateAsync(1, CancellationToken.None);
        Assert.NotEqual(candidate.Share.BlockHash, (await node.RootRpcAsync("getbestblockhash")).Value<string>());
        await node.RootRpcAsync("reconsiderblock",
            candidate.Share.BlockHash);
        handler = await CreateHandlerAsync(poolConfig, clock);
        var reactivated = Assert.Single(await handler.ClassifyBlocksAsync(
            miningPool, new[] { block }, CancellationToken.None));
        Assert.Equal(BlockStatus.Confirmed, reactivated.Status);
        Assert.Equal(gross / 100_000_000m, reactivated.Reward);
        Assert.Equal(1d, reactivated.ConfirmationProgress);
    }
}
