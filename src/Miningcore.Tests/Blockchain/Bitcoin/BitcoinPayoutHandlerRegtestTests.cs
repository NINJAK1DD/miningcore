using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

[Collection(BitcoinCorePayoutIntegrationCollection.Name)]
public class BitcoinPayoutHandlerRegtestTests : TestBase
{
    [Theory]
    [InlineData("-dnsseed=1")]
    [InlineData("-fixedseeds=1")]
    [InlineData("-connect=127.0.0.1")]
    [InlineData("-addnode=localhost")]
    [InlineData("-regtest.seednode=localhost")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("=1")]
    [InlineData("-dnsseed")]
    [InlineData("-forcednsseed")]
    [InlineData("-noconnect")]
    [InlineData("--dnsseed=1")]
    public async Task SingleNodeFixture_RefusesPeerOverridesBeforeLaunch(string option)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            BitcoinCoreRegtestNode.StartAsync(true, "must-not-launch", new[] { option }));
        Assert.Equal("extraArguments", ex.ParamName);
    }

    [BitcoinCoreIntegrationFact]
    public Task SingleNodeCore_DisablesPeerDiscoveryAcrossGracefulRestart() =>
        AssertSingleNodeIsolationAsync(null);

    internal static async Task AssertSingleNodeIsolationAsync(string binary)
    {
        // The daemon echoing an allowed identification option proves it survived
        // validation, process launch and restart. Don't launch a missing executable.
        const string comment = "MiningcoreIsolationTest";
        await using var node = await BitcoinCoreRegtestNode.StartAsync(true, binary,
            new[] { $"-uacomment={comment}" }, initialBlocks: 0);
        var log = Path.Combine(node.DataDirectory, "regtest", "debug.log");
        for(var launch = 1; launch <= 2; launch++)
        {
            if(launch == 2) await node.RestartAsync();
            foreach(var flag in new[] { "-connect=0", "-dnsseed=0", "-fixedseeds=0" })
                Assert.True(node.HasLaunchArgument(flag), $"Missing regtest isolation flag: {flag}");
            Assert.Contains(comment, (await node.RootRpcAsync("getnetworkinfo"))["subversion"].Value<string>());
            Assert.Empty((JArray) await node.RootRpcAsync("getpeerinfo"));
            // An empty peer list alone would also pass during a pending DNS lookup.
            Assert.Equal(launch, CountDisabledSeedStarts(log));
        }
    }

    private static int CountDisabledSeedStarts(string log)
    {
        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var count = 0;
        while(reader.ReadLine() is { } line)
        {
            Assert.False(line.Contains("Adding fixed seeds", StringComparison.OrdinalIgnoreCase),
                "Single-node regtest unexpectedly attempted fixed seed discovery");
            if(line.Contains("DNS seeding disabled", StringComparison.Ordinal)) count++;
        }
        return count;
    }

    [Fact]
    public void SingleNodeFixture_ReadsSeedDiagnosticsWhileWriterIsOpen()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var stream = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.WriteLine("DNS seeding disabled");
            writer.Flush();
            Assert.Equal(1, CountDisabledSeedStarts(path));
        }
        finally { File.Delete(path); }
    }

    [BitcoinCoreIntegrationFact]
    public async Task CustodialCoinbase_WalletMaturityWaitsForConfiguredDepth()
    {
        await using var node = await BitcoinCoreRegtestNode.StartAsync(walletBroadcast: true,
            initialBlocks: 101);
        var fixture = await CreateFixtureAsync(node);
        var hash = (await node.RootRpcAsync("getblockhash", 1)).Value<string>();
        var chainBlock = await node.RootRpcAsync("getblock", hash);
        var txid = chainBlock["tx"].First.Value<string>();
        var block = new Miningcore.Persistence.Model.Block
        {
            PoolId = fixture.Config.Id, Hash = hash, BlockHeight = 1,
            Status = BlockStatus.Pending, TransactionConfirmationData = txid,
        };
        var wallet = await node.WalletRpcAsync("gettransaction", txid);
        Assert.Equal("generate", wallet["details"][0]["category"].Value<string>());
        Assert.Equal(101, wallet["confirmations"].Value<int>());
        await fixture.Handler.ClassifyBlocksAsync(fixture.Pool, new[] { block }, CancellationToken.None);
        Assert.Equal(BlockStatus.Pending, block.Status);
        Assert.False(block.NotifyBlockUnlockedOnUpdate);
        await node.GenerateAsync(1, CancellationToken.None);
        await fixture.Handler.ClassifyBlocksAsync(fixture.Pool, new[] { block }, CancellationToken.None);
        Assert.Equal(BlockStatus.Confirmed, block.Status);
        Assert.True(block.NotifyBlockUnlockedOnUpdate);
        Assert.Equal(wallet["amount"].Value<decimal>(), block.Reward);
        Assert.Empty(fixture.Handler.SubmittedTransactionIds);
    }

    [BitcoinCoreIntegrationFact]
    public async Task WalletBroadcastEnabled_AcceptsInitiallyUnbroadcastMempoolTransaction()
    {
        await using var node = await BitcoinCoreRegtestNode.StartAsync(walletBroadcast: true);
        var fixture = await CreateFixtureAsync(node);
        var destination = await node.GetNewAddressAsync();

        await fixture.Handler.PayoutAsync(fixture.Pool, new[]
        {
            new Balance { PoolId = fixture.Config.Id, Address = destination, Amount = 1 },
        }, CancellationToken.None);

        var txId = Assert.Single(fixture.Handler.SubmittedTransactionIds);
        var mempoolEntry = await node.WalletRpcAsync("getmempoolentry", txId);

        Assert.True(mempoolEntry.Value<bool>("unbroadcast"));
        await fixture.PaymentRepository.Received(1).TryBeginPaymentBatchAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(), fixture.Config.Id,
            txId, Arg.Any<DateTime>());
    }

    [BitcoinCoreIntegrationFact]
    public async Task WalletBroadcastDisabled_FailsAfterBoundedVerificationRetries()
    {
        await using var node = await BitcoinCoreRegtestNode.StartAsync(walletBroadcast: false);
        var fixture = await CreateFixtureAsync(node);
        var destination = await node.GetNewAddressAsync();

        var exception = await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() =>
            fixture.Handler.PayoutAsync(fixture.Pool, new[]
            {
                new Balance { PoolId = fixture.Config.Id, Address = destination, Amount = 1 },
            }, CancellationToken.None));

        var txId = Assert.Single(fixture.Handler.SubmittedTransactionIds);
        var mempoolLookup = await node.TryWalletRpcAsync("getmempoolentry", txId);
        var walletTransaction = await node.WalletRpcAsync("gettransaction", txId);

        Assert.Equal((int) BitcoinRPCErrorCode.RPC_INVALID_ADDRESS_OR_KEY,
            mempoolLookup.Error?.Value<int>("code"));
        Assert.Equal(0, walletTransaction.Value<int>("confirmations"));
        Assert.Contains(txId, exception.Message);
        Assert.Contains("after 3 verification attempts", exception.Message);
    }

    [BitcoinCoreIntegrationFact]
    public async Task ConfirmationBetweenMempoolAndWalletQueries_CompletesPayout()
    {
        await using var node = await BitcoinCoreRegtestNode.StartAsync(walletBroadcast: false);
        var fixture = await CreateFixtureAsync(node);
        var destination = await node.GetNewAddressAsync();

        fixture.Handler.BeforeWalletTransactionAsync = async (txId, ct) =>
        {
            var transaction = await node.WalletRpcAsync("gettransaction", ct, txId);
            await node.RootRpcAsync("sendrawtransaction", ct,
                transaction.Value<string>("hex"));
            await node.GenerateAsync(1, ct);
        };

        await fixture.Handler.PayoutAsync(fixture.Pool, new[]
        {
            new Balance { PoolId = fixture.Config.Id, Address = destination, Amount = 1 },
        }, CancellationToken.None);

        var txId = Assert.Single(fixture.Handler.SubmittedTransactionIds);
        var walletTransaction = await node.WalletRpcAsync("gettransaction", txId);

        Assert.True(walletTransaction.Value<int>("confirmations") > 0);
    }

    [BitcoinCoreIntegrationFact]
    public async Task BrokenSendMany_ReportsEveryWalletOnlyTransaction()
    {
        await using var node = await BitcoinCoreRegtestNode.StartAsync(walletBroadcast: false);
        var fixture = await CreateFixtureAsync(node, hasBrokenSendMany: true);
        var destination1 = await node.GetNewAddressAsync();
        var destination2 = await node.GetNewAddressAsync();

        var exception = await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() =>
            fixture.Handler.PayoutAsync(fixture.Pool, new[]
            {
                new Balance { PoolId = fixture.Config.Id, Address = destination1, Amount = 1 },
                new Balance { PoolId = fixture.Config.Id, Address = destination2, Amount = 2 },
            }, CancellationToken.None));

        var txIds = fixture.Handler.SubmittedTransactionIds.Distinct().OrderBy(x => x).ToArray();
        Assert.Equal(2, txIds.Length);

        foreach(var txId in txIds)
        {
            Assert.Contains(txId, exception.Message);
            var mempoolLookup = await node.TryWalletRpcAsync("getmempoolentry", txId);
            var walletTransaction = await node.WalletRpcAsync("gettransaction", txId);

            Assert.Equal((int) BitcoinRPCErrorCode.RPC_INVALID_ADDRESS_OR_KEY,
                mempoolLookup.Error?.Value<int>("code"));
            Assert.Equal(0, walletTransaction.Value<int>("confirmations"));
        }

        await fixture.PaymentRepository.Received(2).TryBeginPaymentBatchAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(), fixture.Config.Id,
            Arg.Any<string>(), Arg.Any<DateTime>());
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Is<PaymentNotification>(notification => notification.Error == null),
            Arg.Any<string>());
    }

    private async Task<HandlerFixture> CreateFixtureAsync(BitcoinCoreRegtestNode node,
        bool hasBrokenSendMany = false)
    {
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var transaction = Substitute.For<IDbTransaction>();
        connectionFactory.OpenConnectionAsync().Returns(connection);
        connection.BeginTransaction(Arg.Any<IsolationLevel>()).Returns(transaction);

        var paymentRepository = Substitute.For<IPaymentRepository>();
        paymentRepository.TryBeginPaymentBatchAsync(Arg.Any<IDbConnection>(),
            Arg.Any<IDbTransaction>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>())
            .Returns(true);

        var messageBus = Substitute.For<IMessageBus>();
        var clock = Substitute.For<IMasterClock>();
        clock.Now.Returns(DateTime.UtcNow);
        var config = new PoolConfig
        {
            Id = $"bitcoin-regtest-{Guid.NewGuid():N}",
            Template = ModuleInitializer.CoinTemplates["bitcoin"],
            Daemons = new[] { node.WalletEndpoint },
            PaymentProcessing = new PoolPaymentProcessingConfig(),
            RewardRecipients = Array.Empty<RewardRecipient>(),
            Extra = hasBrokenSendMany
                ? new Dictionary<string, object> { ["hasBrokenSendMany"] = true }
                : null,
        };
        var handler = new RegtestBitcoinPayoutHandler(container, connectionFactory,
            container.Resolve<IMapper>(), Substitute.For<IShareRepository>(),
            Substitute.For<IBlockRepository>(), Substitute.For<IBalanceRepository>(),
            paymentRepository, clock, messageBus, new ActiveBlockGracePeriodTracker());
        await handler.ConfigureAsync(new ClusterConfig(), config, CancellationToken.None);

        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(config);

        return new HandlerFixture(handler, pool, config, paymentRepository, messageBus);
    }

    private sealed record HandlerFixture(RegtestBitcoinPayoutHandler Handler, IMiningPool Pool,
        PoolConfig Config, IPaymentRepository PaymentRepository, IMessageBus MessageBus);

    private sealed class RegtestBitcoinPayoutHandler : BitcoinPayoutHandler
    {
        public RegtestBitcoinPayoutHandler(IComponentContext ctx, IConnectionFactory cf,
            IMapper mapper, IShareRepository shareRepo, IBlockRepository blockRepo,
            IBalanceRepository balanceRepo, IPaymentRepository paymentRepo, IMasterClock clock,
            IMessageBus messageBus, IActiveBlockGracePeriodTracker activeBlockGracePeriodTracker) :
            base(ctx, cf, mapper, shareRepo, blockRepo, balanceRepo, paymentRepo, clock, messageBus,
                activeBlockGracePeriodTracker)
        {
        }

        public ConcurrentBag<string> SubmittedTransactionIds { get; } = new();
        public Func<string, CancellationToken, Task> BeforeWalletTransactionAsync { get; set; }

        protected override async Task<RpcResponse<string>> SendManyAsync(object[] args,
            CancellationToken ct)
        {
            var response = await base.SendManyAsync(args, ct);

            if(response.Error == null && !string.IsNullOrEmpty(response.Response))
                SubmittedTransactionIds.Add(response.Response);

            return response;
        }

        protected override async Task<RpcResponse<string>> SendToAddressAsync(object[] args,
            CancellationToken ct)
        {
            var response = await base.SendToAddressAsync(args, ct);

            if(response.Error == null && !string.IsNullOrEmpty(response.Response))
                SubmittedTransactionIds.Add(response.Response);

            return response;
        }

        protected override async Task<RpcResponse<Transaction>> GetWalletTransactionAsync(
            string txId, CancellationToken ct)
        {
            var callback = BeforeWalletTransactionAsync;

            if(callback != null)
            {
                BeforeWalletTransactionAsync = null;
                await callback(txId, ct);
            }

            return await base.GetWalletTransactionAsync(txId, ct);
        }
    }

    internal sealed class BitcoinCoreRegtestNode : IAsyncDisposable
    {
        private const string RpcUser = "miningcore";
        private const string RpcPassword = "miningcore-regtest";
        private const string WalletName = "miningcore";
        private Process process;
        private readonly HttpClient httpClient = new();
        private readonly ConcurrentQueue<string> processOutput = new();

        private BitcoinCoreRegtestNode(Process process, string dataDirectory, int rpcPort)
        {
            this.process = process;
            DataDirectory = dataDirectory;
            RpcPort = rpcPort;
            httpClient.Timeout = TimeSpan.FromSeconds(10);
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{RpcUser}:{RpcPassword}")));

            ObserveProcess();
        }

        private void ObserveProcess()
        {
            process.OutputDataReceived += (_, args) => RecordProcessOutput(args.Data);
            process.ErrorDataReceived += (_, args) => RecordProcessOutput(args.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public string DataDirectory { get; }
        internal bool HasLaunchArgument(string argument) => process.StartInfo.ArgumentList.Contains(argument);
        public int RpcPort { get; }

        public DaemonEndpointConfig WalletEndpoint => new()
        {
            Host = IPAddress.Loopback.ToString(),
            Port = RpcPort,
            User = RpcUser,
            Password = RpcPassword,
            HttpPath = $"/wallet/{WalletName}",
        };

        public static async Task<BitcoinCoreRegtestNode> StartAsync(bool walletBroadcast,
            string binaryOverride = null, string[] extraArguments = null, int initialBlocks = 110,
            bool bitcoinCash = false)
        {
            // Only chain, wallet and identification settings used by the fixtures.
            // Reject other switches before allocating resources, including alternate
            // spellings and network-specific overrides of the isolation settings.
            foreach(var arg in extraArguments ?? Array.Empty<string>())
            {
                var separator = arg?.IndexOf('=') ?? -1;
                if(separator < 1 || arg[..separator] is not ("-testactivationheight" or "-blake2b_headline" or
                    "-testcoinbasematuritylong" or "-testcoinbasematuritylongexpiry" or "-mocktime" or
                    "-prune" or "-fastprune" or "-persistmempool" or "-uacomment" or "-uaappend"))
                    throw new ArgumentException("Unsupported single-node regtest option", nameof(extraArguments));
            }

            var binary = binaryOverride ?? Environment.GetEnvironmentVariable(
                BitcoinCoreIntegrationFactAttribute.BinaryEnvironmentVariable);
            var dataDirectory = Path.Combine(Path.GetTempPath(),
                $"miningcore-bitcoin-regtest-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dataDirectory);

            var rpcPort = GetAvailablePort();
            var peerPort = GetAvailablePort();
            var startInfo = new ProcessStartInfo(binary)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            foreach(var argument in new[]
            {
                "-regtest=1",
                "-server=1",
                "-listen=0",
                // Single-node regtest: -listen=0 only disables inbound P2P.
                // Even regtest has a dummySeed.invalid. lookup that can hold up
                // orderly shutdown. Wallet RPC and the local mempool stay enabled.
                "-connect=0",
                "-dnsseed=0",
                bitcoinCash ? "-allowunconnectedmining=1" : "-fixedseeds=0",
                "-printtoconsole=1",
                $"-datadir={dataDirectory}",
                $"-rpcport={rpcPort}",
                $"-port={peerPort}",
                "-rpcbind=127.0.0.1",
                "-rpcallowip=127.0.0.1",
                $"-rpcuser={RpcUser}",
                $"-rpcpassword={RpcPassword}",
                "-fallbackfee=0.0002",
                $"-walletbroadcast={(walletBroadcast ? 1 : 0)}",
            })
                startInfo.ArgumentList.Add(argument);
            if(bitcoinCash)
                startInfo.ArgumentList.Add("-blockmaxsize=3900000");

            foreach(var argument in extraArguments ?? Array.Empty<string>())
                startInfo.ArgumentList.Add(argument);

            var process = Process.Start(startInfo) ??
                throw new InvalidOperationException("Unable to start bitcoind");
            var node = new BitcoinCoreRegtestNode(process, dataDirectory, rpcPort);

            try
            {
                await node.WaitUntilReadyAsync();
                await node.RootRpcAsync("createwallet", WalletName);
                // Fund the wallet with several mature coinbase outputs so parallel
                // sendtoaddress calls cannot contend for a single spendable UTXO.
                if(initialBlocks > 0)
                    await node.GenerateAsync(initialBlocks, CancellationToken.None);
                return node;
            }
            catch
            {
                await node.DisposeAsync();
                throw;
            }
        }

        public async Task<string> GetNewAddressAsync(CancellationToken ct = default) =>
            (await WalletRpcAsync("getnewaddress", ct)).Value<string>();

        public async Task GenerateAsync(int blocks, CancellationToken ct)
        {
            var address = await GetNewAddressAsync(ct);
            await RootRpcAsync("generatetoaddress", ct, blocks, address);
        }

        public Task<JToken> RootRpcAsync(string method, params object[] parameters) =>
            RootRpcAsync(method, CancellationToken.None, parameters);

        public async Task<JToken> RootRpcAsync(string method, CancellationToken ct,
            params object[] parameters)
        {
            var response = await TryRpcAsync(method, wallet: false, ct, parameters);
            return GetSuccessfulResult(method, response);
        }

        public Task<JToken> WalletRpcAsync(string method, params object[] parameters) =>
            WalletRpcAsync(method, CancellationToken.None, parameters);

        public async Task<JToken> WalletRpcAsync(string method, CancellationToken ct,
            params object[] parameters)
        {
            var response = await TryRpcAsync(method, wallet: true, ct, parameters);
            return GetSuccessfulResult(method, response);
        }

        public Task<RpcEnvelope> TryWalletRpcAsync(string method, params object[] parameters) =>
            TryRpcAsync(method, wallet: true, CancellationToken.None, parameters);

        public async Task RestartAsync(bool? walletBroadcast = null, long? mockTime = null)
        {
            var startInfo = process.StartInfo;
            if(walletBroadcast.HasValue)
            {
                for(var i = startInfo.ArgumentList.Count - 1; i >= 0; i--)
                    if(startInfo.ArgumentList[i].StartsWith("-walletbroadcast=", StringComparison.Ordinal))
                        startInfo.ArgumentList.RemoveAt(i);
                startInfo.ArgumentList.Add($"-walletbroadcast={(walletBroadcast.Value ? 1 : 0)}");
            }
            if(mockTime.HasValue)
            {
                for(var i = startInfo.ArgumentList.Count - 1; i >= 0; i--)
                    if(startInfo.ArgumentList[i].StartsWith("-mocktime=", StringComparison.Ordinal))
                        startInfo.ArgumentList.RemoveAt(i);
                startInfo.ArgumentList.Add($"-mocktime={mockTime.Value}");
            }
            await RootRpcAsync("stop");
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(shutdown.Token);
            process.Dispose();
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to restart isolated bitcoind");
            ObserveProcess();
            await WaitUntilReadyAsync();
            if(!(await RootRpcAsync("listwallets")).Values<string>().Contains(WalletName))
                await RootRpcAsync("loadwallet", WalletName);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if(!process.HasExited)
                    await RootRpcAsync("stop");
            }
            catch
            {
                // Fall through to bounded process termination.
            }

            if(!process.HasExited)
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));

                try
                {
                    await process.WaitForExitAsync(shutdown.Token);
                }
                catch(OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }

            process.Dispose();
            httpClient.Dispose();

            if(Directory.Exists(DataDirectory))
                Directory.Delete(DataDirectory, recursive: true);
        }

        private async Task WaitUntilReadyAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            while(!timeout.IsCancellationRequested)
            {
                if(process.HasExited)
                    throw new InvalidOperationException(
                        $"bitcoind exited with code {process.ExitCode}: {string.Join(Environment.NewLine, processOutput)}");

                try
                {
                    await RootRpcAsync("getblockchaininfo", timeout.Token);
                    return;
                }
                catch when(!timeout.IsCancellationRequested)
                {
                    await Task.Delay(100, timeout.Token);
                }
            }

            throw new TimeoutException(
                $"bitcoind did not become ready: {string.Join(Environment.NewLine, processOutput)}");
        }

        public async Task<string> NamedAddressAsync(string wallet) =>
            (await NamedRpcAsync(wallet, "getnewaddress")).Value<string>();

        public async Task<decimal> NamedBalanceAsync(string wallet) =>
            (await NamedRpcAsync(wallet, "getbalance")).Value<decimal>();

        private async Task<JToken> NamedRpcAsync(string wallet, string method) =>
            GetSuccessfulResult(method, await RequestAsync(method, $"/wallet/{wallet}", CancellationToken.None));

        private async Task<RpcEnvelope> TryRpcAsync(string method, bool wallet,
            CancellationToken ct, params object[] parameters) =>
            await RequestAsync(method, wallet ? $"/wallet/{WalletName}" : "/", ct, parameters);

        private async Task<RpcEnvelope> RequestAsync(string method, string path,
            CancellationToken ct, params object[] parameters)
        {
            var request = new JObject
            {
                ["jsonrpc"] = "1.0",
                ["id"] = Guid.NewGuid().ToString("N"),
                ["method"] = method,
                ["params"] = JArray.FromObject(parameters ?? Array.Empty<object>()),
            };
            using var content = new StringContent(request.ToString(Formatting.None),
                Encoding.UTF8, "application/json");
            using var response = await httpClient.PostAsync(
                $"http://127.0.0.1:{RpcPort}{path}", content, ct);
            var responseBody = await response.Content.ReadAsStringAsync(ct);
            var envelope = JObject.Parse(responseBody);

            return new RpcEnvelope(envelope["result"], envelope["error"] as JObject);
        }

        private static JToken GetSuccessfulResult(string method, RpcEnvelope response)
        {
            if(response.Error != null)
            {
                throw new InvalidOperationException(
                    $"Bitcoin Core RPC {method} failed with {response.Error.Value<int>("code")}: " +
                    response.Error.Value<string>("message"));
            }

            return response.Result;
        }

        private static int GetAvailablePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint) listener.LocalEndpoint).Port;
        }

        private void RecordProcessOutput(string line)
        {
            if(!string.IsNullOrWhiteSpace(line))
                processOutput.Enqueue(line);
        }

        public sealed record RpcEnvelope(JToken Result, JObject Error);
    }
}
