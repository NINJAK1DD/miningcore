using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reactive;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Equihash;
using Miningcore.Blockchain.Ergo;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Miningcore.Time;
using NLog;
using NSubstitute;
using Xunit;
using static Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests;

namespace Miningcore.Tests.Blockchain;

public class EquihashErgoPublicationTests : TestBase
{
    [Theory]
    [InlineData("zcash", true, false, 1)]
    [InlineData("ergo", true, false, 1)]
    [InlineData("zcash", false, false, 1)]
    [InlineData("ergo", false, false, 1)]
    [InlineData("zcash", true, true, 1)]
    [InlineData("ergo", true, true, 1)]
    [InlineData("zcash", false, false, 16)]
    [InlineData("ergo", false, false, 16)]
    public Task SecondHandshakeRequestIssuesFirstUsableJobWithSelectedCeiling(string coin, bool authorizeFirst,
        bool staticHint, int floor) => Check(coin, authorizeFirst, staticHint, floor);

    [Theory]
    [InlineData("zcash", true)]
    [InlineData("ergo", true)]
    [InlineData("zcash", false)]
    [InlineData("ergo", false)]
    public Task FailureIssuingFirstJobPreservesSingleAckAndCloses(string coin, bool authorizeFirst) =>
        Check(coin, authorizeFirst, false, 1, failFirstJob: true);

    private async Task Check(string coin, bool authorizeFirst, bool staticHint, int floor, bool failFirstJob = false)
    {
        var eq = coin == "zcash";
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        var bus = Substitute.For<IMessageBus>();
        var nonce = Substitute.For<IExtraNonceProvider>();
        const string extraNonce = "0102";
        nonce.Next().Returns(extraNonce, "0304");
        using var scope = container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(Substitute.For<IBlockRepository>());
            b.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var streams = new RecyclableMemoryStreamManager();
        using var http = new HttpClient();
        var poolType = eq ? typeof(EquihashPool) : typeof(ErgoPool);
        var pool = (PoolBase) Activator.CreateInstance(eq ? poolType : typeof(OverridingErgoPool), scope, jsonSerializerSettings,
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            clock, bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), Substitute.For<IMemoryCache>()));
        var endpoint = new IPEndPoint(IPAddress.Loopback, 10101);
        var config = new PoolConfig
        {
            Id = coin, Template = ModuleInitializer.CoinTemplates[coin], EnableInternalStratum = true,
            Extra = new Dictionary<string, object> { ["z-address"] = "fixture" },
            Ports = new Dictionary<int, PoolEndpoint> { [endpoint.Port] = new()
                { Difficulty = 32, VarDiff = new VarDiffConfig { MinDiff = floor } } }
        };
        pool.Configure(config, new ClusterConfig());
        var sourceA = Template("A", 1024);
        object selected = sourceA;
        WorkerContextBase worker = null;
        var failure = new StratumException(StratumError.Other, "first assignment unavailable");
        object manager;
        var selections = 0;
        var chain = (config.Template as EquihashCoinTemplate)?.GetNetwork(NBitcoin.ChainName.Mainnet);
        if(eq)
        {
            var m = Substitute.For<EquihashJobManager>(scope, clock, bus, nonce);
            manager = m;
            Set(m, "ChainConfig", chain);
            m.ValidateAddressAsync("miner", Arg.Any<CancellationToken>()).Returns(true);
            m.GetJobForStratum().Returns(_ => (EquihashJob) Select());
        }
        else
        {
            var m = Substitute.For<ErgoJobManager>(scope, bus, clock, nonce);
            manager = m;
            var api = Substitute.For<ErgoClient>("http://fixture", http);
            api.CheckAddressValidityAsync("miner", Arg.Any<CancellationToken>()).Returns(new AddressValidity { IsValid = true });
            Set(m, "rpc", api);
            m.GetJobForStratum().Returns(_ => (ErgoJob) Select());
        }

        Set(manager, "currentJob", selected);
        Set(pool, "manager", manager);
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, coin, false) { IsAlive = true };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(PoolBase).GetMethod("OnConnect", flags).Invoke(pool, new object[] { connection, endpoint });
        typeof(StratumServer).GetMethod("RegisterConnection", flags).Invoke(pool, new object[] { connection });
        worker = connection.Context;
        var policy = worker.AfterApplyPendingDifficulty;
        Assert.NotNull(policy);
        var applied = new List<double?>();
        worker.AfterApplyPendingDifficulty = () => { policy(); applied.Add(worker.SelectedCandidateLimit); };

        await Request(authorizeFirst);
        ReadAck(authorizeFirst);
        Assert.Equal(authorizeFirst, worker.IsAuthorized);
        Assert.Equal(!authorizeFirst, worker.IsSubscribed);
        Assert.False(connection.TryReceiveQueuedMessage(out _));

        // The socket connected at 32. B has ceiling 8, without any queued retarget.
        Install("B", 8);
        await Broadcast("B");
        Assert.False(worker.HasPendingDifficulty);
        Task second;
        await worker.AssignmentGate.WaitAsync();
        try
        {
            second = Request(!authorizeFirst);
            Assert.False(second.IsCompleted);
            Assert.Equal(authorizeFirst, worker.IsAuthorized);
            Assert.Equal(!authorizeFirst, worker.IsSubscribed);
            if(authorizeFirst)
                Assert.Null(eq ? ((EquihashWorkerContext) worker).ExtraNonce1 : ((ErgoWorkerContext) worker).ExtraNonce1);
            await Broadcast("B").WaitAsync(TimeSpan.FromSeconds(5));
            await pool.RunIdleVarDiffPassAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, selections);
            Assert.Empty(applied);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
        }
        finally { worker.AssignmentGate.Release(); }
        if(failFirstJob)
        {
            var observed = await Assert.ThrowsAsync<StratumException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(failure, observed);
            ReadAck(!authorizeFirst);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            Assert.True(connection.IsDisconnectRequested);
            Assert.False(worker.IsAuthorized);
            Assert.Equal(1, worker.AssignmentGate.CurrentCount);
            return;
        }
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        ReadAck(!authorizeFirst);
        Assert.True(worker.IsAuthorized && worker.IsSubscribed);
        await CheckJob("B", true);
        if(staticHint || floor > 1)
            return;

        Install("C", 4);
        await Broadcast("C");
        await CheckJob("C", false);

        Install("D", 2);
        await worker.AssignmentGate.WaitAsync();
        try
        {
            await (Task) poolType.GetMethod("OnVarDiffUpdateAsync", flags)
                .Invoke(pool, new object[] { connection, 64d, CancellationToken.None });
        }
        finally { worker.AssignmentGate.Release(); }
        await CheckJob("D", false);
        Assert.False(connection.IsDisconnectRequested);

        object Template(string id, double ceiling)
        {
            object job = eq ? new EquihashJob() : new ErgoJob();
            Set(job, "JobId", id);
            Set(job, "jobParams", new object[] { id, "", "", "", "", "", null, false });
            ConfigurePolicy(job, ceiling);
            return job;
        }

        void Install(string id, double ceiling)
        {
            selected = Template(id, ceiling);
            Set(manager, "currentJob", selected);
        }

        object Select()
        {
            selections++;
            Assert.True(worker.IsAuthorized && worker.IsSubscribed);
            Assert.Equal(0, worker.AssignmentGate.CurrentCount);
            if(failFirstJob)
                throw failure;
            // Policy must not consult the manager again after this selection.
            Set(manager, "currentJob", sourceA);
            return selected;
        }

        Task Broadcast(string id) => (Task) poolType.GetMethod("OnNewJobAsync", flags)
            .Invoke(pool, new object[] { new object[] { id, false } });

        Task Request(bool authorize)
        {
            var request = new JsonRpcRequest(authorize ? BitcoinStratumMethods.Authorize : BitcoinStratumMethods.Subscribe,
                authorize ? new[] { "miner.rig", staticHint ? "d=64" : "x" } : new[] { "test-miner" }, authorize ? 2 : 1);
            return (Task) poolType.GetMethod("OnRequestAsync", flags, null,
                new[] { typeof(StratumConnection), typeof(Timestamped<JsonRpcRequest>), typeof(CancellationToken) }, null)
                .Invoke(pool, new object[] { connection, new Timestamped<JsonRpcRequest>(request, clock.Now), CancellationToken.None });
        }

        void ReadAck(bool authorize)
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var ack));
            if(authorize)
            {
                var response = Assert.IsType<JsonRpcResponse<object>>(ack);
                Assert.Equal(2, response.Id);
                Assert.True(Assert.IsType<bool>(response.Result));
            }
            else
            {
                if(pool is OverridingErgoPool overridingPool)
                    Assert.True(overridingPool.SubscribeCalls > 0);
                var response = Assert.IsType<JsonRpcResponse<object[]>>(ack);
                Assert.Equal(1, response.Id);
                var result = response.ResultAs<object[]>();
                Assert.Equal(extraNonce, result[1]);
                Assert.Equal(extraNonce, eq ? ((EquihashWorkerContext) worker).ExtraNonce1 : ((ErgoWorkerContext) worker).ExtraNonce1);
            }
        }

        async Task CheckJob(string id, bool clean)
        {
            var ceiling = CandidateShareCredit.Limit(selected);
            var bound = staticHint ? 64 : Math.Max(floor, ceiling);
            Assert.Equal(1, selections);
            selections = 0;
            Assert.Equal((double?) ceiling, Assert.Single(applied));
            applied.Clear();
            Assert.Equal(bound, worker.Difficulty);
            if(eq && staticHint)
            {
                Assert.True(connection.TryReceiveQueuedMessage(out var negotiated));
                var legacy = Assert.IsType<JsonRpcRequest<object[]>>(negotiated);
                Assert.Equal(BitcoinStratumMethods.SetDifficulty, legacy.Method);
                Assert.Equal(bound, Assert.Single(Assert.IsType<object[]>(legacy.Params)));
            }
            Assert.True(connection.TryReceiveQueuedMessage(out var diff));
            var announcement = Assert.IsType<JsonRpcRequest<object[]>>(diff);
            Assert.Equal(eq ? EquihashStratumMethods.SetTarget : BitcoinStratumMethods.SetDifficulty, announcement.Method);
            var value = Assert.Single(Assert.IsType<object[]>(announcement.Params));
            if(eq) Assert.Equal(EquihashUtils.EncodeTarget(bound, chain), value);
            else Assert.Equal(1, value); // Ergo encodes actual difficulty in the job.
            Assert.True(connection.TryReceiveQueuedMessage(out var notification));
            var (method, job) = notification switch
            {
                JsonRpcRequest<object> n when eq => (n.Method, n.Params),
                JsonRpcRequest<object[]> n when !eq => (n.Method, n.Params),
                _ => throw new InvalidOperationException("Unexpected notification type")
            };
            Assert.Equal(BitcoinStratumMethods.MiningNotify, method);
            var wire = Assert.IsType<object[]>(job);
            Assert.Equal(id, wire[0]);
            Assert.Equal(clean, wire[^1]);
            if(!eq) Assert.Equal((BitcoinConstants.Diff1 / (int) bound).ToString(), wire[6]);
            object issued = eq ? ((EquihashWorkerContext) worker).GetJob(id) : ((ErgoWorkerContext) worker).GetJob(id);
            Assert.Same(selected, issued);
            if(clean)
            {
                await Request(false); // Same nonce, no replacement job or unsolicited difficulty.
                ReadAck(false);
                nonce.Received(1).Next();
                if(pool is OverridingErgoPool overridingPool)
                    Assert.Equal(2, overridingPool.SubscribeCalls);
                Assert.Equal(0, selections);
                Assert.Empty(applied);
                Assert.False(connection.TryReceiveQueuedMessage(out _));
            }
            var receipt = worker.CaptureShareReceipt();
            worker.SetDifficulty(128); // Distinguish the job's binding from a fallback to current difficulty.
            using(worker.UseShareReceipt(receipt))
                Assert.Equal(bound, worker.ValidateShareDifficulty(bound, false, issued));
            Assert.False(connection.TryReceiveQueuedMessage(out _));
        }
    }

    private sealed class OverridingErgoPool(IComponentContext ctx, Newtonsoft.Json.JsonSerializerSettings settings,
        IConnectionFactory cf, IStatsRepository stats, IMapper mapper, IMasterClock clock, IMessageBus bus,
        RecyclableMemoryStreamManager streams, NicehashService nicehash)
        : ErgoPool(ctx, settings, cf, stats, mapper, clock, bus, streams, nicehash)
    {
        internal int SubscribeCalls;

        protected override Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> request)
        {
            Assert.Equal(0, connection.Context.AssignmentGate.CurrentCount);
            SubscribeCalls++;
            return base.OnSubscribeAsync(connection, request);
        }
    }
}
