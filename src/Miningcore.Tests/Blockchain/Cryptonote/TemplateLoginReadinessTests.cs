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
using Miningcore.Blockchain.Conceal;
using Miningcore.Blockchain.Conceal.StratumResponses;
using Miningcore.Blockchain.Cryptonote;
using Miningcore.Blockchain.Cryptonote.StratumResponses;
using Miningcore.Blockchain.Zano;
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
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Cryptonote;

public class TemplateLoginReadinessTests
{
    private const string Address = "48nhyWcSey31ngSEhV8j8NPm6B8PistCQJBjjDjmTvRSTWYg6iocAw131vE2JPh3ps33vgQDKLrUx3fcErusYWcMJBxpm1d";
    // Known prefix-42 address from the native decoder test; this fixture accepts prefix 18 only.
    private const string WrongPrefix = "84k5FLcuZeQ9vUmTfRJkpxCxdppVF5wWdPpxhU4SdTZmAD1i1YH81rPf8XRAsbpc7Na4GG7A8xscjQbqMETLZCXZ7Cdfb7X";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [LinuxNativeTheory]
    [InlineData("Cryptonote", "login")]
    [InlineData("Conceal", "login")]
    [InlineData("Zano", "mining.authorize")]
    public async Task FirstJob_ReadyBeforeTemplateSnapshot_FailureRevokesReadiness(string family, string method)
    {
        using var f = new Fixture(family, seedJob: true);
        var worker = f.Connection.Context;
        if(worker is ZanoWorkerContext)
        {
            await f.Request(new JsonRpcRequest(ZanoStratumMethods.Subscribe, new[] { "fixture", "2" }, 0));
            Assert.Null(f.Read<JsonRpcResponse<object[]>>().Error);
        }
        var snapshots = 0;
        f.OnSnapshot = () =>
        {
            Assert.True(worker.IsAuthorized);
            Assert.Equal(0, worker.AssignmentGate.CurrentCount);
            Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
            snapshots++;
        };
        worker.AfterApplyPendingDifficulty = () =>
        {
            Assert.Equal(1, snapshots);
            Assert.NotNull(worker.SelectedCandidateLimit);
        };
        await f.Login(method, Address + ".first").WaitAsync(Timeout);
        f.OnSnapshot = null;
        Assert.Equal(1, snapshots);
        var reply = f.Read<JsonRpcResponse<object>>();
        Assert.Equal(1, Assert.IsType<int>(reply.Id));
        Assert.Null(reply.Error);
        switch(worker)
        {
            case CryptonoteWorkerContext cn:
                Assert.NotNull(cn.GetJob(Assert.IsType<CryptonoteLoginResponse>(reply.Result).Job.JobId));
                break;
            case ConcealWorkerContext ccx:
                Assert.NotNull(ccx.GetJob(Assert.IsType<ConcealLoginResponse>(reply.Result).Job.JobId));
                break;
            case ZanoWorkerContext zano:
                Assert.True(Assert.IsType<bool>(reply.Result));
                Assert.Equal(ZanoStratumMethods.SetDifficulty, f.Read<JsonRpcRequest<object[]>>().Method);
                var job = f.Read<JsonRpcRequest<object[]>>();
                Assert.Equal(ZanoStratumMethods.MiningNotify, job.Method);
                Assert.NotNull(zano.GetJob(Assert.IsType<string>(job.ParamsAs<object[]>()[0])));
                break;
        }
        await AssertDeniedRelogin(f, method, WrongPrefix, Address, "first");

        var failure = new InvalidOperationException("fixture: job preparation failed");
        worker.AfterApplyPendingDifficulty = () => throw failure;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Login(method, Address, id: 3).WaitAsync(Timeout));
        Assert.Same(failure, ex);
        Assert.True(f.Connection.IsDisconnectRequested);
        Assert.False(worker.IsAuthorized);
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
    }

    [LinuxNativeTheory]
    [InlineData("login")]
    [InlineData("eth_submitLogin")]
    public async Task ZanoV1_LoginAcknowledgesWithoutTakingTemplateSnapshot(string method)
    {
        using var f = new Fixture("Zano");
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        await f.Login(method, Address + ".first").WaitAsync(Timeout);
        Assert.True(worker.IsAuthorized);
        Assert.True(worker.IsSubscribed);
        Assert.Equal(1, worker.ProtocolVersion);
        Assert.Empty(worker.validJobs);
        var reply = f.Read<JsonRpcResponse<object>>();
        Assert.Equal(1, Assert.IsType<int>(reply.Id));
        Assert.Null(reply.Error);
        Assert.True(Assert.IsType<bool>(reply.Result));
        await AssertDeniedRelogin(f, method, WrongPrefix, Address, "first");
    }

    [Theory]
    [InlineData("Cryptonote", "login")]
    [InlineData("Conceal", "login")]
    [InlineData("Zano", "mining.authorize")]
    [InlineData("Zano", "eth_submitLogin")]
    [InlineData("Zano", "login")]
    public async Task RejectedRelogin_DrainsOldAssignmentBeforeFailureReply(string family, string method)
    {
        using var f = new Fixture(family);
        var worker = f.Connection.Context;
        if(worker is ZanoWorkerContext zano)
            zano.ProtocolVersion = method == ZanoStratumMethods.Authorize ? 2 : 1;
        worker.IsSubscribed = true;
        worker.AuthorizeIdentity("previous-miner", "previous-worker");
        // The empty address bypasses the native decoder so the barrier also runs on Windows.
        await AssertDeniedRelogin(f, method, "", "previous-miner", "previous-worker");
    }

    [Theory]
    [InlineData("Cryptonote")]
    [InlineData("Conceal")]
    [InlineData("Zano")]
    public async Task MissingLoginFollowedByUnauthorizedPoll_ReturnsOneDenialPerId(string family)
    {
        using var f = new Fixture(family);
        var worker = f.Connection.Context;
        worker.AuthorizeIdentity("previous-miner", "previous-worker");
        if(worker is ZanoWorkerContext zano)
            zano.ProtocolVersion = 1;
        await f.Request(new JsonRpcRequest("getjob", new JObject(), null));
        AssertDenial(null, "missing request id");
        Assert.True(worker.IsAuthorized); // An invalid poll is not a rejected login.

        await f.Request(new JsonRpcRequest("login", new JObject(), 11));
        AssertDenial(11, "missing login");
        Assert.False(worker.IsAuthorized);
        Assert.Equal("previous-miner", worker.Miner);

        worker.EnqueueNewDifficulty(2);
        await f.Request(new JsonRpcRequest("getjob", new JObject { ["id"] = f.Connection.ConnectionId }, 12));
        AssertDenial(12, "unauthorized");
        Assert.Equal(2d, worker.PendingDifficulty);
        Assert.Equal(1d, worker.Difficulty);
        Assert.Equal(3, f.Connection.ResponseSequence);

        void AssertDenial(object id, string message)
        {
            var denied = f.Read<JsonRpcResponse>();
            Assert.Equal(id, denied.Id);
            Assert.Equal((int) StratumError.MinusOne, denied.Error.Code);
            Assert.Equal(message, denied.Error.Message);
            Assert.False(((JToken) denied.Result).Value<bool>());
            Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
            Assert.False(f.Connection.IsDisconnectRequested);
        }
    }

    private static async Task AssertDeniedRelogin(Fixture f, string method, string rejectedAddress, string miner, string workerName)
    {
        var worker = f.Connection.Context;
        Assert.True(worker.IsAuthorized);
        Assert.Equal(miner, worker.Miner);
        Assert.Equal(workerName, worker.Worker);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
        Assert.True(await worker.AssignmentGate.WaitAsync(Timeout));
        Task rejected;
        try
        {
            rejected = f.Login(method, rejectedAddress + ".rig", id: 2);
            Assert.False(worker.IsAuthorized);
            Assert.False(rejected.IsCompleted);
            Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
        }
        finally { worker.AssignmentGate.Release(); }
        await rejected.WaitAsync(Timeout);
        Assert.True(f.Connection.TryReceiveQueuedMessage(out var message));
        var response = Assert.IsAssignableFrom<JsonRpcResponse<object>>(message);
        Assert.Equal(2, Assert.IsType<int>(response.Id));
        if(method == "mining.authorize")
            Assert.False(Assert.IsType<bool>(response.Result));
        else
            Assert.Equal("invalid login", response.Error?.Message);
        Assert.False(worker.IsAuthorized);
        Assert.Equal(miner, worker.Miner);
        Assert.Equal(workerName, worker.Worker);
        Assert.False(f.Connection.IsDisconnectRequested);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
    }

    private sealed class LinuxNativeTheoryAttribute : TheoryAttribute
    {
        public LinuxNativeTheoryAttribute()
        {
            if(!OperatingSystem.IsLinux())
                Skip = "Successful address validation requires the Linux native CryptoNote library";
        }
    }

    // Exercise the real protocol handlers without starting a daemon or a queue reader.
    private sealed class Fixture : IDisposable
    {
        private readonly IContainer container;
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly MockMasterClock clock = new() { CurrentTime = DateTime.UnixEpoch };
        private readonly PoolBase pool;
        internal readonly StratumConnection Connection;

        internal Action OnSnapshot;

        internal Fixture(string family, bool seedJob = false)
        {
            var builder = new ContainerBuilder();
            builder.RegisterInstance(new JsonSerializerSettings());
            builder.RegisterInstance(Substitute.For<IBlockRepository>());
            builder.RegisterInstance(Substitute.For<IShareRepository>());
            container = builder.Build();
            var bus = Substitute.For<IMessageBus>();
            var clients = Substitute.For<IHttpClientFactory>();
            var streams = new RecyclableMemoryStreamManager();
            var services = new object[] { container, new JsonSerializerSettings(), Substitute.For<IConnectionFactory>(),
                Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(), clock, bus, streams, new NicehashService(clients, cache) };
            (Type, object, CoinTemplate, WorkerContextBase, object) familySetup = family switch
            {
                "Conceal" => (typeof(ConcealPool), Substitute.ForPartsOf<ConcealJobManager>(container, clock, clients, bus),
                    new ConcealCoinTemplate { AddressPrefix = 18, Hash = CryptonightHashType.CryptonightCCX }, new ConcealWorkerContext(), ConcealNetworkType.Main),
                "Cryptonote" => (typeof(CryptonotePool), Substitute.ForPartsOf<CryptonoteJobManager>(container, clock, bus),
                    new CryptonoteCoinTemplate { AddressPrefix = 18, AddressPrefixIntegrated = 18, SubAddressPrefix = 18 }, new CryptonoteWorkerContext(), CryptonoteNetworkType.Main),
                "Zano" => (typeof(ZanoPool), Substitute.ForPartsOf<ZanoJobManager>(container, clock, bus),
                    new ZanoCoinTemplate { AddressPrefix = 18, AddressPrefixIntegrated = 18, AuditableAddressPrefix = 18,
                        AuditableAddressIntegratedPrefix = 18, AddressV2PrefixIntegrated = 18 },
                    new ZanoWorkerContext(), ZanoNetworkType.Main),
                _ => throw new ArgumentOutOfRangeException(nameof(family))
            };
            var (type, manager, coin, worker, network) = familySetup;
            pool = (PoolBase) Activator.CreateInstance(type, services);
            var config = new PoolConfig { Id = "login-handoff", Template = coin };
            var cluster = new ClusterConfig { Banning = new ClusterBanningConfig { BanOnLoginFailure = false } };
            pool.Configure(config, cluster);
            type.GetField("manager", Instance).SetValue(pool, manager);
            // Observe the actual virtual snapshot boundary, not the later difficulty hook.
            switch(manager)
            {
                case ConcealJobManager ccx: ccx.When(x => x.GetJobForStratum()).Do(_ => OnSnapshot?.Invoke()); break;
                case CryptonoteJobManager cn: cn.When(x => x.GetJobForStratum()).Do(_ => OnSnapshot?.Invoke()); break;
                case ZanoJobManager zano: zano.When(x => x.GetJobForStratum()).Do(_ => OnSnapshot?.Invoke()); break;
            }
            var managerType = manager.GetType().BaseType;
            managerType.GetField("poolConfig", Instance).SetValue(manager, config);
            managerType.GetField("coin", Instance).SetValue(manager, coin);
            managerType.GetField("networkType", Instance).SetValue(manager, network);
            if(seedJob)
                managerType.GetField("currentJob", Instance).SetValue(manager, CreateTemplate(config, cluster));
            Connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, "template-login", false) { IsAlive = true };
            worker.Init(1, null, clock);
            Connection.SetContext(worker);
        }

        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

        private static object CreateTemplate(PoolConfig config, ClusterConfig cluster)
        {
            // Same serialized block as the native CryptoNote conversion KAT.
            const string blob = "0106e5b3afd505583cf50bcc743d04d831d2b119dc94ad88679e359076ee3f18d258ee138b3b421c0300a401d90101ff9d0106d6d6a88702023c62e43372a58cb588147e20be53a27083f5c522f33c722b082ab7518c48cda280b4c4c32102609ec96e2499ee267d70efefc49f26e330526d3ef455314b7b5ba268a6045f8c80c0fc82aa0202fe5cc0fa56c4277d1a47827edce4725571529d57f33c73ada481ef84c323f30a8090cad2c60e02d88bf5e72a611c8b8464ce29e3b1adbfe1ae163886d9150fe511171cada98fcb80e08d84ddcb0102441915aaf9fbaf70ff454c701a6ae2bd59bb94dc0b888bf7e5d06274ee9238ca80c0caf384a302024078526e2132def44bde2806242652f5944e632f7d94290dd6ee5dda1929f5ee2b016e29f25f07ec2a8df59f0e118a6c9a4b769b745dc0c729071f6e0399d2585745020800000000012e7f7600";
            var offset = blob.IndexOf("020800000000012e7f76", StringComparison.Ordinal) / 2 + 2;
            return config.Template switch
            {
                CryptonoteCoinTemplate cn => new CryptonoteJob(new Miningcore.Blockchain.Cryptonote.DaemonResponses.GetBlockTemplateResponse
                    { Blob = blob, Difficulty = 1000, Height = 101, ReservedOffset = offset },
                    new byte[3], "first", cn, config, cluster, "prev", "fixture"),
                ConcealCoinTemplate ccx => new ConcealJob(new Miningcore.Blockchain.Conceal.DaemonResponses.GetBlockTemplateResponse
                    { Blob = blob, Difficulty = 1000, Height = 101, ReservedOffset = offset },
                    new byte[3], "first", ccx, config, cluster, "prev"),
                ZanoCoinTemplate zano => new FixedHeaderZanoJob(zano, config, cluster),
                _ => throw new ArgumentOutOfRangeException(nameof(config))
            };
        }

        // Supply a fixed header hash; the real Zano job still prepares and installs
        // the worker assignment. Native address validation is unchanged.
        private sealed class FixedHeaderZanoJob(ZanoCoinTemplate coin, PoolConfig config, ClusterConfig cluster)
            : ZanoJob(new Miningcore.Blockchain.Zano.DaemonResponses.GetBlockTemplateResponse
                { Blob = "00", Difficulty = 1000, Height = 101, SeedHash = new string('0', 64) },
                new byte[3], coin, config, cluster, "prev", Substitute.For<IProgpowCache>())
        {
            protected override byte[] EncodeBlob(uint workerExtraNonce) => new byte[32];
        }

        internal T Read<T>()
        {
            Assert.True(Connection.TryReceiveQueuedMessage(out var message));
            return Assert.IsType<T>(message);
        }

        internal Task Login(string method, string address, int id = 1) =>
            Request(new JsonRpcRequest(method, method == "login" ?
                JObject.FromObject(new { login = address, pass = "x" }) : new JArray(address, "x"), id));

        internal Task Request(JsonRpcRequest request) =>
            (Task) pool.GetType().GetMethod("OnRequestAsync", Instance | BindingFlags.DeclaredOnly).Invoke(pool,
                new object[] { Connection, new Timestamped<JsonRpcRequest>(request, clock.Now), CancellationToken.None });

        public void Dispose()
        {
            cache.Dispose();
            container.Dispose();
        }
    }
}
