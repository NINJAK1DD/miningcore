using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.BitcoinBlake2b;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.BitcoinBlake2b;

public partial class BitcoinBlake2bDifficultyBudgetTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigureMutation_SerializesBroadcastAndImmediateVarDiff(bool immediateVarDiff)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        await wire.AuthorizeAsync();
        var mutated = Signal();
        var release = Signal();
        var waiting = Signal();
        wire.AfterConfigure = async () =>
        {
            wire.AfterConfigure = null;
            mutated.TrySetResult();
            await release.Task.WaitAsync(BarrierTimeout);
        };
        wire.AssignmentWaiting = () => waiting.TrySetResult();
        Task competing = null;
        try
        {
            await Send(wire, true, 3e-9);
            await mutated.Task.WaitAsync(BarrierTimeout);
            Assert.Equal(3e-9, wire.Connection.Context.Difficulty);
            Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
            competing = immediateVarDiff ? wire.UpdateVarDiffAsync(4e-9) :
                wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false));
            // Signaled only after WaitAsync encounters an already-held assignment gate.
            await waiting.Task.WaitAsync(BarrierTimeout);
            Assert.False(competing.IsCompleted);
            Assert.Equal(1, wire.JobsCreated);
            Assert.Equal(3e-9, wire.Connection.Context.Difficulty);
        }
        finally { release.TrySetResult(); }
        await competing.WaitAsync(BarrierTimeout);
        await Assignment(wire, 3e-9);
        if(immediateVarDiff)
            await Assignment(wire, 4e-9);
        else
            AssertNotifyDifficulty(await wire.ReadAsync(), 3e-9);
        await Fence(wire);
    }

    [Theory]
    [InlineData("mining.configure")]
    [InlineData("mining.suggest_difficulty")]
    [InlineData("mining.authorize")]
    public async Task PendingVarDiffAnnouncement_CannotSnapshotConcurrentMinerDifficulty(string method)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        await wire.AuthorizeAsync();
        var snapshotReached = Signal();
        var waiting = Signal();
        using var release = new ManualResetEventSlim();
        wire.BeforeCreateJob = () =>
        {
            wire.BeforeCreateJob = null;
            snapshotReached.TrySetResult();
            Assert.True(release.Wait(BarrierTimeout));
        };
        wire.AssignmentWaiting = () => waiting.TrySetResult();
        wire.Connection.Context.EnqueueNewDifficulty(2e-9);
        var broadcast = Task.Run(() => wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false)));
        try
        {
            await snapshotReached.Task.WaitAsync(BarrierTimeout);
            var announcement = await wire.ReadAsync();
            Assert.Equal("mining.set_difficulty", announcement["method"].Value<string>());
            Assert.Equal(2e-9, announcement["params"][0].Value<double>());
            if(method == "mining.authorize")
                await wire.SendRequestAsync(method, "test.worker", Password(4e-9));
            else
                await Send(wire, method == "mining.configure", 4e-9);
            await waiting.Task.WaitAsync(BarrierTimeout);
            Assert.Equal(2e-9, wire.Connection.Context.Difficulty);
        }
        finally { release.Set(); }
        await broadcast.WaitAsync(BarrierTimeout);
        // Authorize may acknowledge before entering its assignment gate. Every
        // notify must still match the most recently announced wire difficulty.
        var latestDifficulty = 2e-9;
        var snapshots = new List<double>();
        var responses = 0;
        for(var i = 0; i < 4; i++)
        {
            var message = await wire.ReadAsync();
            switch(message["method"]?.Value<string>())
            {
                case "mining.set_difficulty":
                    latestDifficulty = message["params"][0].Value<double>();
                    break;
                case "mining.notify":
                    AssertNotifyDifficulty(message, latestDifficulty);
                    snapshots.Add(latestDifficulty);
                    break;
                default:
                    Assert.Null(message["error"]);
                    responses++;
                    break;
            }
        }
        Assert.Equal(1, responses);
        Assert.Equal(new[] { 2e-9, 4e-9 }, snapshots);
        await Fence(wire);
    }

    [Fact]
    public async Task AuthorizationRpc_DoesNotHoldAssignmentGate()
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        await wire.AuthorizeAsync();
        var validating = Signal();
        var release = Signal();
        manager.BeforeValidation = async () =>
        {
            validating.TrySetResult();
            await release.Task.WaitAsync(BarrierTimeout);
        };
        try
        {
            await wire.SendRequestAsync("mining.authorize", "test.worker", Password(4e-9));
            await validating.Task.WaitAsync(BarrierTimeout);
            await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false)).WaitAsync(BarrierTimeout);
            AssertNotifyDifficulty(await wire.ReadAsync(), 1e-9);
        }
        finally { release.TrySetResult(); }
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await Assignment(wire, 4e-9);
        await Fence(wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubscribeFirst_AuthorizeCatchesUpWithoutRepeatingAnUnchangedBlake2bAssignment(bool refresh)
    {
        var (config, manager, clock, bus) = Fixture("1c3fffc0"); // A has difficulty 4.
        var template = (BitcoinBlake2bJob) manager.GetJobForStratum();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, difficulty: 8,
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1 });
        if(refresh)
        {
            var (_, replacement, _, _) = Fixture("1d00ffff", "replacement", nextBlock: true);
            var next = (BitcoinBlake2bJob) replacement.GetJobForStratum();
            await wire.SubscribeAcrossSkippedFanoutAsync(() =>
            {
                manager.SetCurrentJob(next);
                return next;
            });
        }
        else
        {
            await wire.SendRequestAsync("mining.subscribe", "worker");
            Assert.NotNull((await wire.ReadAsync())["result"]);
        }
        var firstFrame = await Assignment(wire, 4);
        Assert.True(JToken.DeepEquals(firstFrame["params"], JArray.FromObject(template.ForDifficulty(4).GetJobParams(true))));
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var initial = Assert.Single(context.validJobs);
        Assert.Same(template.BlockTemplate, initial.BlockTemplate);
        Assert.Equal(template.ForDifficulty(4).JobId, initial.JobId);
        await Fence(wire);
        Assert.True(await context.AssignmentGate.WaitAsync(BarrierTimeout));
        try
        {
            await wire.SendRequestAsync("mining.authorize", "test.worker", "ordinary");
            Assert.True((await wire.ReadAsync().WaitAsync(BarrierTimeout))["result"].Value<bool>());
            Assert.False(context.IsAuthorized);
        }
        finally { context.AssignmentGate.Release(); }
        if(refresh)
        {
            var nextFrame = await Assignment(wire, 1);
            var next = (BitcoinBlake2bJob) manager.GetJobForStratum();
            Assert.True(JToken.DeepEquals(nextFrame["params"], JArray.FromObject(next.ForDifficulty(1).GetJobParams(true))));
            var issued = context.GetJob(next.ForDifficulty(1).JobId);
            Assert.Same(next.BlockTemplate, issued.BlockTemplate);
            Assert.Equal(1d, context.Difficulty);
            Assert.Same(initial, context.GetJob(template.ForDifficulty(4).JobId));
        }
        await Fence(wire);
        Assert.True(context.IsAuthorized);
        Assert.Equal(refresh ? 2 : 1, wire.JobsCreated);
    }

    [Fact]
    public async Task QueuedBroadcast_Blake2bUsesActualParentNotTheMaskedWireHashOrOldFlag()
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus);
        await wire.AuthorizeAsync();
        await Subscribe(wire);
        BitcoinJob Advance(string id, char parent)
        {
            var (_, next, _, _) = Fixture(jobId: id, nextBlock: true, parentHash: parent);
            var source = (BitcoinBlake2bJob) next.GetJobForStratum();
            manager.SetCurrentJob(source);
            return source;
        }
        var a = manager.GetJobForStratum();
        var b = await wire.CheckQueuedCleanFlagAsync(a.GetJobParams(false), () => Advance("new", '3'), true);
        var refresh = await wire.CheckQueuedCleanFlagAsync(b.GetJobParams(true), () => Advance("refresh", '3'), false);
        await wire.CheckQueuedCleanFlagAsync(refresh.GetJobParams(false), () => Advance("reorg", '4'), true);
        await Fence(wire);
    }

    [Fact]
    public async Task AuthorizeFirstBlake2b_SubscriptionAnnouncesAndBindsFirstJobAtFallingCeiling()
    {
        var (config, manager, clock, bus) = Fixture("1c0ffff0");
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, difficulty: 8,
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1 });
        await wire.AuthorizeAsync();
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        worker.EnqueueNewDifficulty(12);
        var (_, next, _, _) = Fixture("1d00ffff", "next", nextBlock: true);
        var template = (BitcoinBlake2bJob) next.GetJobForStratum();
        manager.SetCurrentJob(template);
        await wire.AnnounceJobAsync(template.GetJobParams(true));
        Assert.Empty(worker.validJobs);
        await wire.SendRequestAsync("mining.subscribe", "worker");
        Assert.NotNull((await wire.ReadAsync())["result"]);
        await Assignment(wire, 1);
        var job = Assert.Single(worker.validJobs);
        Assert.Same(template.BlockTemplate, job.BlockTemplate);
        Assert.Equal(template.ForDifficulty(1).JobId, job.JobId);
        Assert.False(worker.HasPendingDifficulty);
        await Fence(wire);
        Assert.Equal(1, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissedBlake2bBlockAtAuthorize_BindsOneCleanJobToFinalDifficulty(bool useStatic)
    {
        var (config, manager, clock, bus) = Fixture("1c0ffff0");
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, difficulty: 8,
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1 });
        await Subscribe(wire);
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var old = Assert.Single(worker.validJobs);
        worker.EnqueueNewDifficulty(12);
        var (_, next, _, _) = Fixture("1d00ffff", "next", nextBlock: true);
        var template = (BitcoinBlake2bJob) next.GetJobForStratum();
        manager.SetCurrentJob(template);
        await wire.AnnounceJobAsync(template.GetJobParams(true));
        Assert.Equal(1, wire.JobsCreated);

        await wire.SendRequestAsync("mining.authorize", "test.worker", useStatic ? "d=4" : "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        var expected = useStatic ? 4d : 1d;
        var set = await wire.ReadAsync();
        Assert.Equal("mining.set_difficulty", set["method"].Value<string>());
        Assert.Equal(expected, set["params"][0].Value<double>());
        var notify = await wire.ReadAsync();
        AssertNotifyDifficulty(notify, expected);
        Assert.True(JToken.DeepEquals(notify["params"], JArray.FromObject(template.ForDifficulty(expected).GetJobParams(true))));
        Assert.Same(template.BlockTemplate, worker.GetJob(notify["params"][0].Value<string>()).BlockTemplate);
        Assert.Same(old, worker.GetJob(old.JobId));
        Assert.Equal(useStatic, worker.VarDiff == null);
        Assert.False(worker.HasPendingDifficulty);
        await Fence(wire);
        Assert.Equal(2, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstAuthorization_ValidationCompletingAfterClosureCannotReplyOrPublish(bool poolFault)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus);
        await Subscribe(wire);
        var validating = Signal();
        var resume = Signal();
        manager.BeforeValidation = () =>
        {
            validating.TrySetResult();
            return resume.Task.WaitAsync(BarrierTimeout);
        };
        var sequence = wire.Connection.ResponseSequence;
        var authorization = wire.DispatchBufferedAsync("mining.authorize", "test.worker", "ordinary");
        try
        {
            await validating.Task.WaitAsync(BarrierTimeout);
            if(poolFault)
                wire.FailJobPipeline();
            else
                wire.Connection.TryBeginDisconnect();
        }
        finally { resume.TrySetResult(); }
        await authorization.WaitAsync(BarrierTimeout);
        Assert.False(wire.Connection.Context.IsAuthorized);
        Assert.Null(wire.Connection.Context.Miner);
        Assert.Equal(sequence, wire.Connection.ResponseSequence);
        Assert.Equal(1, wire.JobsCreated);
    }

    [Fact]
    public async Task RejectedLogin_DrainsAssignmentGateAndQueuedBroadcastRechecksAuthorization()
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            cluster: new ClusterConfig { Banning = new ClusterBanningConfig { BanOnLoginFailure = false } });
        await Subscribe(wire);
        await wire.AuthorizeAsync();
        var worker = wire.Connection.Context;
        var responses = wire.Connection.ResponseSequence;
        var waiting = Signal();
        wire.AssignmentWaiting = () => waiting.TrySetResult();
        await worker.AssignmentGate.WaitAsync();
        Task broadcast;
        try
        {
            broadcast = wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(true));
            await waiting.Task.WaitAsync(BarrierTimeout);
            var draining = Signal();
            wire.AssignmentWaiting = () => draining.TrySetResult();
            manager.AddressValid = false;
            await wire.SendRequestAsync("mining.authorize", "other.worker", "x");
            await draining.Task.WaitAsync(BarrierTimeout);
            Assert.False(worker.IsAuthorized);
            Assert.Equal(responses, wire.Connection.ResponseSequence);
        }
        finally { worker.AssignmentGate.Release(); }
        await broadcast.WaitAsync(BarrierTimeout);
        var rejection = await wire.ReadAsync();
        Assert.False(rejection["result"].Value<bool>());
        Assert.Equal((int) StratumError.UnauthorizedWorker, rejection["error"]["code"].Value<int>());
        Assert.Equal(1, wire.JobsCreated);
        await Fence(wire);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("pool-fault")]
    [InlineData("cancel-after-acquire")]
    public async Task RejectedLogin_ClosureDuringDrainSkipsDenialAndBan(string closure)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus);
        var bans = wire.EnableInvalidShareBanning(); // Login bans default to enabled.
        await Subscribe(wire);
        await wire.AuthorizeAsync();
        var worker = wire.Connection.Context;
        var sequence = wire.Connection.ResponseSequence;
        using var cancel = new CancellationTokenSource();
        var draining = Signal();
        wire.AssignmentWaiting = () => draining.TrySetResult();
        Assert.True(await worker.AssignmentGate.WaitAsync(BarrierTimeout));
        Task rejection;
        try
        {
            manager.AddressValid = false;
            rejection = wire.DispatchBufferedAsync(cancel.Token, "mining.authorize", "other.worker", "x");
            await draining.Task.WaitAsync(BarrierTimeout);
            Assert.False(worker.IsAuthorized);
            if(closure == "pool-fault")
                wire.FailJobPipeline();
            else if(closure == "disconnect")
                wire.Connection.TryBeginDisconnect();
            else
                wire.AssignmentAcquired = cancel.Cancel;
        }
        finally { worker.AssignmentGate.Release(); }
        if(closure == "cancel-after-acquire")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rejection.WaitAsync(BarrierTimeout));
        else
            await rejection.WaitAsync(BarrierTimeout);
        Assert.Equal(sequence, wire.Connection.ResponseSequence);
        bans.DidNotReceiveWithAnyArgs().Ban(default, default);
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2e-9)]
    public async Task SubscribeNicehashLookup_DoesNotHoldAssignmentGateOrPublishPartialState(double? difficulty)
    {
        var (config, manager, clock, bus) = Fixture("1e00ffff");
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            varDiffTimeProvider: time, varDiff: new VarDiffConfig { MinDiff = 1e-9, TargetTime = 10, RetargetTime = 1, VariancePercent = 1 });
        await wire.AuthorizeAsync();
        time.AdvanceMonotonic(TimeSpan.FromSeconds(5));
        var lookupStarted = Signal();
        var release = Signal();
        var lookups = 0;
        wire.NicehashLookup = async _ =>
        {
            lookups++;
            lookupStarted.TrySetResult();
            await release.Task.WaitAsync(BarrierTimeout);
            return difficulty;
        };
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var extraNonce = context.ExtraNonce1;
        try
        {
            await wire.SendRequestAsync("mining.subscribe", "NiceHash/1.0");
            await lookupStarted.Task.WaitAsync(BarrierTimeout);
            await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false)).WaitAsync(BarrierTimeout);
            await wire.RunIdleSweepAsync().WaitAsync(BarrierTimeout);
            Assert.Null(context.VarDiff.LastUpdate);
            Assert.False(context.IsSubscribed);
            Assert.Null(context.UserAgent);
            Assert.Equal(extraNonce, context.ExtraNonce1);
            Assert.Equal(0, wire.JobsCreated);
        }
        finally { release.TrySetResult(); }
        Assert.NotNull((await wire.ReadAsync())["result"]);
        await Assignment(wire, difficulty ?? 1e-9);
        Assert.True(context.IsSubscribed);
        Assert.True(context.IsNicehash);
        Assert.Equal(1, lookups);
        Assert.Equal(1, wire.JobsCreated);
        await Fence(wire);
        if(!difficulty.HasValue)
        {
            await wire.RunIdleSweepAsync().WaitAsync(BarrierTimeout);
            await Assignment(wire, 2e-9);
        }
        await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false)).WaitAsync(BarrierTimeout);
        Assert.Equal("mining.notify", (await wire.ReadAsync())["method"].Value<string>());
        await Fence(wire);
    }

    [Theory]
    [InlineData("test.worker", "test")]
    [InlineData(123, "123")]
    [InlineData(true, "True")]
    public async Task AuthorizationScalarsAndTrailingFields_PreserveCompatibilityAndBudget(object worker, string miner)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        await wire.SendRequestAsync("mining.authorize", worker, Password(2e-9), new JObject(), new JArray());
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await Assignment(wire, 2e-9);
        Assert.Equal(miner, wire.Connection.Context.Miner);
        Assert.Equal(1, manager.AddressValidations);
        for(var i = 0; i < DifficultyRequestBudget.Capacity - 1; i++)
            await Accepted(wire, true, (i + 3) / 1e9);
        await Refused(wire, true);
        Assert.True((await wire.RequestAsync("mining.authorize", worker, "ordinary", new JObject()))["result"].Value<bool>());
        Assert.Equal(2, manager.AddressValidations);
    }

    [Fact]
    public async Task ConfigureTrailingFields_PreserveCompatibilityAndBudget()
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        await wire.SendRequestAsync("mining.configure", new[] { "minimum-difficulty" },
            new Dictionary<string, object> { ["minimum-difficulty.value"] = "2e-9" }, new JObject(), new JArray());
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Assignment(wire, 2e-9);
        for(var i = 0; i < DifficultyRequestBudget.Capacity - 1; i++)
            await Accepted(wire, true, (i + 3) / 1e9);
        await Refused(wire, true);
    }

    [Theory]
    [InlineData(StratumError.Other)]
    [InlineData(StratumError.JobNotFound)]
    public async Task ConfigureProtocolError_ReleasesGateAndKeepsConnectionUsable(StratumError code)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus);
        await Subscribe(wire);
        wire.BeforeConfigure = () => throw new StratumException(code, "configure declined");
        await Send(wire, true, 2e-9);
        var response = await wire.ReadAsync();
        Assert.Equal((int) code, response["error"]["code"].Value<int>());
        Assert.Equal("configure declined", response["error"]["message"].Value<string>());
        Assert.False(response["result"].Value<bool>());
        Assert.Equal(1e-9, wire.Connection.Context.Difficulty);
        Assert.Equal(1, wire.JobsCreated);
        wire.BeforeConfigure = null;
        await Accepted(wire, true, 2e-9);
        await Fence(wire);
    }

    [Fact]
    public async Task CanonicalConfigureMissingMinimumDifficulty_DeclinesWithoutDisconnect()
    {
        var (config, manager, clock, bus) = Fixture();
        config.Template = ModuleInitializer.CoinTemplates["bitcoin"];
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, canonical: true);
        await Subscribe(wire);
        var response = await wire.RequestAsync("mining.configure", new[] { "minimum-difficulty" }, new JObject());
        Assert.Equal(JTokenType.String, response["result"]["minimum-difficulty"].Type);
        Assert.Equal(1e-9, wire.Connection.Context.Difficulty);
        Assert.Equal(1, wire.JobsCreated);
        response = await wire.RequestAsync("mining.configure", new[] { "minimum-difficulty" },
            new Dictionary<string, object> { ["minimum-difficulty.value"] = 2e-9 });
        Assert.True(response["result"]["minimum-difficulty"].Value<bool>());
        Assert.Equal(2e-9, wire.Connection.Context.Difficulty);
        Assert.True(wire.Connection.IsAlive);
    }

    private static void AssertNotifyDifficulty(JObject message, double difficulty)
    {
        Assert.Equal("mining.notify", message["method"].Value<string>());
        Assert.Equal(BitcoinBlake2bHeader.EncodeCompactTarget(
            BitcoinBlake2bHeader.TargetForDifficulty(difficulty)).ToString("x8"), message["params"][6].Value<string>());
    }

    [Theory]
    [InlineData("0.000000002")]
    [InlineData("2e-9")]
    [InlineData("  2e-9  ")]
    public async Task NumericStringConfigure_PreservesCompatibilityAndConsumesBudget(string value)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        await wire.SendRequestAsync("mining.configure", new[] { "minimum-difficulty" },
            new Dictionary<string, object> { ["minimum-difficulty.value"] = value });
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Assignment(wire, 2e-9);
        for(var i = 0; i < DifficultyRequestBudget.Capacity - 1; i++)
            await Accepted(wire, true, (i + 3) / 1e9);
        await Refused(wire, true);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[{},\"password\"]")]
    [InlineData("[[],\"password\"]")]
    [InlineData("[\"test.worker\",{}]")]
    [InlineData("[\"test.worker\",[]]")]
    public async Task MalformedAuthorization_IsBoundedAndDoesNotReachRpcOrMutateState(string parameters)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        for(var i = 0; i < DifficultyRequestBudget.Capacity + DifficultyRequestBudget.DisconnectAfterRefusals - 1; i++)
        {
            await wire.SendRawAsync($"{{\"id\":100,\"method\":\"mining.authorize\",\"params\":{parameters}}}");
            var response = await wire.ReadAsync();
            Assert.Equal((int) StratumError.Other, response["error"]["code"].Value<int>());
            Assert.False(response["result"].Value<bool>());
            Assert.Equal(i < DifficultyRequestBudget.Capacity ? "Invalid request parameters" : RetryMessage(),
                response["error"]["message"].Value<string>());
        }
        Assert.Equal(0, manager.AddressValidations);
        Assert.False(wire.Connection.Context.IsAuthorized);
        Assert.Null(wire.Connection.Context.Miner);
        Assert.Equal(1e-9, wire.Connection.Context.Difficulty);
        Assert.Equal(1, wire.JobsCreated);
        await Fence(wire);
        await wire.SendRawAsync($"{{\"id\":101,\"method\":\"mining.authorize\",\"params\":{parameters}}}");
        await wire.AssertNoMoreMessagesAsync();
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e999")]
    [InlineData("-1")]
    [InlineData("2,0")]
    public async Task MalformedNumericStrings_ConsumeBudgetThenDisconnect(string value)
    {
        var (config, manager, clock, bus) = Fixture();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            budgetTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        for(var i = 0; i < DifficultyRequestBudget.Capacity + DifficultyRequestBudget.DisconnectAfterRefusals - 1; i++)
        {
            await wire.SendRequestAsync("mining.configure", new[] { "minimum-difficulty" },
                new Dictionary<string, object> { ["minimum-difficulty.value"] = value });
            var response = await wire.ReadAsync();
            Assert.Null(response["error"]);
            Assert.Equal(JTokenType.String, response["result"]["minimum-difficulty"].Type);
            if(i >= DifficultyRequestBudget.Capacity)
                Assert.Equal(RetryMessage(), response["result"]["minimum-difficulty"].Value<string>());
            else
                Assert.Contains("finite", response["result"]["minimum-difficulty"].Value<string>());
        }
        Assert.Equal(1e-9, wire.Connection.Context.Difficulty);
        Assert.Equal(1, wire.JobsCreated);
        await wire.SendRequestAsync("mining.configure", new[] { "minimum-difficulty" },
            new Dictionary<string, object> { ["minimum-difficulty.value"] = value });
        await wire.AssertNoMoreMessagesAsync();
    }
}
