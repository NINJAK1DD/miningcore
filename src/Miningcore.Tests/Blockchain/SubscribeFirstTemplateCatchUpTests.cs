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
    public Task AuthorizationCatchesSkippedTemplateOnceWithoutDifficultyHint(string family) => CheckFamily(family, false);

    [Theory]
    [InlineData("Handshake")]
    [InlineData("Nexa")]
    [InlineData("Progpow")]
    [InlineData("Satoshicash")]
    public Task CatchUpPublishesBoundVarDiffBeforeWorkAndBindsItToTheIssuedJob(string family) => CheckFamily(family, true);

    private Task CheckFamily(string family, bool varDiff) => family switch
    {
        "Handshake" => Check<HandshakePool, HandshakeJobManager, HandshakeJob, HandshakeWorkerContext>("handshake", varDiff),
        "Nexa" => Check<NexaPool, NexaJobManager, NexaJob, NexaWorkerContext>("nexa", varDiff),
        "Progpow" => Check<ProgpowPool, ProgpowJobManager, ProgpowJob, ProgpowWorkerContext>("ravencoin", varDiff),
        "Satoshicash" => Check<SatoshicashPool, SatoshicashJobManager, SatoshicashJob, SatoshicashWorkerContext>("satoshicash", varDiff),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    private async Task Check<TPool, TManager, TJob, TWorker>(string coin, bool varDiff)
        where TPool : PoolBase where TManager : BitcoinJobManagerBase<TJob>
        where TJob : class, new() where TWorker : WorkerContextBase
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
        InstallTemplate("A", 1024);
        var pool = (TPool) Activator.CreateInstance(typeof(TPool), scope, jsonSerializerSettings,
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            clock, bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), Substitute.For<IMemoryCache>()));
        var endpoint = new IPEndPoint(IPAddress.Loopback, 10101);
        pool.Configure(new PoolConfig
        {
            Id = coin, Template = ModuleInitializer.CoinTemplates[coin], EnableInternalStratum = true,
            Ports = new Dictionary<int, PoolEndpoint> { [endpoint.Port] = new()
                { Difficulty = 32, VarDiff = varDiff ? new VarDiffConfig { MinDiff = 1 } : null } }
        }, new ClusterConfig());
        Set(pool, "manager", manager);
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, coin, false) { IsAlive = true };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        // Use the real endpoint setup, including its candidate-ceiling callbacks.
        typeof(PoolBase).GetMethod("OnConnect", flags).Invoke(pool, new object[] { connection, endpoint });
        var worker = connection.ContextAs<TWorker>();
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

        if(varDiff)
            worker.EnqueueNewDifficulty(64);
        var template = InstallTemplate("B", 8);
        var notice = template is ProgpowJob progpow ? progpow.GetJobParams(true) : new object[] { "B", true };
        await (Task) typeof(TPool).GetMethod("OnNewJobAsync", flags).Invoke(pool, new[] { notice });
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.Equal(32d, worker.Difficulty);
        Assert.Equal(varDiff, worker.HasPendingDifficulty);
        await Authorize();
        var bound = CandidateShareCredit.Limit(template);
        if(varDiff)
        {
            Assert.InRange(bound, 7.99, 8.01);
            Assert.False(worker.HasPendingDifficulty);
            Assert.Equal(bound, worker.Difficulty);
            Assert.True(connection.TryReceiveQueuedMessage(out var targetMessage));
            var target = Assert.IsType<JsonRpcRequest<object[]>>(targetMessage);
            var value = Assert.Single(Assert.IsType<object[]>(target.Params));
            if(worker is ProgpowWorkerContext)
            {
                Assert.Equal(ProgpowStratumMethods.SetDifficulty, target.Method);
                Assert.Equal(ProgpowUtils.RavencoinEncodeTarget(bound), Assert.IsType<string>(value));
            }
            else
            {
                Assert.Equal(BitcoinStratumMethods.SetDifficulty, target.Method);
                Assert.Equal(bound, Assert.IsType<double>(value));
            }
        }
        var replacement = ReadJob();
        Assert.NotEqual(first[0], replacement[0]);
        if(worker is ProgpowWorkerContext pp)
        {
            Assert.Equal("B", pp.GetJob((string) replacement[0]).Job.JobId);
            Assert.True((bool) replacement[4]);
            if(varDiff)
                Assert.Equal(ProgpowUtils.RavencoinEncodeTarget(bound), Assert.IsType<string>(replacement[3]));
        }
        else
            Assert.Equal("B", replacement[0]);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        await Authorize(); // Same template and assignment: no duplicate notify.
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.False(connection.IsDisconnectRequested);

        if(varDiff)
        {
            var id = Assert.IsType<string>(replacement[0]);
            object issuedJob = worker switch
            {
                HandshakeWorkerContext h => h.GetJob(id),
                NexaWorkerContext n => n.GetJob(id),
                ProgpowWorkerContext p => p.GetJob(id).Job,
                SatoshicashWorkerContext s => s.GetJob(id),
                _ => throw new InvalidOperationException()
            };
            Assert.NotNull(issuedJob);
            // A later, harder current assignment cannot supply the claimed credit by fallback.
            var receipt = worker.CaptureShareReceipt();
            worker.SetDifficulty(128);
            using(worker.UseShareReceipt(receipt))
                Assert.Equal(bound, worker.ValidateShareDifficulty(bound, false, issuedJob));
        }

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

        TJob InstallTemplate(string id, double ceiling)
        {
            var job = typeof(TJob) == typeof(ProgpowJob) ?
                (TJob) (object) JobNotificationSnapshotTests.CreateProgpowJob("progpow") : new TJob();
            Set(job, "JobId", id);
            if(job is not ProgpowJob)
                Set(job, "jobParams", new object[] { id, false });
            ConfigurePolicy(job, ceiling);
            Set(manager, "currentJob", job);
            manager.GetJobForStratum().Returns(job);
            return job;
        }
    }
}
