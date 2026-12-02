using System;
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
using Miningcore.Blockchain.Handshake;
using Miningcore.Blockchain.Nexa;
using Miningcore.Blockchain.Progpow;
using Miningcore.Blockchain.Satoshicash;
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

public class SubscribeFirstTemplateCatchUpTests : TestBase
{
    [Theory]
    [InlineData("Handshake")]
    [InlineData("Nexa")]
    [InlineData("Progpow")]
    [InlineData("Satoshicash")]
    public Task AuthorizationCatchesSkippedTemplateOnceWithoutDifficultyHint(string family) => family switch
    {
        "Handshake" => Check<HandshakePool, HandshakeJobManager, HandshakeJob, HandshakeWorkerContext>("handshake"),
        "Nexa" => Check<NexaPool, NexaJobManager, NexaJob, NexaWorkerContext>("nexa"),
        "Progpow" => Check<ProgpowPool, ProgpowJobManager, ProgpowJob, ProgpowWorkerContext>("ravencoin"),
        "Satoshicash" => Check<SatoshicashPool, SatoshicashJobManager, SatoshicashJob, SatoshicashWorkerContext>("satoshicash"),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    private async Task Check<TPool, TManager, TJob, TWorker>(string coin)
        where TPool : PoolBase where TManager : BitcoinJobManagerBase<TJob>
        where TJob : class, new() where TWorker : WorkerContextBase, new()
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        var bus = Substitute.For<IMessageBus>();
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns("00000001");
        using var scope = container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(Substitute.For<IBlockRepository>());
            b.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var streams = new RecyclableMemoryStreamManager();
        var manager = Substitute.For<TManager>(scope, clock, bus, nonce);
        manager.ValidateAddressAsync("miner", Arg.Any<CancellationToken>()).Returns(true);
        var template = Template("A");
        manager.GetJobForStratum().Returns(_ => template);
        var pool = (TPool) Activator.CreateInstance(typeof(TPool), scope, jsonSerializerSettings,
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            clock, bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), Substitute.For<IMemoryCache>()));
        pool.Configure(new PoolConfig { Id = coin, Template = ModuleInitializer.CoinTemplates[coin] }, new ClusterConfig());
        Set(pool, "manager", manager);
        var worker = new TWorker();
        worker.Init(1, null, clock);
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, coin, false) { IsAlive = true };
        connection.SetContext(worker);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(StratumServer).GetMethod("RegisterConnection", flags).Invoke(pool, new object[] { connection });

        await Request(BitcoinStratumMethods.Subscribe, "test-miner");
        Assert.True(worker.IsSubscribed);
        Assert.False(worker.IsAuthorized);
        Assert.True(connection.TryReceiveQueuedMessage(out var reply));
        Assert.IsType<JsonRpcResponse<object[]>>(reply);
        Assert.True(connection.TryReceiveQueuedMessage(out var difficulty));
        Assert.Equal(worker is ProgpowWorkerContext ? ProgpowStratumMethods.SetDifficulty : BitcoinStratumMethods.SetDifficulty,
            Assert.IsType<JsonRpcRequest<object[]>>(difficulty).Method);
        var first = ReadJob();
        Assert.False(connection.TryReceiveQueuedMessage(out _));

        template = Template("B");
        var notice = template is ProgpowJob progpow ? progpow.GetJobParams(true) : new object[] { "B", true };
        await (Task) typeof(TPool).GetMethod("OnNewJobAsync", flags).Invoke(pool, new[] { notice });
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        await Authorize();
        var replacement = ReadJob();
        Assert.NotEqual(first[0], replacement[0]);
        if(worker is ProgpowWorkerContext pp)
        {
            Assert.Equal("B", pp.GetJob((string) replacement[0]).Job.JobId);
            Assert.True((bool) replacement[4]);
        }
        else
            Assert.Equal("B", replacement[0]);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        await Authorize(); // Same template and assignment: no duplicate notify.
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.False(connection.IsDisconnectRequested);

        async Task Authorize()
        {
            await Request(BitcoinStratumMethods.Authorize, "miner.rig");
            Assert.True(worker.IsAuthorized);
            Assert.True(connection.TryReceiveQueuedMessage(out var ack));
            Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(ack).Result));
        }

        Task Request(string method, string arg) => (Task) typeof(TPool).GetMethod("OnRequestAsync", flags,
            null, new[] { typeof(StratumConnection), typeof(Timestamped<JsonRpcRequest>), typeof(CancellationToken) }, null)
            .Invoke(pool, new object[] { connection,
                new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, new[] { arg }, 1), clock.Now), CancellationToken.None });

        object[] ReadJob()
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var job = Assert.IsType<JsonRpcRequest<object>>(message);
            Assert.Equal(BitcoinStratumMethods.MiningNotify, job.Method);
            return Assert.IsType<object[]>(job.Params);
        }

        static TJob Template(string id)
        {
            var job = typeof(TJob) == typeof(ProgpowJob) ?
                (TJob) (object) JobNotificationSnapshotTests.CreateProgpowJob("progpow") : new TJob();
            Set(job, "JobId", id);
            if(job is not ProgpowJob)
                Set(job, "jobParams", new object[] { id, false });
            ConfigurePolicy(job);
            return job;
        }
    }
}
