using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Reactive;
using System.Reflection;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Ethereum;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Ethereum;

public class EthereumIdentityPublicationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ValidatedIdentityPrecedesFirstWorkAndLoginKeepsItsProtocolShape(int version)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        var streams = new RecyclableMemoryStreamManager();
        var bus = Substitute.For<IMessageBus>();
        var builder = new ContainerBuilder();
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        using var ctx = builder.Build();
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns("1234");
        var jobs = new TestManager(ctx, bus, clock, nonce);
        var pool = new TestPool(ctx, bus, clock, streams);
        typeof(EthereumPool).GetField("manager", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(pool, jobs);
        var coin = Substitute.For<EthereumCoinTemplate>();
        coin.GetAlgorithmName().Returns("ethash");
        pool.Configure(new PoolConfig { Id = "ethereum-identity", Template = coin,
            EnableAsicBoost = true, Extra = new Dictionary<string, object> { ["enableEthashStratumV1"] = true } },
            new ClusterConfig { Banning = new ClusterBanningConfig { BanOnLoginFailure = false } });
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, "ethereum-identity", false);
        var worker = new EthereumWorkerContext();
        worker.Init(1, null, clock);
        connection.SetContext(worker);
        connection.IsAlive = true;
        pool.Register(connection);
        if(version == 2)
        {
            await Request(EthereumStratumMethods.Subscribe, "test-miner", EthereumConstants.EthereumStratumVersion);
            Assert.True(connection.TryReceiveQueuedMessage(out var subscribed));
            Assert.IsType<JsonRpcResponse<object[]>>(subscribed);
            Assert.True(worker.IsSubscribed);
            Assert.False(worker.IsAuthorized);
            Assert.Equal("1234", worker.ExtraNonce1);
        }
        var address = "0x" + new string('A', 40);
        var snapshots = 0;
        jobs.OnSnapshot = () =>
        {
            snapshots++;
            Assert.Equal(0, worker.AssignmentGate.CurrentCount);
            Assert.True(worker.IsSubscribed);
            Assert.True(worker.IsAuthorized);
            Assert.Equal(address.ToLowerInvariant(), worker.Miner);
            Assert.Equal("rig", worker.Worker);
        };
        var login = version == 1 ? "eth_submitLogin" : EthereumStratumMethods.Authorize;
        await Request(login, address + ".rig");
        Assert.True(worker.IsAuthorized);
        Assert.Equal(version, worker.ProtocolVersion);
        AssertReply(true);

        if(version == 1)
        {
            Assert.Equal(0, snapshots);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            Assert.Equal("1234", worker.ExtraNonce1);
            await Request("eth_getWork");
            Assert.True(connection.TryReceiveQueuedMessage(out var work));
            Assert.IsType<JsonRpcResponse<object[]>>(work);
        }
        else
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var difficulty));
            Assert.Equal(EthereumStratumMethods.SetDifficulty, Assert.IsType<JsonRpcRequest<object[]>>(difficulty).Method);
            Assert.True(connection.TryReceiveQueuedMessage(out var job));
            Assert.Equal(EthereumStratumMethods.MiningNotify, Assert.IsType<JsonRpcRequest<object[]>>(job).Method);
        }

        Assert.Equal(1, snapshots);
        var previousJob = Assert.Single(worker.validJobs);
        await Request(login, "not-an-address.other");
        Assert.False(worker.IsAuthorized);
        Assert.Equal(address.ToLowerInvariant(), worker.Miner);
        Assert.Equal("rig", worker.Worker);
        AssertReply(false);
        await pool.Broadcast();
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.Same(previousJob, Assert.Single(worker.validJobs));
        Assert.Equal(1, snapshots);
        await Request(version == 1 ? "eth_submitWork" : EthereumStratumMethods.SubmitShare);
        Assert.True(connection.TryReceiveQueuedMessage(out var denied));
        var error = Assert.IsType<JsonRpcResponse>(denied);
        Assert.Equal((int) StratumError.UnauthorizedWorker, error.Error.Code);
        Assert.False(((JToken) error.Result).Value<bool>());
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.Equal(0, worker.Stats.ValidShares);
        bus.DidNotReceive().SendMessage<Share>(Arg.Any<Share>(), Arg.Any<string>());
        Assert.False(connection.IsDisconnectRequested);

        Task Request(string method, params string[] args) => pool.Request(connection,
            new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, 1), clock.Now));

        void AssertReply(bool expected)
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var reply = Assert.IsType<JsonRpcResponse<object>>(message);
            Assert.Equal(expected, Assert.IsType<bool>(reply.Result));
            Assert.Null(reply.Extra["error"]);
        }
    }

    private sealed class TestPool(IComponentContext ctx, IMessageBus bus, IMasterClock clock,
        RecyclableMemoryStreamManager streams) : EthereumPool(ctx, new JsonSerializerSettings(),
        Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
        clock, bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), Substitute.For<IMemoryCache>()))
    {
        public void Register(StratumConnection connection) => RegisterConnection(connection);
        public Task Broadcast() => OnNewJobAsync();
        public Task Request(StratumConnection connection, Timestamped<JsonRpcRequest> request) =>
            OnRequestAsync(connection, request, default);
    }

    private sealed class TestManager : EthereumJobManager
    {
        public TestManager(IComponentContext ctx, IMessageBus bus, IMasterClock clock, IExtraNonceProvider nonce)
            : base(ctx, clock, bus, nonce)
        {
            currentJob = new EthereumJob("1", new EthereumBlockTemplate { Header = "0x" + new string('1', 64),
                Seed = "0x" + new string('2', 64), Target = new string('1', 64), Height = 1 },
                LogManager.GetCurrentClassLogger(), null);
        }

        public Action OnSnapshot { get; set; }
        public override EthereumJob GetJobForStratum()
        {
            OnSnapshot();
            return base.GetJobForStratum();
        }
    }
}
