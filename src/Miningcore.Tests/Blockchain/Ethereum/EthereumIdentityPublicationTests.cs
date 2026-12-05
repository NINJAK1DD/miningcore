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
using Miningcore.Blockchain.Ethereum;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Ethash;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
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
    [InlineData("eth")]
    [InlineData("ctxc")]
    public async Task DefaultConfigurationRefusesV1BeforeAdmissionOrWork(string prefix)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        using var ctx = CreateContainer();
        var (pool, jobs, connection, worker) = CreateSession(ctx, Substitute.For<IMessageBus>(), clock, prefix, enableV1: false);
        jobs.OnSnapshot = () => throw new InvalidOperationException("Disabled protocol selected work");
        var address = "0x" + new string('A', 40);
        var budget = worker.DifficultyRequests;
        for(var i = 0; i < Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.Capacity; i++)
            budget.TryAcquire();
        foreach(var suffix in new[] { EthereumStratumMethods.SubmitLogin, EthereumStratumMethods.GetWork,
                    EthereumStratumMethods.SubmitWork })
        {
            var method = prefix + suffix;
            await pool.Request(connection, new Timestamped<JsonRpcRequest>(
                new JsonRpcRequest(method, new[] { address + ".rig", "d=64" }, 7), clock.Now));
            Assert.True(connection.TryReceiveQueuedMessage(out var reply));
            var denial = Assert.IsType<JsonRpcResponse>(reply);
            Assert.Equal(7, denial.Id);
            Assert.Equal("Unsupported request " + method, denial.Error.Message);
        }
        await pool.Broadcast();
        Assert.False(worker.IsAuthorized);
        Assert.False(worker.IsSubscribed);
        Assert.Equal(0, worker.ProtocolVersion);
        Assert.Null(worker.ExtraNonce1);
        Assert.Empty(worker.validJobs);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.False(connection.IsDisconnectRequested);
    }

    [Theory]
    [InlineData("eth")]
    [InlineData("ctxc")]
    public async Task V2RetryPreservesIssuedNonceAndHashrateAcknowledgement(string prefix)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        using var ctx = CreateContainer();
        var (pool, jobs, connection, worker) = CreateSession(ctx, Substitute.For<IMessageBus>(), clock, prefix, enableV1: false);
        var cache = new NonceProbe();
        var ethash = Substitute.For<IEthashLight>();
        ethash.GetCacheAsync(Arg.Any<ILogger>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(cache);
        jobs.Current = new EthereumJob("work", new EthereumBlockTemplate { Header = "0x" + new string('1', 64),
            Seed = "0x" + new string('2', 64), Target = new string('0', 63) + "1", Height = 1 },
            LogManager.GetCurrentClassLogger(), ethash);
        Task Request(string method, int id, params string[] args) => pool.Request(connection,
            new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, id), clock.Now));
        T Read<T>()
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var item));
            return Assert.IsType<T>(item);
        }

        await Request(EthereumStratumMethods.Subscribe, 1, "original-agent", EthereumConstants.EthereumStratumVersion);
        var original = Read<JsonRpcResponse<object[]>>();
        Assert.Equal("1234", original.ResultAs<object[]>()[1]);
        await Request(EthereumStratumMethods.Authorize, 2, "0x" + new string('a', 40) + ".rig");
        Assert.True(Assert.IsType<bool>(Read<JsonRpcResponse<object>>().Result));
        Assert.Equal(EthereumStratumMethods.SetDifficulty, Read<JsonRpcRequest<object[]>>().Method);
        var work = Read<JsonRpcRequest<object[]>>();
        Assert.Equal(EthereumStratumMethods.MiningNotify, work.Method);
        var jobId = Assert.IsType<string>(work.ParamsAs<object[]>()[0]);
        var issued = worker.GetJob(jobId);
        Assert.NotNull(issued);
        await Request(EthereumStratumMethods.Subscribe, 3, "NiceHash/retry", EthereumConstants.EthereumStratumVersion);
        var retry = Read<JsonRpcResponse<object[]>>();
        Assert.Equal(3, retry.Id);
        Assert.True(JToken.DeepEquals(JToken.FromObject(original.Result), JToken.FromObject(retry.Result)));
        await Request(prefix + EthereumStratumMethods.SubmitHashrate, 4, "0x1");
        var ack = Read<JsonRpcResponse<object>>();
        Assert.Equal(4, ack.Id);
        Assert.True(Assert.IsType<bool>(ack.Result));
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.True(worker.IsSubscribed && worker.IsAuthorized);
        Assert.Equal(2, worker.ProtocolVersion);
        Assert.Same(issued, Assert.Single(worker.validJobs));
        var share = await jobs.SubmitShareV2Async(connection, new[] { "rig", jobId, "000000000001" }, default);
        Assert.Equal(0x1234000000000001UL, cache.Nonce);
        Assert.Equal("original-agent", share.UserAgent);
        Assert.False(share.IsBlockCandidate);
        Assert.Equal(EthereumConstants.Pow2x32, share.Difficulty);
    }

    private sealed class NonceProbe : IEthashCache
    {
        public ulong? Nonce { get; private set; }
        public bool Compute(ILogger logger, byte[] header, ulong nonce, out byte[] mix, out byte[] result)
        {
            Nonce = nonce;
            mix = new byte[32];
            result = new byte[32];
            result[^1] = 2; // Valid at issued difficulty, above the candidate target of one.
            return true;
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData("eth")]
    [InlineData("ctxc")]
    public async Task V1LoginBudgetRefusesHintButAllowsOrdinaryRelogin(string prefix)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        using var ctx = CreateContainer();
        var (pool, _, connection, worker) = CreateSession(ctx, Substitute.For<IMessageBus>(), clock, prefix);
        Task Login(int id, char address, string password) => pool.Request(connection, new Timestamped<JsonRpcRequest>(
            new JsonRpcRequest(prefix + EthereumStratumMethods.SubmitLogin, new[] { "0x" + new string(address, 40) + ".rig", password }, id), clock.Now));
        for(var i = 1; i < Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.Capacity; i++)
            worker.DifficultyRequests.TryAcquire();
        await Login(1, 'a', "x;d=16;other=1");
        Assert.True(connection.TryReceiveQueuedMessage(out var first));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(first).Result));
        Assert.Equal(16, worker.Difficulty);
        await Login(2, 'b', "d=64");
        Assert.True(connection.TryReceiveQueuedMessage(out var rejected));
        var error = Assert.IsType<JsonRpcResponse>(rejected);
        Assert.Equal(2, error.Id);
        Assert.Equal("Too many difficulty requests; retry later", error.Error.Message);
        Assert.Equal("0x" + new string('a', 40), worker.Miner);
        Assert.Equal(16, worker.Difficulty);
        Assert.False(worker.HasPendingDifficulty);
        Assert.True(worker.IsAuthorized);
        await Login(3, 'b', "password=64;d=128junk");
        Assert.True(connection.TryReceiveQueuedMessage(out var allowed));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(allowed).Result));
        Assert.Equal("0x" + new string('b', 40), worker.Miner);
        Assert.Equal(16, worker.Difficulty);
        Assert.Equal("1234", worker.ExtraNonce1);
        Assert.Empty(worker.validJobs);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedCrossProtocolLoginDoesNotRevokeEstablishedIdentity(bool v2)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        using var ctx = CreateContainer();
        var (pool, _, connection, worker) = CreateSession(ctx, Substitute.For<IMessageBus>(), clock);
        Task Request(string method, params string[] args) => pool.Request(connection,
            new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, 1), clock.Now));
        if(v2)
            await Request(EthereumStratumMethods.Subscribe, "test-miner", EthereumConstants.EthereumStratumVersion);
        var address = "0x" + new string('a', 40);
        await Request(v2 ? EthereumStratumMethods.Authorize : "eth_submitLogin", address + ".rig");
        Assert.True(worker.IsAuthorized && worker.IsSubscribed);
        while(connection.TryReceiveQueuedMessage(out _)) { }
        var nonce = worker.ExtraNonce1;
        await Request(v2 ? "eth_submitLogin" : EthereumStratumMethods.Authorize, address + ".other");
        Assert.True(connection.TryReceiveQueuedMessage(out var reply));
        Assert.Equal("protocol mismatch", Assert.IsType<JsonRpcResponse>(reply).Error.Message);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.True(worker.IsAuthorized && worker.IsSubscribed);
        Assert.Equal(v2 ? 2 : 1, worker.ProtocolVersion);
        Assert.Equal("rig", worker.Worker);
        Assert.Equal(nonce, worker.ExtraNonce1);
        Assert.False(connection.IsDisconnectRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedV2SubscriptionPreservesV1PushAndPoll(bool wellFormed)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        using var ctx = CreateContainer();
        var (pool, _, connection, worker) = CreateSession(ctx, Substitute.For<IMessageBus>(), clock);
        Task Request(string method, int id, params string[] args) => pool.Request(connection,
            new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, id), clock.Now));
        await Request("eth_submitLogin", 1, "0x" + new string('A', 40) + ".rig");
        Assert.True(connection.TryReceiveQueuedMessage(out var login));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(login).Result));
        var nonce = worker.ExtraNonce1;
        await Request(EthereumStratumMethods.Subscribe, 2, wellFormed
            ? new[] { "other-agent", EthereumConstants.EthereumStratumVersion } : Array.Empty<string>());
        Assert.True(connection.TryReceiveQueuedMessage(out var reply));
        var error = Assert.IsType<JsonRpcResponse>(reply);
        Assert.Equal(2, error.Id);
        Assert.Equal((int) StratumError.MinusOne, error.Error.Code);
        Assert.Equal(1, worker.ProtocolVersion);
        Assert.True(worker.IsAuthorized && worker.IsSubscribed);
        Assert.Equal(nonce, worker.ExtraNonce1);
        await pool.Broadcast();
        await Request("eth_getWork", 3);
        Assert.True(connection.TryReceiveQueuedMessage(out var push));
        Assert.True(connection.TryReceiveQueuedMessage(out var poll));
        var pushed = Assert.IsType<JsonRpcResponse<object[]>>(push);
        var polled = Assert.IsType<JsonRpcResponse<object[]>>(poll);
        Assert.Equal(0, pushed.Id);
        Assert.Equal(3, polled.Id);
        Assert.True(JToken.DeepEquals(JToken.FromObject(pushed.Result), JToken.FromObject(polled.Result)));
        Assert.False(connection.TryReceiveQueuedMessage(out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task ValidatedIdentityPrecedesFirstWorkAndLoginKeepsItsProtocolShape(int version) =>
        CheckRejectedReloginAsync(version, missingId: false);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task MissingIdReloginRevokesAuthorizationButOrdinaryRequestDenialDoesNot(int version) =>
        CheckRejectedReloginAsync(version, missingId: true);

    private static async Task CheckRejectedReloginAsync(int version, bool missingId)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        var bus = Substitute.For<IMessageBus>();
        using var ctx = CreateContainer();
        var prefix = missingId ? "ctxc" : "eth";
        var (pool, jobs, connection, worker) = CreateSession(ctx, bus, clock, prefix);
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
        var login = version == 1 ? prefix + EthereumStratumMethods.SubmitLogin : EthereumStratumMethods.Authorize;
        var poll = prefix + EthereumStratumMethods.GetWork;
        var submit = version == 1 ? prefix + EthereumStratumMethods.SubmitWork : EthereumStratumMethods.SubmitShare;
        await Request(login, address + ".rig");
        Assert.True(worker.IsAuthorized);
        Assert.Equal(version, worker.ProtocolVersion);
        AssertReply(true);

        if(version == 1)
        {
            Assert.Equal(0, snapshots);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            Assert.Equal("1234", worker.ExtraNonce1);
            await Request(poll);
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
        if(missingId)
        {
            // Same pre-reply failure, different methods: only the login revokes the existing identity.
            await RequestWithoutId(submit);
            AssertMissingIdDenial(StratumError.MinusOne);
            Assert.True(worker.IsAuthorized);
            await RequestWithoutId(login, address + ".other");
            AssertMissingIdDenial(version == 1 ? StratumError.Other : StratumError.MinusOne);
        }
        else
        {
            await Request(login, "not-an-address.other");
            AssertReply(false);
        }
        Assert.False(worker.IsAuthorized);
        Assert.Equal(address.ToLowerInvariant(), worker.Miner);
        Assert.Equal("rig", worker.Worker);
        await pool.Broadcast();
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.Same(previousJob, Assert.Single(worker.validJobs));
        Assert.Equal(1, snapshots);
        if(version == 1)
        {
            var difficulty = worker.Difficulty;
            worker.EnqueueNewDifficulty(difficulty * 2);
            var sequence = connection.ResponseSequence;
            await pool.Request(connection, new Timestamped<JsonRpcRequest>(
                new JsonRpcRequest(poll, Array.Empty<string>(), 47), clock.Now));
            Assert.True(connection.TryReceiveQueuedMessage(out var reply));
            var denial = Assert.IsType<JsonRpcResponse>(reply);
            Assert.Equal(47, denial.Id);
            Assert.Equal((int) StratumError.UnauthorizedWorker, denial.Error.Code);
            Assert.False(((JToken) denial.Result).Value<bool>());
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            Assert.Equal(sequence + 1, connection.ResponseSequence);
            Assert.Equal(difficulty, worker.Difficulty);
            Assert.Equal(difficulty * 2, worker.PendingDifficulty);
            Assert.Same(previousJob, Assert.Single(worker.validJobs));
            Assert.Equal(1, snapshots);
            Assert.False(connection.IsDisconnectRequested);
        }
        await Request(submit);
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

        Task RequestWithoutId(string method, params string[] args) => pool.Request(connection,
            new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, null), clock.Now));

        void AssertMissingIdDenial(StratumError code)
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var denial = Assert.IsType<JsonRpcResponse>(message);
            Assert.Null(denial.Id);
            Assert.Equal((int) code, denial.Error.Code);
            Assert.Equal("missing request id", denial.Error.Message);
            Assert.False(((JToken) denial.Result).Value<bool>());
            Assert.False(connection.TryReceiveQueuedMessage(out _));
        }

        void AssertReply(bool expected)
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var reply = Assert.IsType<JsonRpcResponse<object>>(message);
            Assert.Equal(expected, Assert.IsType<bool>(reply.Result));
            Assert.Null(reply.Extra["error"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V1WorkPushDoesNotConsumeConcurrentRequestDenial(bool retarget)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        using var ctx = CreateContainer();
        var (pool, jobs, connection, worker) = CreateSession(ctx, Substitute.For<IMessageBus>(), clock);
        await Request("eth_submitLogin", 1, "0x" + new string('A', 40) + ".rig");
        Assert.True(worker.IsAuthorized);
        Assert.True(connection.TryReceiveQueuedMessage(out var login));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(login).Result));

        var sequence = connection.ResponseSequence;
        await Request("eth_getWork", 0);
        AssertWorkEnvelope();
        Assert.Equal(sequence + 1, connection.ResponseSequence); // Solicited, even with id 0.
        Assert.False(connection.TryReceiveQueuedMessage(out _));

        // Pause the real push while it owns the assignment gate but before enqueue.
        // The rejected request snapshots the sequence, revokes readiness, then waits for that gate.
        var timeout = TimeSpan.FromSeconds(10);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        jobs.OnSnapshot = () =>
        {
            entered.TrySetResult();
            if(!resume.Wait(timeout))
                throw new TimeoutException("Work push was not released");
        };
        var push = Task.Run(() => retarget ? pool.Retarget(connection) : pool.Broadcast());
        Task denial;
        try
        {
            await entered.Task.WaitAsync(timeout);
            denial = Request("eth_submitLogin", 47); // Missing login argument: one ordinary denial.
            Assert.False(worker.IsAuthorized);
            Assert.False(denial.IsCompleted);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
        }
        finally { resume.Set(); }
        await Task.WhenAll(push, denial).WaitAsync(timeout);

        AssertWorkEnvelope();
        Assert.True(connection.TryReceiveQueuedMessage(out var rejected));
        var error = Assert.IsType<JsonRpcResponse>(rejected);
        Assert.Equal(47, error.Id);
        Assert.Equal((int) StratumError.MinusOne, error.Error.Code);
        Assert.False(((JToken) error.Result).Value<bool>());
        Assert.Equal(sequence + 2, connection.ResponseSequence); // Only the poll and denial counted.
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.False(connection.IsDisconnectRequested);

        Task Request(string method, int id, params string[] args) => pool.Request(connection,
            new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, id), clock.Now));

        void AssertWorkEnvelope()
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var actual = JObject.FromObject(Assert.IsType<JsonRpcResponse<object[]>>(message));
            var expected = new JObject { ["id"] = 0, ["error"] = JValue.CreateNull(),
                ["result"] = JArray.FromObject(jobs.GetWorkParamsForStratum(worker)) };
            Assert.True(JToken.DeepEquals(expected, actual), actual.ToString());
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FallingTemplateBindsFirstWorkBroadcastAndRetarget(int version)
    {
        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        using var ctx = CreateContainer();
        var high = Template('a', 128);
        var (pool, jobs, connection, worker) = CreateSession(ctx, Substitute.For<IMessageBus>(), clock, initialTemplate: high);
        Assert.Equal(32d, worker.Difficulty);
        if(version == 2)
        {
            await Request(EthereumStratumMethods.Subscribe, "test-miner", EthereumConstants.EthereumStratumVersion);
            Assert.IsType<JsonRpcResponse<object[]>>(Read());
        }

        var reads = 0;
        jobs.OnSnapshot = () => { reads++; jobs.Current = high; }; // Manager advances immediately after selection.
        var first = jobs.Current = Template('b', 8);
        await pool.Broadcast();
        Assert.Equal(0, reads);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        await Request(version == 1 ? "eth_submitLogin" : EthereumStratumMethods.Authorize, "0x" + new string('A', 40));
        Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(Read()).Result));
        if(version == 1)
        {
            Assert.Equal(0, reads); // V1 login itself owns no job.
            await Request("eth_getWork");
        }
        CheckWork(first, 8, 1, 37);
        var second = jobs.Current = Template('c', 4);
        await pool.Broadcast();
        CheckWork(second, 4, 2, 0);
        var third = jobs.Current = Template('d', 2);
        await pool.Retarget(connection, 64);
        CheckWork(third, 2, 3, 0);

        Task Request(string method, params string[] args) => pool.Request(connection,
            new Timestamped<JsonRpcRequest>(new JsonRpcRequest(method, args, 37), clock.Now));
        object Read()
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var item));
            return item;
        }
        void CheckWork(EthereumJob source, double expected, int expectedReads, int v1Id)
        {
            Assert.Equal(expectedReads, reads);
            Assert.Equal(expected, worker.Difficulty);
            if(version == 1)
            {
                var work = Assert.IsType<JsonRpcResponse<object[]>>(Read());
                Assert.Equal(v1Id, work.Id);
                var payload = work.ResultAs<object[]>();
                Assert.Equal(source.BlockTemplate.Header, payload[0]);
                Assert.Equal(source.BlockTemplate.Seed, payload[1]);
                var target = Assert.IsType<string>(payload[2]);
                Assert.StartsWith("0x", target);
                Assert.Equal(EthereumConstants.BigMaxValue / (EthereumConstants.BigPow2x32 * (int) expected),
                    System.Numerics.BigInteger.Parse("0" + target[2..], System.Globalization.NumberStyles.HexNumber));
            }
            else
            {
                var diff = Assert.IsType<JsonRpcRequest<object[]>>(Read());
                Assert.Equal(EthereumStratumMethods.SetDifficulty, diff.Method);
                Assert.Equal(expected, Assert.IsType<double>(Assert.Single(diff.ParamsAs<object[]>())));
                var notice = Assert.IsType<JsonRpcRequest<object[]>>(Read());
                Assert.Equal(EthereumStratumMethods.MiningNotify, notice.Method);
                Assert.Equal(source.GetJobParamsForStratum(), notice.ParamsAs<object[]>());
            }
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            var issued = worker.GetJob(source.Id);
            Assert.Same(source, issued);
            var receipt = worker.CaptureShareReceipt();
            worker.SetDifficulty(128); // A live fallback cannot credit this proof.
            using(worker.UseShareReceipt(receipt))
                Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, issued));
            worker.SetDifficulty(expected);
        }
        static EthereumJob Template(char id, int limit) => new(id.ToString(), new EthereumBlockTemplate
        {
            Header = "0x" + new string(id, 64), Seed = "0x" + new string('0', 64), Height = 1,
            Target = (EthereumConstants.BigMaxValue / (EthereumConstants.BigPow2x32 * limit)).ToString("x64"),
        }, LogManager.GetCurrentClassLogger(), null);
    }

    private static IContainer CreateContainer()
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        return builder.Build();
    }

    private static (TestPool, TestManager, StratumConnection, EthereumWorkerContext) CreateSession(
        IComponentContext ctx, IMessageBus bus, IMasterClock clock, string prefix = "eth", EthereumJob initialTemplate = null,
        bool enableV1 = true)
    {
        var streams = new RecyclableMemoryStreamManager();
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns("1234", "abcd");
        var jobs = new TestManager(ctx, bus, clock, nonce);
        var pool = new TestPool(ctx, bus, clock, streams);
        typeof(EthereumPool).GetField("manager", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(pool, jobs);
        var coin = Substitute.For<EthereumCoinTemplate>();
        coin.RpcMethodPrefix = prefix;
        coin.GetAlgorithmName().Returns("ethash");
        pool.Configure(new PoolConfig { Id = "ethereum-identity", Template = coin,
            EnableAsicBoost = true, Extra = enableV1 ? new Dictionary<string, object> { ["enableEthashStratumV1"] = true } : null },
            new ClusterConfig { Banning = new ClusterBanningConfig { BanOnLoginFailure = false } });
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, "ethereum-identity", false);
        if(initialTemplate != null)
        {
            jobs.Current = initialTemplate;
            pool.ConnectVarDiff(connection);
        }
        else
        {
            var worker = new EthereumWorkerContext();
            worker.Init(1, null, clock);
            connection.SetContext(worker);
        }
        connection.IsAlive = true;
        pool.Register(connection);
        return (pool, jobs, connection, connection.ContextAs<EthereumWorkerContext>());
    }

    private sealed class TestPool(IComponentContext ctx, IMessageBus bus, IMasterClock clock,
        RecyclableMemoryStreamManager streams) : EthereumPool(ctx, new JsonSerializerSettings(),
        Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
        clock, bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), Substitute.For<IMemoryCache>()))
    {
        public void Register(StratumConnection connection) => RegisterConnection(connection);
        public Task Broadcast() => OnNewJobAsync();
        public Task Retarget(StratumConnection connection, double difficulty = 2) =>
            RunAssignmentAsync(connection, () => OnVarDiffUpdateAsync(connection, difficulty, default));
        public void ConnectVarDiff(StratumConnection connection)
        {
            poolConfig.EnableInternalStratum = true;
            poolConfig.Ports = new() { [3333] = new() { Difficulty = 32, VarDiff = new() { MinDiff = 1 } } };
            OnConnect(connection, new IPEndPoint(IPAddress.Loopback, 3333));
        }
        public Task Request(StratumConnection connection, Timestamped<JsonRpcRequest> request) =>
            OnRequestAsync(connection, request, default);
    }

    private sealed class TestManager : EthereumJobManager
    {
        public TestManager(IComponentContext ctx, IMessageBus bus, IMasterClock clock, IExtraNonceProvider nonce)
            : base(ctx, clock, bus, nonce)
        {
            poolConfig = new PoolConfig { Id = "ethereum-identity" };
            clusterConfig = new ClusterConfig { ClusterName = "lab" };
            currentJob = new EthereumJob("1", new EthereumBlockTemplate { Header = "0x" + new string('1', 64),
                Seed = "0x" + new string('2', 64), Target = new string('1', 64), Height = 1 },
                LogManager.GetCurrentClassLogger(), null);
        }

        public Action OnSnapshot { get; set; }
        public EthereumJob Current { set => currentJob = value; }
        public override EthereumJob GetJobForStratum()
        {
            var selected = base.GetJobForStratum();
            OnSnapshot?.Invoke();
            return selected;
        }
    }
}
