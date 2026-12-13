using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Equihash;
using Miningcore.Blockchain.Ergo;
using Miningcore.Blockchain.Progpow;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Progpow;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Miningcore.Time;
using NBitcoin;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;
using static Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests;

namespace Miningcore.Tests.Blockchain;

public class PoolShareTargetRoutingTests : TestBase, IDisposable
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly MockMasterClock clock = new() { CurrentTime = DateTime.UnixEpoch };
    private readonly IMessageBus bus = Substitute.For<IMessageBus>();
    private readonly IExtraNonceProvider nonce = Substitute.For<IExtraNonceProvider>();
    private readonly ILifetimeScope scope;
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private readonly RecyclableMemoryStreamManager streams = new();

    public PoolShareTargetRoutingTests()
    {
        scope = container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(Substitute.For<Miningcore.Persistence.Repositories.IBlockRepository>());
            b.RegisterInstance(Substitute.For<IShareRepository>());
        });
        nonce.Next().Returns("00000001");
    }

    public void Dispose() { cache.Dispose(); scope.Dispose(); }

    private T Pool<T>() where T : PoolBase => (T) Activator.CreateInstance(typeof(T), scope, jsonSerializerSettings,
        Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
        clock, bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), cache));

    private static PoolConfig Config(CoinTemplate template, double difficulty, int port = 1234) => new()
    {
        Id = "wire-target", Template = template, EnableInternalStratum = true,
        Ports = new() { [port] = new PoolEndpoint { Difficulty = difficulty } },
    };

    [Theory]
    [InlineData("firo", "firo", true, 1)]
    [InlineData("kiirocoin", "kiiro", true, 1)]
    [InlineData("realichain", "realichain", true, 1)]
    [InlineData("telestai", "telestai", false, 1)]
    [InlineData("ravencoin", "progpow", false, 1)]
    [InlineData("kiirocoin", "kiiro", true, 1.5)]
    public async Task ProgpowSubscriptionAdvertisesTheConcreteValidatorsBoundary(string coin, string jobFamily, bool firoUnit, double multiplier)
    {
        var pool = Pool<ProgpowPool>();
        var template = (ProgpowCoinTemplate) ModuleInitializer.CoinTemplates[coin];
        if(multiplier != 1)
            template = new ProgpowCoinTemplate { Name = template.Name, Symbol = template.Symbol, ComponentContext = scope,
                Progpower = template.Progpower, ShareMultiplier = multiplier };
        var manager = new ProgpowJobManager(scope, clock, bus, nonce);
        var source = JobNotificationSnapshotTests.CreateProgpowJob(jobFamily);
        Assert.Equal(ProgpowJobManager.CreateJob(template.Symbol).GetType(), source.GetType());
        var verifier = new BoundaryCache();
        Set(source, "progpowHasher", verifier);
        Set(source, "blockTargetValue", uint256.One); // ordinary share, not a block submission
        Set(source, "shareMultiplier", multiplier);
        CandidateShareCredit.Initialize(source);
        Set(manager, "currentJob", source);
        Set(pool, "manager", manager);
        var unit = firoUnit ? (BigInteger) 65535 << 208 : (BigInteger) 255 << 216;
        if(multiplier == 1.5)
            unit = unit * 3 / 2;

        await Subscribe(pool, template, 2, (worker, target, notify) =>
        {
            Assert.Equal(ProgpowStratumMethods.SetDifficulty, (string) target["method"]);
            var hex = (string) target["params"][0];
            WireTargetTests.AssertTarget(unit, 2, hex);
            Assert.Equal(hex, (string) notify["params"][3]);
            Assert.Equal((double) unit, worker.Context.WireTargetMaximumDifficulty);
            var issued = worker.ContextAs<ProgpowWorkerContext>().GetJob((string) notify["params"][0]);
            verifier.Hash = Convert.FromHexString(hex);
            var boundary = new BigInteger(verifier.Hash, isUnsigned: true, isBigEndian: true);
            // Check the score itself: the normal 1% share tolerance could hide a wrong numerator.
            Assert.Equal(2d, issued.Job.ScoreHash(boundary));
            var (share, _) = issued.ProcessShare(LogManager.GetCurrentClassLogger(), worker,
                "0000000100000000", (string) notify["params"][1], new string('0', 64));
            Assert.False(share.IsBlockCandidate);
            Assert.Equal(2d / multiplier, share.Difficulty);
        });
    }

    // Stand-in only for the hash kernel output, not proof-of-work conformance.
    private sealed class BoundaryCache : IProgpowCache
    {
        public byte[] Hash;
        public byte[] SeedHash { get; set; } = new byte[32];
        public bool Compute(ILogger logger, int height, byte[] header, ulong nonceValue, out byte[] mix, out byte[] result)
        {
            mix = new byte[32];
            result = (byte[]) Hash.Clone();
            return true;
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData("kiirocoin", true)]
    [InlineData("realichain", true)]
    [InlineData("ravencoin", false)]
    [InlineData("ergo", true)]
    public void KnownUnitCheckedDuringPoolConfigure(string coin, bool wide)
    {
        PoolBase pool = coin == "ergo" ? Pool<ErgoPool>() : Pool<ProgpowPool>();
        var maximum = wide ? Math.ScaleB(65535d, 208) : Math.ScaleB(255d, 216);
        CheckBounds(ModuleInitializer.CoinTemplates[coin], maximum, config => pool.Configure(config, new ClusterConfig()));
    }

    private static EquihashCoinTemplate TwoNetworks() => new()
    {
        Symbol = "ZEC", UsesZCashAddressFormat = false,
        Networks = new() { ["main"] = Chain("ffff"), ["test"] = Chain("ff") }
    };

    private static EquihashCoinTemplate.EquihashNetworkParams Chain(string hex) => new()
    {
        Diff1 = hex, Solver = JObject.Parse("""{"hash":"equihash","args":[200,9,"ZcashPoW"]}""")
    };

    private sealed class ChainManager(IComponentContext ctx, IMasterClock clock, IMessageBus bus, IExtraNonceProvider nonce)
        : EquihashJobManager(ctx, clock, bus, nonce)
    {
        protected override void ConfigureDaemons() { }
        internal void Identify(Network selected) { network = selected; PostChainIdentifyConfigure(); }
    }

    [Theory]
    [InlineData(false, 65535)]
    [InlineData(true, 255)]
    public void EquihashChecksTheIdentifiedNetworkBeforeServingWorkers(bool testnet, int maximum)
    {
        var coin = TwoNetworks();
        CheckBounds(coin, maximum, config =>
        {
            var manager = new ChainManager(scope, clock, bus, nonce);
            manager.Configure(config, new ClusterConfig());
            manager.Identify(testnet ? Network.TestNet : Network.Main);
        });
    }

    private static void CheckBounds(CoinTemplate coin, double maximum, Action<PoolConfig> configure)
    {
        var config = Config(coin, maximum);
        var endpoint = config.Ports[1234];
        endpoint.VarDiff = new VarDiffConfig { MinDiff = maximum, MaxDiff = maximum };
        configure(config);
        foreach(var invalid in new[] { 0, double.NaN, double.PositiveInfinity, Math.BitIncrement(maximum) })
        {
            endpoint.Difficulty = invalid;
            Reject();
            endpoint.Difficulty = maximum;
            endpoint.VarDiff.MinDiff = invalid;
            endpoint.VarDiff.MaxDiff = null;
            Reject();
            endpoint.VarDiff.MinDiff = 1;
            endpoint.VarDiff.MaxDiff = invalid;
            Reject();
            endpoint.VarDiff.MaxDiff = maximum;
        }
        void Reject() => Assert.Equal(config.Id, Assert.Throws<TrustedPoolStartupException>(() => configure(config)).PoolId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectedNetworkOrErgoMaximumPublishesTargetOne(bool equihash)
    {
        PoolBase pool;
        CoinTemplate coin;
        object manager, job;
        double maximum;
        if(equihash)
        {
            pool = Pool<EquihashPool>();
            coin = TwoNetworks();
            maximum = 255;
            var m = new ChainManager(scope, clock, bus, nonce);
            m.Configure(Config(coin, maximum), new ClusterConfig());
            m.Identify(Network.TestNet);
            manager = m;
            job = new EquihashJob();
        }
        else
        {
            pool = Pool<ErgoPool>();
            coin = ModuleInitializer.CoinTemplates["ergo"];
            maximum = Math.ScaleB(65535d, 208);
            manager = new ErgoJobManager(scope, bus, clock, nonce);
            job = new ErgoJob();
        }
        Set(job, "JobId", "boundary");
        Set(job, "jobParams", new object[] { "boundary", "", "", "", "", "", null, false });
        ConfigurePolicy(job);
        Set(manager, "currentJob", job);
        Set(pool, "manager", manager);
        await Subscribe(pool, coin, maximum, (worker, target, notify) =>
        {
            Assert.Equal(maximum, worker.Context.WireTargetMaximumDifficulty);
            Assert.Equal("boundary", (string) notify["params"][0]);
            if(equihash)
            {
                Assert.Equal(EquihashStratumMethods.SetTarget, (string) target["method"]);
                Assert.Equal(new string('0', 63) + "1", (string) target["params"][0]);
            }
            else
                Assert.Equal("1", (string) notify["params"][6]);
        });
    }

    private async Task Subscribe(PoolBase pool, CoinTemplate coin, double difficulty, Action<StratumConnection, JObject, JObject> check)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var ep = (IPEndPoint) listener.LocalEndpoint;
        var config = Config(coin, difficulty, ep.Port);
        pool.Configure(config, new ClusterConfig());
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(ep).WaitAsync(Timeout);
        using var socket = await listener.AcceptSocketAsync().WaitAsync(Timeout);
        var worker = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, "target-boundary", false);
        typeof(PoolBase).GetMethod("OnConnect", Instance).Invoke(pool, new object[] { worker, ep });
        // Model prior address validation; exercise the real subscription, first assignment, and TCP serializer.
        worker.Context.AuthorizeIdentity("miner", "rig");
        var onRequest = typeof(StratumServer).GetMethod("OnRequestAsync", Instance, null,
            new[] { typeof(StratumConnection), typeof(JsonRpcRequest), typeof(CancellationToken) }, null)
            .CreateDelegate<Func<StratumConnection, JsonRpcRequest, CancellationToken, Task>>(pool);
        using var stop = new CancellationTokenSource();
        var dispatch = worker.DispatchAsync(socket, stop.Token, new StratumEndpoint(ep, config.Ports[ep.Port]),
            (IPEndPoint) socket.RemoteEndPoint, null, onRequest, _ => { }, (_, _) => { });
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
            await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"mining.subscribe\",\"params\":[\"miner\"]}\n")).AsTask().WaitAsync(Timeout);
            async Task<JObject> Read() => JObject.Parse(await reader.ReadLineAsync().WaitAsync(Timeout));
            Assert.Equal(1, (int) (await Read())["id"]);
            var target = await Read();
            var notify = await Read();
            Assert.Equal("mining.notify", (string) notify["method"]);
            check(worker, target, notify);
        }
        finally { stop.Cancel(); await dispatch.WaitAsync(Timeout); }
    }
}
