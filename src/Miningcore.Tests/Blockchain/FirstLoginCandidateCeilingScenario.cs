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
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using NLog;
using NSubstitute;
using Xunit;
using static Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests;

namespace Miningcore.Tests.Blockchain;

public abstract class FirstLoginCandidateCeilingScenario : TestBase
{
    protected readonly MockMasterClock Clock = new() { CurrentTime = DateTime.UnixEpoch };
    protected readonly IMessageBus Bus = Substitute.For<IMessageBus>();

    protected sealed class DaemonHandler(Func<HttpRequestMessage, Task<string>> json) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await json(request)) };
    }

    protected async Task Check<TPool, TJob>(string coin, JobManagerBase<TJob> manager,
        Func<string, int, TJob> template, Func<StratumConnection, string, TJob> retained,
        double floor, bool staticHint, params string[] authorizeParams) where TPool : PoolBase where TJob : class
    {
        using var scope = container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(Substitute.For<IBlockRepository>());
            b.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var streams = new RecyclableMemoryStreamManager();
        var pool = (TPool) Activator.CreateInstance(typeof(TPool), scope, jsonSerializerSettings,
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            Clock, Bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), Substitute.For<IMemoryCache>()));
        var endpoint = new IPEndPoint(IPAddress.Loopback, 10101);
        var time = new ManualTimeProvider();
        pool.VarDiffTimeProvider = time;
        pool.Configure(new PoolConfig
        {
            Id = coin, Template = ModuleInitializer.CoinTemplates[coin], EnableInternalStratum = true,
            Ports = new Dictionary<int, PoolEndpoint> { [endpoint.Port] = new()
                { Difficulty = 32, VarDiff = new VarDiffConfig { MinDiff = floor, TargetTime = 10, RetargetTime = 1 } } }
        }, new ClusterConfig());
        Set(pool, "manager", manager);
        var high = template("A", 128);
        var selected = high;
        Set(manager, "currentJob", high);
        // Model another manager update immediately after selection. Both the live
        // policy getter and a second template lookup would now see the harder job.
        manager.GetJobForStratum().Returns(_ =>
        {
            var result = selected;
            Set(manager, "currentJob", selected = high);
            return result;
        });
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, Clock, coin, false);
        Set(connection, "LocalEndpoint", endpoint);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(TPool).GetMethod("OnConnect", flags).Invoke(pool, new object[] { connection, endpoint });
        typeof(StratumServer).GetMethod("RegisterConnection", flags).Invoke(pool, new object[] { connection });
        var worker = connection.Context;
        Assert.Equal(32d, worker.Difficulty);
        await Request(BitcoinStratumMethods.Subscribe, 1, "test-miner");
        Assert.Equal(1, Assert.IsType<JsonRpcResponse<object[]>>(Read()).Id);

        var first = Install("B", 8);
        await Broadcast("B"); // Skipped while subscribed but not authorized.
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        manager.ClearReceivedCalls();
        await Request(BitcoinStratumMethods.Authorize, 2, authorizeParams);
        var ack = Assert.IsType<JsonRpcResponse<object>>(Read());
        Assert.Equal(2, ack.Id);
        Assert.True(Assert.IsType<bool>(ack.Result));
        Assert.Equal("rig", worker.Worker);
        Assert.Equal(staticHint, worker.VarDiff == null);
        var expected = staticHint ? 64 : Math.Max(floor, CandidateShareCredit.Limit(first));
        var issued = ReadAssignment(first, expected);
        manager.Received(1).GetJobForStratum();

        // Check ordinary share credit before another assignment. Then distinguish
        // retained credit from a fallback to the current worker difficulty.
        var receipt = worker.CaptureShareReceipt();
        Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, issued));

        if(!staticHint && floor == 1)
        {
            manager.ClearReceivedCalls();
            // Both managers emit true notices only. Delay B's notice while the
            // manager advances: inspect the very first frame for C, not a later fanout.
            var next = await QueueAcrossSelection(() => Broadcast("B"), "C", 4);
            ReadAssignment(next, CandidateShareCredit.Limit(next));
            manager.Received(1).GetJobForStratum();

            Select(next);
            await Retarget(); // First regular sample establishes its time baseline.
            time.AdvanceMonotonic(TimeSpan.FromSeconds(20));
            manager.ClearReceivedCalls();
            var d = await QueueAcrossSelection(Retarget, "D", 2);
            ReadAssignment(d, CandidateShareCredit.Limit(d), clean: true);
            manager.Received(1).GetJobForStratum();

            Select(d);
            await Broadcast("D"); // Its true manager notice must not discard D a second time.
            ReadWork(d, clean: false);

            Select(d);
            time.AdvanceMonotonic(TimeSpan.FromSeconds(20));
            await pool.RunIdleVarDiffPassAsync(CancellationToken.None);
            // Same source, different per-worker difficulty/job ID.
            ReadAssignment(d, 1, clean: false, reissue: true);

            var e = await QueueAcrossSelection(() => Broadcast("D"), "E", 2);
            ReadWork(e, clean: true); // New parent (Warthog) or algorithm only (Xelis), same difficulty.
        }
        else
            worker.SetDifficulty(128); // Accounting check only; no further job publication.
        using(worker.UseShareReceipt(receipt))
            Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, issued));

        TJob Install(string id, int difficulty)
        {
            Select(template(id, difficulty));
            return selected;
        }

        void Select(TJob source) => Set(manager, "currentJob", selected = source);

        async Task<TJob> QueueAcrossSelection(Func<Task> publish, string id, int difficulty)
        {
            var timeout = TimeSpan.FromSeconds(5);
            Assert.True(await worker.AssignmentGate.WaitAsync(timeout));
            Task queued;
            TJob source;
            try
            {
                queued = publish();
                Assert.False(queued.IsCompleted);
                Assert.False(connection.TryReceiveQueuedMessage(out _));
                source = Install(id, difficulty);
            }
            finally { worker.AssignmentGate.Release(); }
            await queued.WaitAsync(timeout);
            return source;
        }

        Task Retarget() => (Task) typeof(PoolBase).GetMethod("UpdateVarDiffAsync", flags).Invoke(pool,
            new object[] { connection, false, CancellationToken.None });

        object Read()
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var frame));
            return frame;
        }

        TJob ReadAssignment(TJob source, double difficulty, bool clean = true, bool reissue = false)
        {
            var target = Assert.IsType<JsonRpcRequest<object[]>>(Read());
            Assert.Equal(BitcoinStratumMethods.SetDifficulty, target.Method);
            Assert.Equal(difficulty, Assert.IsType<double>(Assert.Single(target.ParamsAs<object[]>())));
            Assert.Equal(difficulty, worker.Difficulty);
            return ReadWork(source, clean, reissue);
        }

        TJob ReadWork(TJob source, bool clean, bool reissue = false)
        {
            var work = Assert.IsType<JsonRpcRequest<object>>(Read());
            Assert.Equal(BitcoinStratumMethods.MiningNotify, work.Method);
            var args = Assert.IsType<object[]>(work.Params);
            Assert.Equal(clean, Assert.IsType<bool>(args[^1]));
            var job = retained(connection, Assert.IsType<string>(args[0]));
            Assert.NotNull(job);
            if(reissue)
            {
                Assert.NotSame(source, job);
                var templateProperty = typeof(TJob).GetProperty("BlockTemplate");
                Assert.Same(templateProperty.GetValue(source), templateProperty.GetValue(job));
            }
            else
                Assert.Same(source, job);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            return job;
        }

        Task Request(string method, int id, params string[] args) =>
            (Task) typeof(TPool).GetMethod("OnRequestAsync", flags, null,
                new[] { typeof(StratumConnection), typeof(Timestamped<JsonRpcRequest>), typeof(CancellationToken) }, null)
                .Invoke(pool, new object[] { connection,
                new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, id), Clock.Now), CancellationToken.None });

        Task Broadcast(string id) => (Task) typeof(TPool).GetMethod("OnNewJobAsync", flags)
            .Invoke(pool, new object[] { new object[] { id, true } });
    }
}
