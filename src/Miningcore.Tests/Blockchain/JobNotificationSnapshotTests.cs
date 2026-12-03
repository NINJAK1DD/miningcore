using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.Equihash;
using Miningcore.Blockchain.Equihash.Custom.BitcoinGold;
using Miningcore.Blockchain.Equihash.Custom.Veruscoin;
using Miningcore.Blockchain.Ergo;
using Miningcore.Blockchain.Progpow;
using Miningcore.Blockchain.Progpow.Custom.Firo;
using Miningcore.Blockchain.Progpow.Custom.Kiiro;
using Miningcore.Blockchain.Progpow.Custom.Realichain;
using Miningcore.Blockchain.Progpow.Custom.Telestai;
using Miningcore.Blockchain.Satoshicash;
using Miningcore.Blockchain.Warthog;
using Miningcore.Blockchain.Xelis;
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
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain;

public class JobNotificationSnapshotTests : TestBase
{
    public static IEnumerable<object[]> ArrayCases()
    {
        foreach(var family in new[] { "equihash", "bitcoin-gold", "verus", "xelis", "warthog", "ergo" })
        foreach(var clean in new[] { true, false })
            yield return new object[] { family, clean };
    }

    [Theory]
    [MemberData(nameof(ArrayCases))]
    public void ArrayNotification_DeferredSerializationAndCallerMutationAreIsolated(string family, bool clean)
    {
        var (get, template, flagIndex, _) = CreateArrayJob(family);
        var expected = (object[]) template.Clone();
        expected[flagIndex] = clean;
        var expectedJson = JsonConvert.SerializeObject(expected);
        var originalCache = JsonConvert.SerializeObject(template);
        var first = get(clean);
        var second = get(!clean);
        // The later call is intentionally discarded to exercise retained snapshots.
        _ = get(clean);
        Assert.Equal(expectedJson, JsonConvert.SerializeObject(first));
        Assert.Equal(!clean, second[flagIndex]);
        Assert.NotSame(first, second);

        Array.Fill(second, "caller-modified");
        Assert.Equal(expectedJson, JsonConvert.SerializeObject(first));
        Assert.Equal(expectedJson, JsonConvert.SerializeObject(get(clean)));
        Assert.Equal(originalCache, JsonConvert.SerializeObject(template));
        for(var i = 0; i < first.Length; i++)
        {
            if(i != flagIndex)
                Assert.Same(template[i], first[i]);
        }
    }

    [Theory]
    [MemberData(nameof(ArrayCases))]
    public void ArrayNotification_ParallelCallsRetainEachRequestedFlag(string family, bool clean)
    {
        var (get, _, flagIndex, _) = CreateArrayJob(family);
        var results = new object[128][];
        Parallel.For(0, results.Length, i => results[i] = get(i % 2 == 0 ? clean : !clean));
        Assert.Equal(results.Length, results.Distinct(ReferenceEqualityComparer.Instance).Count());
        for(var i = 0; i < results.Length; i++)
            Assert.Equal(i % 2 == 0 ? clean : !clean, results[i][flagIndex]);
    }

    [Theory]
    [InlineData("progpow", true)]
    [InlineData("progpow", false)]
    [InlineData("firo", true)]
    [InlineData("firo", false)]
    [InlineData("kiiro", true)]
    [InlineData("kiiro", false)]
    [InlineData("realichain", true)]
    [InlineData("realichain", false)]
    [InlineData("telestai", true)]
    [InlineData("telestai", false)]
    public void ProgpowNotification_BaseAndDerivedCallsUseIndependentTypedSnapshots(string family, bool clean)
    {
        var job = CreateProgpowJob(family);
        BitcoinJob baseReference = job;
        var first = Assert.IsType<ProgpowJobParams>(baseReference.GetJobParams(clean));
        var second = Assert.IsType<ProgpowJobParams>(job.GetJobParams(!clean));
        Assert.NotSame(first, second);
        Assert.Equal(clean, first.CleanJobs);
        Assert.Equal(!clean, second.CleanJobs);
        Assert.Equal(101ul, first.Height);
        second.CleanJobs = clean;
        Assert.Equal(!clean, Assert.IsType<ProgpowJobParams>(baseReference.GetJobParams(!clean)).CleanJobs);

        var results = new ProgpowJobParams[128];
        Parallel.For(0, results.Length, i => results[i] = Assert.IsType<ProgpowJobParams>(
            baseReference.GetJobParams(i % 2 == 0)));
        Assert.Equal(results.Length, results.Distinct(ReferenceEqualityComparer.Instance).Count());
        for(var i = 0; i < results.Length; i++)
        {
            Assert.Equal(i % 2 == 0, results[i].CleanJobs);
            Assert.Equal(101ul, results[i].Height);
        }
    }

    internal static ProgpowJob CreateProgpowJob(string family, uint height = 101, char parent = '0', string id = "progpow-snapshot")
    {
        ProgpowJob job = family switch
        {
            "firo" => new FiroJob(),
            "kiiro" => new KiiroJob(),
            "realichain" => new RealichainJob(),
            "telestai" => new TelestaiJob(),
            _ => new ProgpowJob(),
        };
        var bitcoin = Assert.IsType<BitcoinTemplate>(ModuleInitializer.CoinTemplates["bitcoin"]);
        var block = new BlockTemplate
        {
            Version = 0x20000000,
            PreviousBlockhash = new string(parent, 64),
            CoinbaseValue = 5_000_000_000,
            Target = "7" + new string('f', 63),
            CurTime = 1_700_000_000,
            Bits = "207fffff",
            Height = height,
            Transactions = Array.Empty<BitcoinBlockTransaction>(),
        };
        var hasher = Substitute.For<IProgpowCache>();
        hasher.SeedHash.Returns(new byte[32]);
        job.Init(block, id, new PoolConfig
        {
            Coin = "snapshot",
            Template = ModuleInitializer.CoinTemplates["ravencoin"],
        }, null, new ClusterConfig(), MockMasterClock.FromTicks(
            DateTimeOffset.FromUnixTimeSeconds(block.CurTime).UtcTicks),
            new KeyId(new byte[20]), Network.RegTest, false, bitcoin.ShareMultiplier,
            bitcoin.CoinbaseHasherValue, bitcoin.HeaderHasherValue, bitcoin.BlockHasherValue,
            hasher);

        return job;
    }

    public static IEnumerable<object[]> DifficultyCases()
    {
        foreach(var family in new[] { "equihash", "verus", "xelis", "warthog", "ergo", "satoshicash" })
        foreach(bool? broadcast in new bool?[] { null, true, false })
            yield return new object[] { family, broadcast };
    }

    [Theory]
    [MemberData(nameof(DifficultyCases))]
    public async Task DifficultyUpdate_PreservesWorkAndWorkerTargetsWithoutDependingOnBroadcast(
        string family, bool? broadcast)
    {
        // Exercise actual pool issuance and queueing with a ready manager job,
        // including the interval before the pool has received its first broadcast.
        var (_, template, flagIndex, job) = CreateArrayJob(family);
        Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests.ConfigurePolicy(job);
        var (poolType, managerType, contextType) = family switch
        {
            "equihash" or "verus" => (typeof(EquihashPool), typeof(EquihashJobManager), typeof(EquihashWorkerContext)),
            "xelis" => (typeof(XelisPool), typeof(XelisJobManager), typeof(XelisWorkerContext)),
            "warthog" => (typeof(WarthogPool), typeof(WarthogJobManager), typeof(WarthogWorkerContext)),
            "ergo" => (typeof(ErgoPool), typeof(ErgoJobManager), typeof(ErgoWorkerContext)),
            _ => (typeof(SatoshicashPool), typeof(SatoshicashJobManager), typeof(SatoshicashWorkerContext)),
        };
        var clock = MockMasterClock.FromTicks(DateTime.UtcNow.Ticks);
        var streams = container.Resolve<RecyclableMemoryStreamManager>();
        using var scope = container.BeginLifetimeScope(builder =>
        {
            builder.RegisterInstance(Substitute.For<IHttpClientFactory>());
            builder.RegisterInstance(Substitute.For<Miningcore.Persistence.Repositories.IBlockRepository>());
            builder.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var manager = scope.Resolve(managerType,
            new TypedParameter(typeof(IExtraNonceProvider), Substitute.For<IExtraNonceProvider>()));
        FindField(managerType, "currentJob").SetValue(manager, job);
        if(manager is EquihashJobManager)
        {
            var zcash = Assert.IsType<EquihashCoinTemplate>(ModuleInitializer.CoinTemplates["zcash"]);
            FindProperty(typeof(EquihashJobManager), nameof(EquihashJobManager.ChainConfig))
                .SetValue(manager, zcash.GetNetwork(ChainName.Mainnet));
        }

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var nicehash = new NicehashService(Substitute.For<IHttpClientFactory>(), memoryCache);
        var pool = CreatePool(family, scope, clock, streams, nicehash);
        FindField(poolType, "manager").SetValue(pool, manager);
        if(manager is EquihashJobManager)
            FindField(poolType, "coin").SetValue(pool,
                new EquihashCoinTemplate { Symbol = family == "verus" ? "VRSC" : "ZEC" });
        object[] broadcastParams = null;
        if(broadcast.HasValue)
        {
            broadcastParams = (object[]) template.Clone();
            broadcastParams[flagIndex] = broadcast.Value;
            await (Task) FindMethod(poolType, "OnNewJobAsync",
                family == "ergo" ? typeof(object[]) : typeof(object)).Invoke(pool, new object[] { broadcastParams });
        }
        var originalCache = JsonConvert.SerializeObject(template);
        var originalBroadcast = JsonConvert.SerializeObject(broadcastParams);
        var update = FindMethod(poolType, "OnVarDiffUpdateAsync", typeof(StratumConnection), typeof(double), typeof(CancellationToken));
        var snapshots = new List<object[]>();

        foreach(var difficulty in new[] { 2d, 4d })
        {
            var context = (WorkerContextBase) Activator.CreateInstance(contextType);
            context.Init(1, null, clock);
            var connection = new StratumConnection(NLog.LogManager.GetCurrentClassLogger(),
                streams, clock, "difficulty-snapshot", false);
            connection.SetContext(context);
            await (Task) update.Invoke(pool, new object[] { connection, difficulty, CancellationToken.None });
            Assert.Equal(difficulty, context.Difficulty);

            Assert.True(connection.TryReceiveQueuedMessage(out var difficultyMessage));
            Assert.True(connection.TryReceiveQueuedMessage(out var jobMessage));
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            var diff = Assert.IsType<JsonRpcRequest<object[]>>(difficultyMessage);
            Assert.Equal(family is "equihash" or "verus" ? EquihashStratumMethods.SetTarget :
                BitcoinStratumMethods.SetDifficulty, diff.Method);
            // Ergo's factory is array-typed; the other pools expose object.
            var (method, parameters) = jobMessage switch
            {
                JsonRpcRequest<object[]> notify => (notify.Method, notify.Params),
                JsonRpcRequest<object> notify => (notify.Method, notify.Params),
                _ => throw new InvalidOperationException("Unexpected queued job notification"),
            };
            Assert.Equal(BitcoinStratumMethods.MiningNotify, method);
            var snapshot = Assert.IsType<object[]>(parameters);
            // These are fresh workers: for tip-aware publishers the reissue is their first work.
            Assert.Equal(family is "equihash" or "verus" or "ergo" or "satoshicash", Assert.IsType<bool>(snapshot[flagIndex]));
            Assert.NotSame(template, snapshot);
            if(family == "ergo")
            {
                Assert.Equal((BitcoinConstants.Diff1 / (int) difficulty).ToString(), snapshot[6]);
                Assert.Null(template[6]);
            }
            if(family == "verus")
                Assert.Equal("solution", snapshot[^1]);
            snapshots.Add(snapshot);
        }

        Assert.NotSame(snapshots[0], snapshots[1]);
        var firstJson = JsonConvert.SerializeObject(snapshots[0]);
        Array.Fill(snapshots[1], "other-worker-mutation");
        Assert.Equal(firstJson, JsonConvert.SerializeObject(snapshots[0]));
        Assert.Equal(originalCache, JsonConvert.SerializeObject(template));
        Assert.Equal(originalBroadcast, JsonConvert.SerializeObject(broadcastParams));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProgpowSubscribe_InitialWorkIsCleanRegardlessOfPriorBroadcast(bool? broadcast)
    {
        var job = CreateProgpowJob("progpow");
        var clock = MockMasterClock.FromTicks(DateTime.UtcNow.Ticks);
        var streams = container.Resolve<RecyclableMemoryStreamManager>();
        using var scope = container.BeginLifetimeScope(builder =>
        {
            builder.RegisterInstance(Substitute.For<Miningcore.Persistence.Repositories.IBlockRepository>());
            builder.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var extraNonce = Substitute.For<IExtraNonceProvider>();
        extraNonce.Next().Returns("00000001");
        var manager = new ProgpowJobManager(scope, clock, Substitute.For<IMessageBus>(), extraNonce);
        FindField(typeof(ProgpowJobManager), "currentJob").SetValue(manager, job);
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var pool = CreatePool("progpow", scope, clock, streams,
            new NicehashService(Substitute.For<IHttpClientFactory>(), memoryCache));
        FindField(typeof(ProgpowPool), "manager").SetValue(pool, manager);
        FindField(typeof(ProgpowPool), "coin").SetValue(pool, ModuleInitializer.CoinTemplates["ravencoin"]);
        FindField(typeof(PoolBase), "poolConfig").SetValue(pool, new PoolConfig());
        if(broadcast.HasValue)
            await (Task) FindMethod(typeof(ProgpowPool), "OnNewJobAsync", typeof(object))
                .Invoke(pool, new[] { job.GetJobParams(broadcast.Value) });

        var context = new ProgpowWorkerContext();
        context.Init(1, null, clock);
        var connection = new StratumConnection(NLog.LogManager.GetCurrentClassLogger(),
            streams, clock, "progpow-subscribe", false);
        connection.SetContext(context);
        var request = new Timestamped<JsonRpcRequest>(
            new JsonRpcRequest(BitcoinStratumMethods.Subscribe, new[] { "test-miner" }, 1), DateTimeOffset.UtcNow);
        await (Task) FindMethod(typeof(ProgpowPool), "OnSubscribeAsync",
            typeof(StratumConnection), typeof(Timestamped<JsonRpcRequest>), typeof(CancellationToken)).Invoke(pool, new object[] { connection, request, CancellationToken.None });

        Assert.True(context.IsSubscribed);
        Assert.True(connection.TryReceiveQueuedMessage(out var response));
        Assert.Equal(1, Assert.IsType<JsonRpcResponse<object[]>>(response).Id);
        Assert.True(connection.TryReceiveQueuedMessage(out var difficulty));
        Assert.Equal(ProgpowStratumMethods.SetDifficulty, Assert.IsType<JsonRpcRequest<object[]>>(difficulty).Method);
        Assert.True(connection.TryReceiveQueuedMessage(out var message));
        var notification = Assert.IsType<JsonRpcRequest<object>>(message);
        Assert.Equal(ProgpowStratumMethods.MiningNotify, notification.Method);
        var snapshot = Assert.IsType<object[]>(notification.Params);
        Assert.Equal(7, snapshot.Length);
        Assert.True(Assert.IsType<bool>(snapshot[4]));
        Assert.Equal(64, Assert.IsType<string>(snapshot[1]).Length);
        Assert.Equal(new string('0', 64), snapshot[2]);
        Assert.Equal(101u, snapshot[5]);
        Assert.Equal("207fffff", snapshot[6]);
        Assert.False(connection.TryReceiveQueuedMessage(out _));

        // A subsequent difficulty update still preserves the subscribed work.
        var initialJson = JsonConvert.SerializeObject(snapshot);
        await (Task) FindMethod(typeof(ProgpowPool), "OnVarDiffUpdateAsync",
            typeof(StratumConnection), typeof(double), typeof(CancellationToken))
            .Invoke(pool, new object[] { connection, 2d, CancellationToken.None });
        Assert.True(connection.TryReceiveQueuedMessage(out _));
        Assert.True(connection.TryReceiveQueuedMessage(out var update));
        var updated = Assert.IsType<object[]>(Assert.IsType<JsonRpcRequest<object>>(update).Params);
        Assert.False(Assert.IsType<bool>(updated[4]));
        Assert.NotSame(snapshot, updated);
        Assert.Equal(initialJson, JsonConvert.SerializeObject(snapshot));
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    [Fact]
    public async Task ProgpowQueuedBroadcast_CleansNewHeightAndSameHeightReorgButNotSameTipRefresh()
    {
        var clock = MockMasterClock.FromTicks(DateTime.UtcNow.Ticks);
        var streams = container.Resolve<RecyclableMemoryStreamManager>();
        using var scope = container.BeginLifetimeScope(builder =>
        {
            builder.RegisterInstance(Substitute.For<Miningcore.Persistence.Repositories.IBlockRepository>());
            builder.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var manager = new ProgpowJobManager(scope, clock, Substitute.For<IMessageBus>(), Substitute.For<IExtraNonceProvider>());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var pool = CreatePool("progpow", scope, clock, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), cache));
        FindField(typeof(ProgpowPool), "manager").SetValue(pool, manager);
        FindField(typeof(ProgpowPool), "coin").SetValue(pool, ModuleInitializer.CoinTemplates["ravencoin"]);
        FindField(typeof(PoolBase), "poolConfig").SetValue(pool, new PoolConfig());
        var worker = new ProgpowWorkerContext();
        worker.Init(1, null, clock);
        worker.ExtraNonce1 = "00000001";
        worker.IsSubscribed = worker.IsAuthorized = true;
        var connection = new StratumConnection(NLog.LogManager.GetCurrentClassLogger(), streams, clock, "queued-progpow", false) { IsAlive = true };
        connection.SetContext(worker);
        FindMethod(typeof(StratumServer), "RegisterConnection", typeof(StratumConnection)).Invoke(pool, new object[] { connection });

        var current = FindField(typeof(ProgpowJobManager), "currentJob");
        var fanout = FindMethod(typeof(ProgpowPool), "OnNewJobAsync", typeof(object));
        var timeout = TimeSpan.FromSeconds(5);
        var a = CreateProgpowJob("progpow");
        var b = CreateProgpowJob("progpow", 102, '1', "new");
        var refresh = CreateProgpowJob("progpow", 102, '1', "refresh");
        var reorg = CreateProgpowJob("progpow", 102, '2', "reorg");
        current.SetValue(manager, a);
        await Issue(a.GetJobParams(true), a, true);
        await Issue(a.GetJobParams(false), b, true);
        await Issue(b.GetJobParams(true), refresh, false);
        await Issue(refresh.GetJobParams(false), reorg, true);

        async Task Issue(object notice, ProgpowJob selected, bool clean)
        {
            Assert.True(await worker.AssignmentGate.WaitAsync(timeout));
            Task queued;
            try
            {
                queued = (Task) fanout.Invoke(pool, new[] { notice });
                Assert.False(queued.IsCompleted);
                current.SetValue(manager, selected);
            }
            finally { worker.AssignmentGate.Release(); }
            await queued.WaitAsync(timeout);
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var notify = Assert.IsType<JsonRpcRequest<object>>(message);
            Assert.Equal(ProgpowStratumMethods.MiningNotify, notify.Method);
            var args = Assert.IsType<object[]>(notify.Params);
            var issued = worker.GetJob(Assert.IsType<string>(args[0]));
            Assert.Same(selected, issued.Job);
            selected.PrepareWorkerJob(new ProgpowWorkerJob(issued.Id, worker.ExtraNonce1), out var header);
            Assert.Equal(header, args[1]);
            Assert.Equal(clean, args[4]);
            Assert.Equal(selected.BlockTemplate.Height, args[5]);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
        }
    }

    [Theory]
    [InlineData("equihash")]
    [InlineData("verus")]
    [InlineData("ergo")]
    [InlineData("satoshicash")]
    public async Task QueuedBroadcastAndDifficultyReissue_CleanOnlyTheFirstJobForEachTip(string family)
    {
        (Type managerType, WorkerContextBase worker) = family switch
        {
            "ergo" => (typeof(ErgoJobManager), (WorkerContextBase) new ErgoWorkerContext()),
            "satoshicash" => (typeof(SatoshicashJobManager), (WorkerContextBase) new SatoshicashWorkerContext()),
            _ => (typeof(EquihashJobManager), (WorkerContextBase) new EquihashWorkerContext()),
        };
        var clock = MockMasterClock.FromTicks(DateTime.UtcNow.Ticks);
        var streams = container.Resolve<RecyclableMemoryStreamManager>();
        using var scope = container.BeginLifetimeScope(builder =>
        {
            builder.RegisterInstance(Substitute.For<IHttpClientFactory>());
            builder.RegisterInstance(Substitute.For<Miningcore.Persistence.Repositories.IBlockRepository>());
            builder.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var manager = scope.Resolve(managerType, new TypedParameter(typeof(IExtraNonceProvider), Substitute.For<IExtraNonceProvider>()));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var pool = CreatePool(family, scope, clock, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), cache));
        var poolType = pool.GetType();
        FindField(poolType, "manager").SetValue(pool, manager);
        FindField(typeof(PoolBase), "poolConfig").SetValue(pool, new PoolConfig());
        if(manager is EquihashJobManager)
        {
            var zcash = Assert.IsType<EquihashCoinTemplate>(ModuleInitializer.CoinTemplates["zcash"]);
            FindProperty(managerType, nameof(EquihashJobManager.ChainConfig)).SetValue(manager, zcash.GetNetwork(ChainName.Mainnet));
            FindField(poolType, "coin").SetValue(pool, new EquihashCoinTemplate { Symbol = family == "verus" ? "VRSC" : "ZEC" });
        }

        worker.Init(1, null, clock);
        worker.IsSubscribed = worker.IsAuthorized = true;
        var connection = new StratumConnection(NLog.LogManager.GetCurrentClassLogger(), streams, clock, "queued-tip", false) { IsAlive = true };
        connection.SetContext(worker);
        FindMethod(typeof(StratumServer), "RegisterConnection", typeof(StratumConnection)).Invoke(pool, new object[] { connection });
        var current = FindField(managerType, "currentJob");
        var fanout = FindMethod(poolType, "OnNewJobAsync", family == "ergo" ? typeof(object[]) : typeof(object));
        var update = FindMethod(poolType, "OnVarDiffUpdateAsync", typeof(StratumConnection), typeof(double), typeof(CancellationToken));
        var timeout = TimeSpan.FromSeconds(5);

        var a = Template("A", 101, 'a');
        var b = Template("B", 102, 'a'); // Height alone advances.
        var refresh = Template("refresh", 102, 'a'); // New job ID, same tip.
        var reorg = Template("reorg", 102, 'b'); // Different parent (Ergo: different Msg) at the same height.
        current.SetValue(manager, a.Job);
        await Broadcast(a.Get(false), a.Job, true);
        await Broadcast(a.Get(false), b.Job, true);      // First wire job for B, from a stale refresh.
        await Broadcast(b.Get(true), refresh.Job, false); // Delayed new-tip event cannot clean B twice.

        current.SetValue(manager, reorg.Job);
        var firstId = await Retarget(2, reorg.Job, true);
        var nextId = await Retarget(4, reorg.Job, false);
        Assert.NotEqual(firstId, nextId);
        await Broadcast(reorg.Get(true), reorg.Job, false);

        (object Job, Func<bool, object[]> Get) Template(string id, uint height, char tip)
        {
            var identity = new string(tip, 64);
            if(family == "ergo")
            {
                var job = new ErgoJob();
                job.Init(new WorkMessage { Height = height, Msg = identity, B = 1000000 }, 2, 4, id);
                return (job, job.GetJobParams);
            }

            var (get, wire, _, source) = CreateArrayJob(family);
            BlockTemplate block = source is EquihashJob ? new Miningcore.Blockchain.Equihash.DaemonResponses.EquihashBlockTemplate() : new BlockTemplate();
            block.Height = height;
            block.PreviousBlockhash = identity;
            Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests.Set(source, "BlockTemplate", block);
            Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests.Set(source, "JobId", id);
            Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests.ConfigurePolicy(source);
            wire[0] = id;
            return (source, get);
        }

        async Task Broadcast(object[] notice, object selected, bool clean)
        {
            Assert.True(await worker.AssignmentGate.WaitAsync(timeout));
            Task queued;
            try
            {
                queued = (Task) fanout.Invoke(pool, new object[] { notice });
                Assert.False(queued.IsCompleted);
                current.SetValue(manager, selected);
            }
            finally { worker.AssignmentGate.Release(); }
            await queued.WaitAsync(timeout);
            ReadJob(selected, clean, expectDifficulty: family == "ergo");
        }

        async Task<string> Retarget(double difficulty, object selected, bool clean)
        {
            Assert.True(await worker.AssignmentGate.WaitAsync(timeout));
            try
            {
                await ((Task) update.Invoke(pool, new object[] { connection, difficulty, CancellationToken.None })).WaitAsync(timeout);
            }
            finally { worker.AssignmentGate.Release(); }
            return ReadJob(selected, clean, expectDifficulty: true);
        }

        string ReadJob(object selected, bool clean, bool expectDifficulty)
        {
            if(expectDifficulty)
            {
                Assert.True(connection.TryReceiveQueuedMessage(out var diff));
                Assert.Equal(worker is EquihashWorkerContext ? EquihashStratumMethods.SetTarget : BitcoinStratumMethods.SetDifficulty,
                    Assert.IsType<JsonRpcRequest<object[]>>(diff).Method);
            }
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var (method, args) = message switch
            {
                JsonRpcRequest<object[]> notify => (notify.Method, (object[]) notify.Params),
                JsonRpcRequest<object> notify => (notify.Method, (object[]) notify.Params),
                _ => throw new InvalidOperationException("Expected a job notification"),
            };
            Assert.Equal(BitcoinStratumMethods.MiningNotify, method);
            var id = Assert.IsType<string>(args[0]);
            object issued = worker switch
            {
                ErgoWorkerContext ergo => ergo.GetJob(id),
                EquihashWorkerContext eq => eq.GetJob(id),
                SatoshicashWorkerContext scash => scash.GetJob(id),
                _ => throw new InvalidOperationException(),
            };
            Assert.NotNull(issued);
            var block = FindProperty(selected.GetType(), "BlockTemplate");
            Assert.Same(block.GetValue(selected), block.GetValue(issued));
            Assert.Equal(clean, Assert.IsType<bool>(args[family == "verus" ? ^2 : ^1]));
            if(family == "verus")
                Assert.Equal("solution", args[^1]);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            return id;
        }
    }

    private PoolBase CreatePool(string family, IComponentContext scope, IMasterClock clock,
        RecyclableMemoryStreamManager streams, NicehashService nicehash)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var stats = Substitute.For<IStatsRepository>();
        var mapper = container.Resolve<IMapper>();
        var bus = Substitute.For<IMessageBus>();
        // Explicit construction makes constructor changes compile-time failures.
        PoolBase pool = family switch
        {
            "equihash" or "verus" => new EquihashPool(scope, jsonSerializerSettings, cf, stats, mapper, clock, bus, streams, nicehash),
            "xelis" => new XelisPool(scope, jsonSerializerSettings, cf, stats, mapper, clock, bus, streams, nicehash),
            "warthog" => new WarthogPool(scope, jsonSerializerSettings, cf, stats, mapper, clock, bus, streams, nicehash),
            "ergo" => new ErgoPool(scope, jsonSerializerSettings, cf, stats, mapper, clock, bus, streams, nicehash),
            "satoshicash" => new SatoshicashPool(scope, jsonSerializerSettings, cf, stats, mapper, clock, bus, streams, nicehash),
            "progpow" => new ProgpowPool(scope, jsonSerializerSettings, cf, stats, mapper, clock, bus, streams, nicehash),
            _ => throw new ArgumentException($"Unknown pool fixture {family}", nameof(family)),
        };
        FindField(typeof(StratumServer), "logger").SetValue(pool, NLog.LogManager.GetCurrentClassLogger());
        return pool;
    }

    private static MethodInfo FindMethod(Type type, string name, params Type[] parameters) =>
        type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, null, parameters, null) ??
        throw new InvalidOperationException($"Test fixture method {type.Name}.{name} with the expected signature no longer exists");

    private static PropertyInfo FindProperty(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) ??
        throw new InvalidOperationException($"Test fixture property {type.Name}.{name} no longer exists");

    private static FieldInfo FindField(Type type, string name)
    {
        for(var current = type; current != null; current = current.BaseType)
        {
            var field = current.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if(field != null)
                return field;
        }
        throw new InvalidOperationException($"Test fixture field {type.Name}.{name} no longer exists");
    }

    internal static (Func<bool, object[]> Get, object[] Template, int FlagIndex, object Job) CreateArrayJob(string family)
    {
        if(family == "ergo")
        {
            var ergo = new ErgoJob();
            ergo.Init(new WorkMessage { Height = 101, Msg = "aabb", B = 1000000 }, 2, 4, "ergo-job");
            var cache = (object[]) FindField(typeof(ErgoJob), "jobParams").GetValue(ergo);
            return (ergo.GetJobParams, cache, 8, ergo);
        }

        // Seed only the notification cache so these boundary tests exercise the
        // production methods without a daemon, native solver or fabricated PoW.
        if(family is "equihash" or "bitcoin-gold" or "verus")
        {
            var cache = new object[] { "job", "version", "prev", "merkle", "reserved", "time", "bits", false };
            if(family == "verus")
            {
                // Verus initializes clean_jobs=true before its trailing solution.
                cache[^1] = true;
                cache = cache.Append("solution").ToArray();
            }
            EquihashJob job = family switch
            {
                "bitcoin-gold" => new BitcoinGoldSnapshotJob(cache),
                "verus" => new VeruscoinSnapshotJob(cache),
                _ => new EquihashSnapshotJob(cache),
            };
            return (clean => (object[]) job.GetJobParams(clean), cache, 7, job);
        }

        if(family == "xelis")
        {
            var cache = new object[] { "job", "time", "prev", "xel/v2", false };
            var job = new XelisSnapshotJob(cache);
            return (clean => (object[]) job.GetJobParams(clean), cache, 4, job);
        }

        if(family == "satoshicash")
        {
            var cache = new object[] { "job", "prev", "prefix", "suffix", Array.Empty<string>(), "version", "bits", "time", false };
            var job = new SatoshicashSnapshotJob(cache);
            return (clean => (object[]) job.GetJobParams(clean), cache, 8, job);
        }

        var warthogCache = new object[] { "job", "prev", "merkle", "version", "bits", "time", false };
        var warthog = new WarthogSnapshotJob(warthogCache);
        return (clean => (object[]) warthog.GetJobParams(clean), warthogCache, 6, warthog);
    }

    private sealed class SatoshicashSnapshotJob : SatoshicashJob
    {
        public SatoshicashSnapshotJob(object[] cache) => jobParams = cache;
    }

    private sealed class EquihashSnapshotJob : EquihashJob
    {
        public EquihashSnapshotJob(object[] cache) => jobParams = cache;
    }

    private sealed class BitcoinGoldSnapshotJob : BitcoinGoldJob
    {
        public BitcoinGoldSnapshotJob(object[] cache) => jobParams = cache;
    }

    private sealed class VeruscoinSnapshotJob : VeruscoinJob
    {
        public VeruscoinSnapshotJob(object[] cache) => jobParams = cache;
    }

    private sealed class XelisSnapshotJob : XelisJob
    {
        public XelisSnapshotJob(object[] cache) => jobParams = cache;
    }

    private sealed class WarthogSnapshotJob : WarthogJob
    {
        public WarthogSnapshotJob(object[] cache) => jobParams = cache;
    }
}
