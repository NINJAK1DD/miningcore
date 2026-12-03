using System;
using System.IO;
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
using Miningcore.Banning;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Kaspa;
using Miningcore.Configuration;
using Miningcore.Crypto;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Miningcore.Time;
using uint256 = NBitcoin.uint256;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;
using Kaspad = Miningcore.Blockchain.Kaspa.Kaspad;

namespace Miningcore.Tests.Blockchain.Kaspa;

public class KaspaIdentityPublicationTests : IDisposable
{
    private const string Address = "kaspa:qzdtdjatlzecrt9u4v22p5vgud6w6ylvemly9df6zpu0gp0yks9xxp24q79pu";
    private readonly MockMasterClock clock = new() { CurrentTime = DateTime.UnixEpoch };
    private readonly IMessageBus bus = Substitute.For<IMessageBus>();
    private readonly IContainer container;
    private readonly TestPool pool;
    private readonly TestManager manager;
    private readonly StratumConnection connection;
    private readonly KaspaWorkerContext worker;

    public KaspaIdentityPublicationTests()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        container = builder.Build();
        var streams = new RecyclableMemoryStreamManager();
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns("1234");
        manager = new TestManager(container, bus, clock, nonce);
        pool = new TestPool(container, bus, clock, streams, manager);
        pool.Configure(new PoolConfig { Id = "kaspa-identity", Template = new KaspaCoinTemplate
            { AddressBech32Prefix = "kaspa", AddressBech32PrefixDevnet = "kaspadev",
                AddressBech32PrefixSimnet = "kaspasim", AddressBech32PrefixTestnet = "kaspatest" } },
            new ClusterConfig { Banning = new ClusterBanningConfig { BanOnLoginFailure = false },
                Nicehash = new NicehashClusterConfig { EnableAutoDiff = true } });
        connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, "kaspa-identity", false);
        worker = pool.ConnectVarDiff(connection);
        connection.IsAlive = true;
        pool.Register(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallingTemplateBindsFirstWorkBroadcastAndRetarget(bool requestedInitialDifficulty)
    {
        await Subscribe();
        Assert.Equal(32d, worker.Difficulty);
        var high = manager.Current;
        var reads = 0;
        manager.OnSnapshot = () => { reads++; manager.Current = high; };
        var first = manager.Current = new Template(new Sha256D(), "2", 8);
        await pool.Broadcast(); // A subscribed but unauthorized miner missed the new template.
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.Equal(0, reads);
        await Request(KaspaStratumMethods.Authorize, Address + ".rig", requestedInitialDifficulty ? "d=64" : "x");
        Assert.True(connection.TryReceiveQueuedMessage(out var reply));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(reply).Result));
        CheckWork(first, 8, 1);
        var second = manager.Current = new Template(new Sha256D(), "3", 4);
        await pool.Broadcast();
        CheckWork(second, 4, 2);
        var third = manager.Current = new Template(new Sha256D(), "4", 2);
        await pool.Retarget(connection, 64);
        CheckWork(third, 2, 3);

        void CheckWork(KaspaJob source, double expected, int expectedReads)
        {
            Assert.Equal(expectedReads, reads);
            Assert.Equal(expected, worker.Difficulty);
            Assert.True(connection.TryReceiveQueuedMessage(out var target));
            var diff = Assert.IsType<JsonRpcRequest<object[]>>(target);
            Assert.Equal(KaspaStratumMethods.SetDifficulty, diff.Method);
            Assert.Equal(expected, Assert.IsType<double>(Assert.Single(diff.ParamsAs<object[]>())));
            Assert.True(connection.TryReceiveQueuedMessage(out var work));
            var job = Assert.IsType<JsonRpcRequest<object[]>>(work);
            Assert.Equal(KaspaStratumMethods.MiningNotify, job.Method);
            var payload = job.ParamsAs<object[]>();
            var issued = worker.GetJob(Assert.IsType<string>(payload[0]));
            Assert.Same(source, issued);
            Assert.Same(source.GetJobParams()[2], payload[1]);
            Assert.Equal(source.GetJobParams()[3], payload[2]);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            var receipt = worker.CaptureShareReceipt();
            worker.SetDifficulty(128); // A live fallback cannot credit this proof.
            using(worker.UseShareReceipt(receipt))
                Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, issued));
            worker.SetDifficulty(expected);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedDagWorkKeepsItsNativeShape(bool large)
    {
        await Subscribe(large ? "bzminer" : "test-miner");
        Assert.Equal(large, worker.IsLargeJob);
        var a = manager.Current = DagJob("10", 100, 'a');
        await Request(KaspaStratumMethods.Authorize, Address + ".rig", "x");
        Assert.True(connection.TryReceiveQueuedMessage(out var ack));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(ack).Result));
        AssertNotice(KaspaStratumMethods.SetDifficulty);
        ReadWork(a);

        var timeout = TimeSpan.FromSeconds(5);
        Assert.True(await worker.AssignmentGate.WaitAsync(timeout));
        Task queued;
        KaspaJob b;
        try
        {
            queued = pool.Broadcast(a.GetJobParams());
            Assert.False(queued.IsCompleted);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            // Increasing DAA score matches the manager's installation policy;
            // the first parent stays the same but the second parent changes.
            b = manager.Current = DagJob("11", 101, 'b');
        }
        finally { worker.AssignmentGate.Release(); }
        await queued.WaitAsync(timeout);
        ReadWork(b);
        await pool.Retarget(connection, 16);
        AssertNotice(KaspaStratumMethods.SetDifficulty);
        ReadWork(b);

        void ReadWork(KaspaJob source)
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var frame));
            var work = Assert.IsType<JsonRpcRequest<object[]>>(frame);
            Assert.Equal(KaspaStratumMethods.MiningNotify, work.Method);
            var args = work.ParamsAs<object[]>();
            Assert.Equal(large ? 2 : 3, args.Length); // Neither dialect has a clean_jobs field.
            var issued = worker.GetJob(Assert.IsType<string>(args[0]));
            Assert.Same(source, issued.SourceTemplate);
            if(large)
                Assert.Equal(source.GetJobParams()[1], Assert.IsType<string>(args[1]));
            else
            {
                Assert.Equal(Assert.IsType<ulong[]>(source.GetJobParams()[2]), Assert.IsType<ulong[]>(args[1]));
                Assert.Equal(source.BlockTemplate.Header.Timestamp, Assert.IsType<long>(args[2]));
            }
            Assert.False(connection.TryReceiveQueuedMessage(out _));
        }

        static KaspaJob DagJob(string id, ulong score, char secondParent)
        {
            var root = new string('0', 64);
            var header = new Kaspad.RpcBlockHeader
            {
                Bits = 0x1d00ffff, DaaScore = score, Timestamp = 42, HashMerkleRoot = root,
                AcceptedIdMerkleRoot = root, UtxoCommitment = root, PruningPoint = root, BlueWork = "01",
                Parents = { new Kaspad.RpcBlockLevelParents { ParentHashes = { root, new string(secondParent, 64) } } }
            };
            var hash = new Sha256D();
            var job = new KaspaJob(hash, hash, hash);
            job.Init(new Kaspad.RpcBlock { Header = header }, id, 1);
            return job;
        }
    }

    [Fact]
    public async Task ValidIdentityBecomesReadyUnderGateBeforeFirstTemplateRead()
    {
        await Subscribe();
        var snapshots = 0;
        manager.OnSnapshot = () =>
        {
            snapshots++;
            Assert.Equal(0, worker.AssignmentGate.CurrentCount);
            Assert.True(worker.IsAuthorized);
            Assert.Equal(Address, worker.Miner);
            Assert.Equal("rig", worker.Worker);
        };
        await worker.AssignmentGate.WaitAsync();
        Task authorize;
        try
        {
            authorize = Request(KaspaStratumMethods.Authorize, Address + ".rig");
            Assert.False(authorize.IsCompleted);
            Assert.False(worker.IsAuthorized);
            Assert.Null(worker.Miner);
            Assert.Null(worker.Worker);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
        }
        finally { worker.AssignmentGate.Release(); }

        await authorize.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, snapshots);
        Assert.Single(worker.validJobs);
        Assert.True(connection.TryReceiveQueuedMessage(out var reply));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(reply).Result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectionKeepsLastValidatedIdentityAndQueuesOnlyDenial(bool previouslyAuthorized)
    {
        await Subscribe();
        KaspaJob previousJob = null;
        if(previouslyAuthorized)
        {
            await Request(KaspaStratumMethods.Authorize, Address + ".previous");
            Assert.True(worker.IsAuthorized);
            Assert.True(connection.TryReceiveQueuedMessage(out var ack));
            Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(ack).Result));
            AssertNotice(KaspaStratumMethods.SetDifficulty);
            AssertNotice(KaspaStratumMethods.MiningNotify);
            previousJob = Assert.Single(worker.validJobs);
        }

        await Request(KaspaStratumMethods.Authorize, "not-an-address.other");
        Assert.False(worker.IsAuthorized);
        Assert.Equal(previouslyAuthorized ? Address : null, worker.Miner);
        Assert.Equal(previouslyAuthorized ? "previous" : null, worker.Worker);
        AssertDenialOnly();
        await pool.Broadcast();
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        if(previouslyAuthorized)
            Assert.Same(previousJob, Assert.Single(worker.validJobs));
        else
            Assert.Empty(worker.validJobs);

        await Request(KaspaStratumMethods.SubmitShare);
        AssertDenialOnly();
        Assert.Equal(0, worker.Stats.ValidShares);
        bus.DidNotReceive().SendMessage<Share>(Arg.Any<Share>(), Arg.Any<string>());
        Assert.False(connection.IsDisconnectRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoginFailureDisconnect_CannotStealOrRepeatAClaim(bool otherOwner)
    {
        Assert.False(pool.ClaimLoginFailureDisconnect(connection)); // Login bans disabled.
        pool.EnableLoginBans(Substitute.For<IBanManager>());
        Assert.False(pool.ClaimLoginFailureDisconnect(connection, new CancellationToken(canceled: true)));
        Assert.False(connection.IsDisconnectRequested);

        if(otherOwner)
            Assert.True(connection.TryBeginDisconnect());
        Assert.Equal(!otherOwner, pool.ClaimLoginFailureDisconnect(connection));
        Assert.True(connection.IsDisconnectRequested);
        Assert.False(pool.ClaimLoginFailureDisconnect(connection));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedLoginDrain_OnlyLiveClientReceivesDenialAndBan(bool disconnectDuringDrain)
    {
        // The live control proves that this client can be attributed and banned.
        var client = IPAddress.Parse("192.0.2.17");
        typeof(StratumConnection).GetProperty(nameof(StratumConnection.RemoteEndpoint))
            .SetValue(connection, new IPEndPoint(client, 12345));
        var bans = Substitute.For<IBanManager>();
        bans.When(x => x.Ban(client, Arg.Any<TimeSpan>())).Do(_ => Assert.True(connection.IsDisconnectRequested));
        pool.EnableLoginBans(bans);
        await Subscribe();
        await Request(KaspaStratumMethods.Authorize, Address + ".previous");
        Assert.True(worker.IsAuthorized);
        Assert.True(connection.TryReceiveQueuedMessage(out var ack));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(ack).Result));
        AssertNotice(KaspaStratumMethods.SetDifficulty);
        AssertNotice(KaspaStratumMethods.MiningNotify);
        var sequence = connection.ResponseSequence;
        var timeout = TimeSpan.FromSeconds(5);
        Assert.True(await worker.AssignmentGate.WaitAsync(timeout));
        Task rejection;
        try
        {
            rejection = Request(KaspaStratumMethods.Authorize, "not-an-address.other");
            Assert.False(worker.IsAuthorized);
            Assert.False(rejection.IsCompleted);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            bans.DidNotReceiveWithAnyArgs().Ban(default, default);
            if(disconnectDuringDrain)
                connection.Disconnect();
        }
        finally { worker.AssignmentGate.Release(); }

        await rejection.WaitAsync(timeout);
        Assert.True(connection.IsDisconnectRequested);
        Assert.False(worker.IsAuthorized);
        Assert.Equal(Address, worker.Miner);
        Assert.Equal("previous", worker.Worker);
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
        if(disconnectDuringDrain)
        {
            Assert.Equal(sequence, connection.ResponseSequence);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            bans.DidNotReceiveWithAnyArgs().Ban(default, default);
        }
        else
        {
            Assert.Equal(sequence + 1, connection.ResponseSequence);
            AssertDenialOnly();
            bans.Received(1).Ban(client, Arg.Any<TimeSpan>());
        }
    }

    [Fact]
    public async Task RemoteDifficultyLookupFollowsSingleAckAndFailsClosed()
    {
        await Subscribe("NiceHash");
        var lookup = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.Lookup = lookup.Task;
        var authorize = Request(KaspaStratumMethods.Authorize, Address + ".rig");
        Assert.False(authorize.IsCompleted);
        Assert.True(connection.TryReceiveQueuedMessage(out var ack));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(ack).Result));
        Assert.False(worker.IsAuthorized);
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
        lookup.SetException(new StratumException(StratumError.Other, "lookup unavailable"));
        await Assert.ThrowsAsync<StratumException>(() => authorize.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(connection.IsDisconnectRequested);
        Assert.False(worker.IsAuthorized);
        Assert.Empty(worker.validJobs);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    [Fact]
    public async Task DeclinedSuccessReplyClosesEligibilityAndReleasesGate()
    {
        await Subscribe();
        connection.CompleteSendQueue();
        await Assert.ThrowsAsync<IOException>(() => Request(KaspaStratumMethods.Authorize, Address + ".rig"));
        Assert.False(worker.IsAuthorized);
        Assert.True(connection.IsDisconnectRequested);
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
        Assert.Empty(worker.validJobs);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    private async Task Subscribe(string agent = "test-miner")
    {
        await Request(KaspaStratumMethods.Subscribe, agent);
        Assert.True(worker.IsSubscribed);
        Assert.False(worker.IsAuthorized);
        Assert.Equal("1234", worker.ExtraNonce1);
        Assert.True(connection.TryReceiveQueuedMessage(out var reply));
        Assert.IsType<JsonRpcResponse<object[]>>(reply);
        AssertNotice(KaspaStratumMethods.SetExtraNonce);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    private void AssertNotice(string method)
    {
        Assert.True(connection.TryReceiveQueuedMessage(out var message));
        Assert.Equal(method, Assert.IsType<JsonRpcRequest<object[]>>(message).Method);
    }

    private void AssertDenialOnly()
    {
        Assert.True(connection.TryReceiveQueuedMessage(out var message));
        var reply = Assert.IsType<JsonRpcResponse>(message);
        Assert.Equal((int) StratumError.UnauthorizedWorker, reply.Error.Code);
        Assert.False(((JToken) reply.Result).Value<bool>());
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    private Task Request(string method, params string[] args) =>
        pool.Request(connection, new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, 1), clock.Now));

    public void Dispose() => container.Dispose();

    private sealed class TestPool(IComponentContext ctx, IMessageBus bus, IMasterClock clock,
        RecyclableMemoryStreamManager streams, TestManager jobs) : KaspaPool(ctx, new JsonSerializerSettings(),
        Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
        clock, bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), Substitute.For<IMemoryCache>()))
    {
        public void Register(StratumConnection connection) => RegisterConnection(connection);
        public KaspaWorkerContext ConnectVarDiff(StratumConnection connection)
        {
            manager = jobs;
            poolConfig.EnableInternalStratum = true;
            poolConfig.Ports = new() { [3333] = new() { Difficulty = 32, VarDiff = new() { MinDiff = 1 } } };
            OnConnect(connection, new IPEndPoint(IPAddress.Loopback, 3333));
            return connection.ContextAs<KaspaWorkerContext>();
        }
        public Task Retarget(StratumConnection connection, double difficulty) =>
            RunAssignmentAsync(connection, () => OnVarDiffUpdateAsync(connection, difficulty, default));
        public bool ClaimLoginFailureDisconnect(StratumConnection connection, CancellationToken ct = default) =>
            TryClaimLoginFailureDisconnect(connection, ct);
        public void EnableLoginBans(IBanManager bans)
        {
            clusterConfig.Banning.BanOnLoginFailure = true;
            banManager = bans;
        }
        public Task Broadcast(object[] notice = null) => OnNewJobAsync(notice ?? new object[] { "template" });
        public Task<double?> Lookup { get; set; }
        protected override Task<double?> GetNicehashStaticMinDiff(WorkerContextBase context, string coinName,
            string algoName, CancellationToken ct) => Lookup ?? base.GetNicehashStaticMinDiff(context, coinName, algoName, ct);

        public Task Request(StratumConnection connection, Timestamped<JsonRpcRequest> request)
        {
            manager = jobs;
            return OnRequestAsync(connection, request, default);
        }
    }

    private sealed class TestManager : KaspaJobManager
    {
        public TestManager(IComponentContext ctx, IMessageBus bus, IMasterClock clock, IExtraNonceProvider nonce)
            : base(ctx, bus, clock, nonce)
        {
            typeof(KaspaJobManager).GetField("network", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(this, "mainnet");
            currentJob = new Template(new Sha256D());
        }

        public Action OnSnapshot { get; set; }
        public KaspaJob Current { get => currentJob; set => currentJob = value; }
        public override KaspaJob GetJobForStratum()
        {
            var selected = base.GetJobForStratum();
            OnSnapshot?.Invoke();
            return selected;
        }
    }

    private sealed class Template : KaspaJob
    {
        public Template(IHashAlgorithm hash, string id = "1", int limit = 128) : base(hash, hash, hash)
        {
            JobId = id;
            jobParams = new object[] { JobId, "header", new ulong[4], 1L };
            blockTargetValue = uint256.Parse((KaspaConstants.Diff1b / limit).ToString("x64"));
            shareMultiplier = 1;
        }
    }
}
