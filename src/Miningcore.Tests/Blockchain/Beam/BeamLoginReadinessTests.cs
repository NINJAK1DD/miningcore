using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Blockchain.Beam.StratumResponses;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Native;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Miningcore.Time;
using Newtonsoft.Json;
using NLog;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamLoginReadinessTests
{
    [Fact]
    public async Task FirstLogin_QueuesLoginWhileUnauthorized_ThenPublishesInstalledJob()
    {
        var pc = new PoolConfig { Id = "beam-first-login", Template = new BeamCoinTemplate() };
        var cc = new ClusterConfig();

        var builder = new ContainerBuilder();
        builder.RegisterInstance(new JsonSerializerSettings());
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        using var container = builder.Build();
        var clients = Substitute.For<IHttpClientFactory>();
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        var bus = Substitute.For<IMessageBus>();
        const string prefix = "1234";
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns(prefix);
        var manager = new SeededManager(container, clock, clients, bus, nonce);
        var job = new BeamJob();
        job.Init(new BeamBlockTemplate { Height = 1, Input = new string('0', 64) }, "1", pc, cc, clock, new BeamHash());
        manager.Seed(job);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var streams = new RecyclableMemoryStreamManager();
        var pool = new LoginPool(container, clock, bus, streams, new NicehashService(clients, cache), manager);
        pool.Configure(pc, cc);
        // No transport sender: only this test drains the production outbound queue.
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, "first-login", false);
        var worker = new ObservedWorker();
        worker.Init(1, null, clock);
        connection.SetContext(worker);
        worker.AfterJobInstalled = () =>
        {
            Assert.False(worker.IsAuthorized);
            Assert.Equal(0, worker.AssignmentGate.CurrentCount);
            Assert.Equal(prefix, worker.ExtraNonce1);
            Assert.True(connection.TryReceiveQueuedMessage(out var first));
            var login = Assert.IsType<BeamLoginResponse>(first);
            Assert.Equal(BeamConstants.BeamRpcLoginSuccess, login.Code);
            Assert.Equal(prefix, login.Nonceprefix);
        };

        var request = new JsonRpcRequest(BeamStratumMethods.Login, null, "login")
            { Extra = new Dictionary<string, object> { ["api_key"] = "test-miner.rig" } };
        var loginTask = pool.Request(connection, new Timestamped<JsonRpcRequest>(request, clock.Now), default);
        Assert.False(worker.IsAuthorized);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        pool.Validated.SetResult(true);
        await loginTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(worker.IsAuthorized);
        Assert.True(worker.IsSubscribed);
        Assert.True(connection.TryReceiveQueuedMessage(out var second));
        var published = Assert.IsType<BeamJobResponse>(second);
        Assert.Equal(job.JobId, published.Id);
        Assert.NotNull(worker.GetJob(published.Id));
        Assert.Equal(prefix, published.Nonceprefix);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    private sealed class ObservedWorker : BeamWorkerContext
    {
        public Action AfterJobInstalled { get; set; }
        public override void AddJob(BeamJob job, int maxActiveJobs)
        {
            base.AddJob(job, maxActiveJobs);
            AfterJobInstalled();
        }
    }

    private sealed class SeededManager(IComponentContext ctx, IMasterClock clock, IHttpClientFactory clients,
        IMessageBus bus, IExtraNonceProvider nonce) : BeamJobManager(ctx, clock, clients, bus, nonce)
    {
        public void Seed(BeamJob job) => currentJob = job;
    }

    private sealed class LoginPool : BeamPool
    {
        public LoginPool(IComponentContext ctx, IMasterClock clock, IMessageBus bus, RecyclableMemoryStreamManager streams,
            NicehashService nicehash, BeamJobManager jobs) : base(ctx, new JsonSerializerSettings(),
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            clock, bus, streams, nicehash) => manager = jobs;

        public Task Request(StratumConnection connection, Timestamped<JsonRpcRequest> request, CancellationToken ct) =>
            OnRequestAsync(connection, request, ct);

        internal TaskCompletionSource<bool> Validated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal override Task<bool> ValidateLoginAddressAsync(string address, CancellationToken ct)
        {
            Assert.Equal("test-miner", address);
            return Validated.Task;
        }
    }
}
