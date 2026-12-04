using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Stratum;
using Miningcore.Tests.Blockchain.BitcoinBlake2b;
using Miningcore.Time;
using NBitcoin;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinMinimumDifficultyTests : TestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static object[] Minimum(object value, params string[] extensions) => new object[]
    {
        extensions.Length == 0 ? new[] { "minimum-difficulty" } : extensions,
        new Dictionary<string, object> { ["minimum-difficulty.value"] = value },
    };

    private (PoolConfig Config, JobManager Manager, IMasterClock Clock, IMessageBus Bus) Fixture(bool merged, bool direct = false)
    {
        var clock = Substitute.For<IMasterClock>();
        clock.Now.Returns(DateTime.UtcNow);
        var bus = Substitute.For<IMessageBus>();
        var config = new PoolConfig
        {
            Id = "minimum-" + Guid.NewGuid().ToString("N"), Coin = "bitcoin",
            Template = ModuleInitializer.CoinTemplates["bitcoin"],
            Daemons = new[] { new DaemonEndpointConfig() },
            Extra = new Dictionary<string, object> { ["soloCoinbasePayout"] = direct },
        };
        var manager = new JobManager(container, clock, bus);
        manager.Configure(config, new ClusterConfig());
        manager.Seed(merged);
        return (config, manager, clock, bus);
    }

    private sealed class JobManager : BitcoinJobManager
    {
        internal JobManager(IComponentContext ctx, IMasterClock clock, IMessageBus bus) :
            base(ctx, clock, bus, new BitcoinExtraNonceProvider("minimum", null)) { }
        internal Action BeforeJob;
        private int templates;
        internal void Seed(bool merged, string parentBits = "207fffff", string auxiliaryBits = "207fffff",
            bool auxiliaryOnly = false, bool nextBlock = false, char? parentHash = null)
        {
            network = Network.RegTest;
            var jobId = $"template-{++templates}";
            poolAddressDestination = new KeyId(new byte[20]);
            var template = auxiliaryOnly ? currentJob.BlockTemplate : new BlockTemplate
            {
                Height = nextBlock ? 102u : 101u, Version = 0x20000000, CurTime = 1_700_000_000,
                PreviousBlockhash = new string(parentHash ?? (nextBlock ? '3' : '0'), 64), CoinbaseValue = 5_000_000_000,
                Bits = parentBits, Target = new Target(Convert.ToUInt32(parentBits, 16)).ToUInt256().ToString(),
                Transactions = Array.Empty<BitcoinBlockTransaction>(),
            };
            if(merged)
            {
                var job = new MergedMiningBitcoinJob();
                job.InitMerged(template, new AuxBlockTemplate
                    { Hash = new string(auxiliaryOnly ? '2' : '1', 64), Bits = auxiliaryBits, Height = 101 },
                    jobId, poolConfig, extraPoolConfig, clusterConfig, clock,
                    poolAddressDestination, network, false, coin.ShareMultiplier,
                    coin.CoinbaseHasherValue, coin.HeaderHasherValue, coin.BlockHasherValue);
                currentJob = job;
            }
            else
            {
                currentJob = new BitcoinJob();
                currentJob.Init(template, jobId, poolConfig, extraPoolConfig, clusterConfig, clock,
                    poolAddressDestination, network, false, coin.ShareMultiplier,
                    coin.CoinbaseHasherValue, coin.HeaderHasherValue, coin.BlockHasherValue);
            }
        }
        public override BitcoinJob GetJobForStratum()
        {
            BeforeJob?.Invoke();
            return base.GetJobForStratum();
        }
        public override Task<bool> ValidateAddressAsync(string address, CancellationToken ct) => Task.FromResult(true);
    }

    private static async Task<JObject> Assignment(BitcoinBlake2bWireSession wire, double difficulty)
    {
        var set = await wire.ReadAsync();
        Assert.Equal("mining.set_difficulty", set["method"].Value<string>());
        Assert.Equal(difficulty, set["params"][0].Value<double>());
        var notify = await wire.ReadAsync();
        Assert.Equal("mining.notify", notify["method"].Value<string>());
        var job = wire.Connection.ContextAs<BitcoinWorkerContext>().GetJob(notify["params"][0].Value<string>());
        Assert.NotNull(job);
        Assert.True(JToken.DeepEquals(notify["params"], JArray.FromObject(job.GetJobParams(notify["params"][8].Value<bool>()))));
        return notify;
    }

    private static async Task<JObject> Subscribe(BitcoinBlake2bWireSession wire, double difficulty = 1)
    {
        await wire.SendRequestAsync("mining.subscribe", "minimum-test");
        Assert.NotNull((await wire.ReadAsync())["result"]);
        return await Assignment(wire, difficulty);
    }

    private static async Task Fence(BitcoinBlake2bWireSession wire)
    {
        await wire.SendRequestAsync("mining.extranonce.subscribe");
        var response = await wire.ReadAsync();
        Assert.Null(response["method"]);
        Assert.True(response["result"].Value<bool>());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task FirstUsableJob_AppliesFallingCeilingBeforeAnnouncingAndBindingWork(bool merged, bool direct, bool subscribeFirst)
    {
        var (config, manager, clock, bus) = Fixture(merged, direct);
        manager.Seed(merged, "1c0ffff0", "1c0ffff0"); // Parent and auxiliary difficulty 16.
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 8, varDiffTimeProvider: new ManualTimeProvider(),
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1 });
        var address = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        if(subscribeFirst)
        {
            await wire.SendRequestAsync("mining.subscribe", "direct-worker");
            Assert.NotNull((await wire.ReadAsync())["result"]);
            var initial = await wire.ReadAsync();
            Assert.Equal("mining.set_difficulty", initial["method"].Value<string>());
            Assert.Equal(8d, initial["params"][0].Value<double>());
            await Fence(wire);
        }
        else
            await wire.AuthorizeAsync(address + ".worker");

        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        worker.EnqueueNewDifficulty(12);
        manager.Seed(merged, merged ? "1c0ffff0" : "1d00ffff", "1d00ffff", nextBlock: true);
        await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(true));
        Assert.Empty(worker.validJobs);
        Assert.Equal(8d, worker.Difficulty);
        if(subscribeFirst)
        {
            await wire.SendRequestAsync("mining.authorize", address + ".worker", "x");
            Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        }
        else
        {
            await wire.SendRequestAsync("mining.subscribe", "worker");
            Assert.NotNull((await wire.ReadAsync())["result"]);
        }
        var notify = await Assignment(wire, 1);
        Assert.True(notify["params"][8].Value<bool>());
        var job = worker.GetJob(notify["params"][0].Value<string>());
        Assert.Same(manager.GetJobForStratum().BlockTemplate, job.BlockTemplate);
        Assert.Equal(1d, worker.Difficulty);
        if(direct)
            Assert.Equal(address, job.DirectPayoutAddress);
        Assert.False(worker.HasPendingDifficulty);
        await Fence(wire);
        Assert.Equal(1, wire.JobsCreated);
        // Distinguish the job's issued credit from the worker's mutable current value.
        worker.SetDifficulty(4);
        Assert.Equal(1d, worker.ValidateShareDifficulty(1, false, job));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubscribeDuringRefresh_IssuesCapturedTemplateThenAuthCatchesUpWithoutAnotherFanout(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        manager.Seed(merged, merged ? "1c0ffff0" : "1c3fffc0", "1c3fffc0"); // Easiest chain A: 4.
        var first = manager.GetJobForStratum();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 8, varDiffTimeProvider: new ManualTimeProvider(),
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1 });
        await wire.SubscribeAcrossSkippedFanoutAsync(() =>
        {
            manager.Seed(merged, "1d00ffff", "1d00ffff", auxiliaryOnly: merged, nextBlock: !merged);
            return manager.GetJobForStratum();
        });
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        async Task<BitcoinJob> ReadJob(BitcoinJob source, double difficulty)
        {
            var frame = await Assignment(wire, difficulty);
            Assert.True(frame["params"][8].Value<bool>());
            var issued = worker.GetJob(frame["params"][0].Value<string>());
            Assert.Same(source.BlockTemplate, issued.BlockTemplate);
            if(merged)
                Assert.Same(((MergedMiningBitcoinJob) source).AuxiliaryBlockTemplate,
                    Assert.IsType<MergedMiningBitcoinJob>(issued).AuxiliaryBlockTemplate);
            Assert.Equal(difficulty, worker.Difficulty);
            return issued;
        }
        var a = await ReadJob(first, 4);
        await wire.SendRequestAsync("mining.authorize", "test.worker", "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        var b = await ReadJob(manager.GetJobForStratum(), 1);
        Assert.NotEqual(a.JobId, b.JobId);
        await Fence(wire);
        Assert.Equal(2, wire.JobsCreated);
        worker.SetDifficulty(8);
        Assert.Equal(4d, worker.ValidateShareDifficulty(4, false, a));
        Assert.Equal(1d, worker.ValidateShareDifficulty(1, false, b));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task QueuedBroadcast_CleansOnlyForTheIssuedParentOrAuxiliaryTransition(bool merged, bool direct)
    {
        var (config, manager, clock, bus) = Fixture(merged, direct);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        var address = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        await wire.AuthorizeAsync(address + ".worker");
        await Subscribe(wire);

        BitcoinJob Advance(char parent, bool auxiliaryOnly = false)
        {
            manager.Seed(merged, nextBlock: true, parentHash: parent, auxiliaryOnly: auxiliaryOnly);
            return manager.GetJobForStratum();
        }
        var a = manager.GetJobForStratum();
        var b = await wire.CheckQueuedCleanFlagAsync(a.GetJobParams(false), () => Advance('3'), true);
        var refresh = await wire.CheckQueuedCleanFlagAsync(b.GetJobParams(true), () => Advance('3'), false);
        var reorg = await wire.CheckQueuedCleanFlagAsync(refresh.GetJobParams(false), () => Advance('4'), true);
        if(merged)
            await wire.CheckQueuedCleanFlagAsync(reorg.GetJobParams(false), () => Advance('4', auxiliaryOnly: true), true);
        await Fence(wire);
    }

    [Theory]
    [InlineData(false, 0.25, 1)]
    [InlineData(true, 0.25, 1)]
    [InlineData(false, 8, 8)]
    [InlineData(true, 8, 8)]
    public async Task SubscribeFirst_UnchangedTemplateKeepsFirstJobAtEffectiveDifficulty(bool merged, double floor, double expected)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        manager.Seed(merged, merged ? "1c0ffff0" : "1d00ffff", "1d00ffff"); // Easiest chain difficulty 1.
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 8, varDiffTimeProvider: new ManualTimeProvider(),
            varDiff: new VarDiffConfig { MinDiff = floor, TargetTime = 10, RetargetTime = 1 });
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var notify = await Subscribe(wire, expected);
        Assert.True(notify["params"][8].Value<bool>());
        var job = worker.GetJob(notify["params"][0].Value<string>());
        Assert.Same(manager.GetJobForStratum().BlockTemplate, job.BlockTemplate);
        Assert.False(worker.IsAuthorized);
        await wire.AuthorizeAsync(); // Strict FIFO fence: unchanged work must not be reissued at login.
        Assert.Equal(1, wire.JobsCreated);
        Assert.Equal(expected, worker.Difficulty);
        worker.SetDifficulty(16);
        Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, job));
    }

    [Theory]
    [InlineData(0.25)]
    [InlineData(4)]
    public async Task VarDiffPublication_BoundsProposalToItsCapturedTemplate(double floor)
    {
        var (config, manager, clock, bus) = Fixture(false);
        manager.Seed(false, "1c0ffff0"); // A permits the retarget from 4 to 8.
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: true, difficulty: 4, varDiffTimeProvider: time,
            varDiff: new VarDiffConfig { MinDiff = floor, TargetTime = 10, RetargetTime = 1, VariancePercent = 1 });
        await Subscribe(wire, 4);
        await wire.AuthorizeAsync();
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        await wire.RetargetVarDiffAsync(false);
        time.AdvanceMonotonic(TimeSpan.FromSeconds(5));
        BitcoinJob b = null;
        wire.Canonical.BeforeVarDiffPublication = () =>
        {
            manager.Seed(false, "1d00ffff", nextBlock: true); // B caps the proposal at 1.
            b = manager.GetJobForStratum();
            worker.AfterApplyPendingDifficulty = () => manager.Seed(false, "1d01fffe"); // C arrives before construction.
            return Task.CompletedTask;
        };
        await wire.RetargetVarDiffAsync(false);
        Assert.NotNull(b);
        if(floor > 1)
        {
            await Fence(wire);
            Assert.Equal(4d, worker.Difficulty);
            Assert.False(worker.HasPendingDifficulty);
            Assert.Equal(1, wire.JobsCreated);
            return;
        }
        var notify = await Assignment(wire, 1);
        var job = worker.GetJob(notify["params"][0].Value<string>());
        Assert.Same(b.BlockTemplate, job.BlockTemplate);
        Assert.NotSame(manager.GetJobForStratum().BlockTemplate, job.BlockTemplate);
        Assert.Equal(1d, worker.Difficulty);
        worker.SetDifficulty(4);
        Assert.Equal(1d, worker.ValidateShareDifficulty(1, false, job));
        await Fence(wire);
        Assert.Equal(2, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectReauthorization_BindsNewGenerationAndOnlyAnnouncesChangedDifficulty(bool fallingCeiling)
    {
        var (config, manager, clock, bus) = Fixture(false, direct: true);
        manager.Seed(false, "1c0ffff0"); // Difficulty 16.
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: true, difficulty: 8, varDiffTimeProvider: new ManualTimeProvider(),
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1 });
        var address = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        await wire.AuthorizeAsync(address + ".first");
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var first = manager.GetJobForStratum();
        if(fallingCeiling)
            worker.AfterApplyPendingDifficulty = () => manager.Seed(false, "1d00ffff", nextBlock: true);
        var original = await Subscribe(wire, 8);
        worker.AfterApplyPendingDifficulty = null;
        var old = worker.GetJob(original["params"][0].Value<string>());
        Assert.Same(first.BlockTemplate, old.BlockTemplate);
        var oldGeneration = old.DirectPayoutGeneration.Value;

        var nextAddress = new KeyId(Enumerable.Repeat((byte) 1, 20).ToArray()).GetAddress(Network.RegTest).ToString();
        await wire.SendRequestAsync("mining.authorize", nextAddress + ".second", "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        var next = fallingCeiling ? await Assignment(wire, 1) : await wire.ReadAsync();
        Assert.Equal("mining.notify", next["method"].Value<string>());
        Assert.True(next["params"][8].Value<bool>());
        var job = worker.GetJob(next["params"][0].Value<string>());
        Assert.Equal(nextAddress, job.DirectPayoutAddress);
        Assert.True(job.DirectPayoutGeneration.Value > oldGeneration);
        Assert.Same(manager.GetJobForStratum().BlockTemplate, job.BlockTemplate);
        var expected = fallingCeiling ? 1d : 8d;
        Assert.Equal(expected, worker.Difficulty);
        await Fence(wire);
        Assert.Equal(2, wire.JobsCreated);
        worker.SetDifficulty(16); // Check the issued credit, independent of the current assignment.
        Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, job));
        Assert.Null(worker.GetJob(old.JobId)); // Old generation is no longer submittable.
        Assert.Equal(address, old.DirectPayoutAddress);
        Assert.Equal(oldGeneration, old.DirectPayoutGeneration.Value);
        Assert.True(JToken.DeepEquals(original["params"], JArray.FromObject(old.GetJobParams(true))));
        Assert.Equal(8d, worker.ValidateShareDifficulty(8, false, old));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MissedBlockAtAuthorize_AppliesCeilingOrApprovedStaticThenIssuesOneCleanJob(bool merged, bool useStatic)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        manager.Seed(merged, "1c0ffff0", "1c0ffff0"); // Difficulty 16.
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 8, varDiffTimeProvider: new ManualTimeProvider(),
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1 });
        await Subscribe(wire, 8);
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var old = Assert.Single(worker.validJobs);
        worker.EnqueueNewDifficulty(12);
        manager.Seed(merged, "1d00ffff", "1d00ffff", nextBlock: true); // New ceiling 1.
        await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(true));
        Assert.Equal(1, wire.JobsCreated);

        await wire.SendRequestAsync("mining.authorize", "test.worker", useStatic ? "d=4" : "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        var expected = useStatic ? 4d : 1d;
        var notify = await Assignment(wire, expected);
        Assert.True(notify["params"][8].Value<bool>());
        var job = worker.GetJob(notify["params"][0].Value<string>());
        Assert.Same(manager.GetJobForStratum().BlockTemplate, job.BlockTemplate);
        Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, job));
        Assert.Equal(8d, worker.ValidateShareDifficulty(8, false, old));
        Assert.Equal(useStatic, worker.VarDiff == null);
        Assert.False(worker.HasPendingDifficulty);
        await Fence(wire);
        Assert.Equal(2, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task SubscribeFirst_AuthorizeRepliesBeforeGateAndCatchesUpOnlyMissingWork(bool merged, bool direct, bool refresh)
    {
        var (config, manager, clock, bus) = Fixture(merged, direct);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        await wire.SendRequestAsync("mining.subscribe", "subscribe-first");
        Assert.NotNull((await wire.ReadAsync())["result"]);
        Assert.Equal("mining.set_difficulty", (await wire.ReadAsync())["method"].Value<string>());
        if(!direct)
            Assert.Equal("mining.notify", (await wire.ReadAsync())["method"].Value<string>());
        await Fence(wire);

        if(refresh)
        {
            manager.Seed(merged, "1c00ffff", auxiliaryOnly: merged);
            await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(true)).WaitAsync(Timeout);
        }
        var address = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        Assert.True(await worker.AssignmentGate.WaitAsync(Timeout));
        try
        {
            await wire.SendRequestAsync("mining.authorize", address + ".worker", "x");
            Assert.True((await wire.ReadAsync().WaitAsync(Timeout))["result"].Value<bool>());
            Assert.False(worker.IsAuthorized);
            Assert.Equal(direct ? 0 : 1, wire.JobsCreated);
        }
        finally { worker.AssignmentGate.Release(); }
        if(direct || refresh)
        {
            var notify = await wire.ReadAsync();
            Assert.Equal("mining.notify", notify["method"].Value<string>());
            var job = worker.GetJob(notify["params"][0].Value<string>());
            var current = manager.GetJobForStratum();
            Assert.Same(current.BlockTemplate, job.BlockTemplate);
            if(merged)
                Assert.Same(((MergedMiningBitcoinJob) current).AuxiliaryBlockTemplate,
                    Assert.IsType<MergedMiningBitcoinJob>(job).AuxiliaryBlockTemplate);
            if(direct)
                Assert.Equal(address, job.DirectPayoutAddress);
        }
        await Fence(wire); // An unchanged non-direct assignment must not produce another notify.
        Assert.True(worker.IsAuthorized);
        Assert.Equal(refresh && !direct ? 2 : 1, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AuthorizedWorker_WaitsForSubscribeReplyThenReceivesCurrentTemplateAndSweeps(bool merged, bool direct)
    {
        var (config, manager, clock, bus) = Fixture(merged, direct);
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1, varDiffTimeProvider: time,
            varDiff: new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 1, VariancePercent = 1 });
        var address = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        await wire.AuthorizeAsync(address + ".worker");
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        Assert.True(worker.IsAuthorized);
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.NicehashLookup = _ =>
        {
            lookup.TrySetResult();
            return resume.Task.WaitAsync(Timeout);
        };
        await wire.SendRequestAsync("mining.subscribe", "test");
        try
        {
            await lookup.Task.WaitAsync(Timeout);
            manager.Seed(merged, "1c00ffff", "1c00ffff");
            time.AdvanceMonotonic(TimeSpan.FromSeconds(5));
            await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(true)).WaitAsync(Timeout);
            await wire.RunIdleSweepAsync().WaitAsync(Timeout);
            Assert.False(worker.IsSubscribed);
            Assert.Null(worker.ExtraNonce1);
            Assert.Null(worker.VarDiff.LastUpdate);
            Assert.Empty(worker.validJobs);
        }
        finally { resume.TrySetResult(null); }

        Assert.Equal(3, (await wire.ReadAsync())["id"].Value<int>()); // Subscription reply is first.
        var initial = await Assignment(wire, 1);
        Assert.Equal("1c00ffff", initial["params"][6].Value<string>());
        if(direct)
            Assert.Equal(address, worker.GetJob(initial["params"][0].Value<string>()).DirectPayoutAddress);
        await Fence(wire);

        await wire.RunIdleSweepAsync().WaitAsync(Timeout);
        await Assignment(wire, 2);
        manager.Seed(merged, "1b00ffff", "1b00ffff");
        await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(true)).WaitAsync(Timeout);
        var later = await wire.ReadAsync();
        Assert.Equal("mining.notify", later["method"].Value<string>());
        Assert.Equal("1b00ffff", later["params"][6].Value<string>());
        Assert.Equal(3, wire.JobsCreated);
        await Fence(wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedMinimum_PublishesOneCoherentUsableAssignmentAndClearsDeferredWork(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1,
            varDiff: new VarDiffConfig { MinDiff = 1, MaxDiff = 2, TargetTime = 10, RetargetTime = 1 },
            varDiffTimeProvider: time);
        var original = await Subscribe(wire);
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        context.EnqueueNewDifficulty(2);
        await wire.SendRequestAsync("mining.configure", Minimum("3.0", "unknown", "minimum-difficulty", "minimum-difficulty"));
        var response = await wire.ReadAsync();
        Assert.Null(response["method"]);
        Assert.True(response["result"]["minimum-difficulty"].Value<bool>());
        Assert.False(response["result"]["unknown"].Value<bool>());
        var replacement = await Assignment(wire, 3);
        Assert.False(replacement["params"][8].Value<bool>());
        Assert.NotEqual(original["params"][0], replacement["params"][0]);
        Assert.NotNull(context.GetJob(original["params"][0].Value<string>()));
        Assert.Null(context.VarDiff);
        Assert.False(context.HasPendingDifficulty);
        Assert.Equal(3, context.AnnouncedDifficulty);
        await Fence(wire);
        await wire.SendRequestAsync("mining.configure", Minimum(3));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Fence(wire);
        Assert.Equal(2, wire.JobsCreated);
        await wire.AuthorizeAsync();
        await wire.RetargetVarDiffAsync(false);
        await wire.RetargetVarDiffAsync(true);
        Assert.False(context.HasPendingDifficulty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreSubscriptionMinimum_IsPublishedOnlyWhenSubscriptionIssuesWork(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        await wire.SendRequestAsync("mining.configure", Minimum(3));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Fence(wire);
        Assert.Equal(0, wire.JobsCreated);
        Assert.Null(wire.Connection.ContextAs<BitcoinWorkerContext>().AnnouncedDifficulty);
        await Subscribe(wire, 3);
        Assert.Equal(1, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaximumTargetRepresentation_AcceptsTargetOneAndRejectsNextValue(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        await Subscribe(wire);
        var maximum = (double) BitcoinConstants.Diff1;
        await wire.SendRequestAsync("mining.configure", Minimum(maximum));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Assignment(wire, maximum);
        await wire.SendRequestAsync("mining.configure", Minimum(double.BitIncrement(maximum)));
        Assert.Equal(JTokenType.String, (await wire.ReadAsync())["result"]["minimum-difficulty"].Type);
        await Fence(wire);
        Assert.Equal(maximum, wire.Connection.Context.Difficulty);
        Assert.Equal(2, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedMinimumAndOtherExtensions_DoNotMutateOrPublishWork(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1, varDiffTimeProvider: time,
            varDiff: new VarDiffConfig { MinDiff = 1, MaxDiff = 4, TargetTime = 10, RetargetTime = 1 });
        await Subscribe(wire);
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var dynamic = context.VarDiff;
        context.EnqueueNewDifficulty(2);
        var jobs = context.validJobs.ToArray();
        foreach(var value in new object[] { 0, -1, 0.5, "NaN", "Infinity", "1e400", "1,5", true, null,
            new object[] { 3 }, new { value = 3 }, 1e100 })
        {
            time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            await wire.SendRequestAsync("mining.configure", Minimum(value));
            Assert.Equal(JTokenType.String, (await wire.ReadAsync())["result"]["minimum-difficulty"].Type);
            await Fence(wire);
            Assert.Equal(1, context.Difficulty);
            Assert.Same(dynamic, context.VarDiff);
            Assert.True(context.HasPendingDifficulty);
            Assert.Equal(jobs, context.validJobs.ToArray());
        }
        await wire.SendRequestAsync("mining.configure", new[] { "minimum-difficulty" }, new Dictionary<string, object>());
        Assert.Equal(JTokenType.String, (await wire.ReadAsync())["result"]["minimum-difficulty"].Type);
        await Fence(wire);
        await wire.SendRequestAsync("mining.configure", new[] { "version-rolling", "unknown" },
            new Dictionary<string, object> { ["minimum-difficulty.value"] = 3 });
        var result = (await wire.ReadAsync())["result"];
        Assert.True(result["version-rolling"].Value<bool>());
        Assert.False(result["unknown"].Value<bool>());
        await Fence(wire);
        Assert.Equal(1, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigureConstruction_SerializesBroadcastAndCancelsDeferredVarDiff(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1,
            varDiff: new VarDiffConfig { MinDiff = 1, MaxDiff = 4, TargetTime = 10, RetargetTime = 1 },
            varDiffTimeProvider: time);
        await Subscribe(wire);
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        context.IsAuthorized = true;
        context.EnqueueNewDifficulty(2);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.BeforeJob = () =>
        {
            entered.TrySetResult();
            release.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
        };
        await wire.SendRequestAsync("mining.configure", Minimum(3));
        Task broadcast = null;
        try
        {
            await entered.Task.WaitAsync(Timeout);
            Assert.Equal(0, context.AssignmentGate.CurrentCount);
            Assert.Null(context.VarDiff);
            Assert.False(context.HasPendingDifficulty);
            Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
            Assert.Equal(3, (await wire.ReadAsync())["params"][0].Value<double>());
            broadcast = wire.AnnounceJobAsync(new object[] { "template", false });
            Assert.False(broadcast.IsCompleted);
            await wire.RetargetVarDiffAsync(true); // Disabled idle producer must not acquire or revive an assignment.
        }
        finally { release.TrySetResult(); }
        Assert.Equal("mining.notify", (await wire.ReadAsync())["method"].Value<string>());
        await broadcast.WaitAsync(Timeout);
        Assert.Equal("mining.notify", (await wire.ReadAsync())["method"].Value<string>());
        await Fence(wire);
        Assert.Equal(3, context.Difficulty);
        Assert.Equal(3, context.AnnouncedDifficulty);
        Assert.False(context.HasPendingDifficulty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedEnvelope_IsRecoverableAndCannotPartiallyNegotiate(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        await Subscribe(wire);
        foreach(var shape in new[] { "null", "{}", "4", "[]", "[[]]", "[null,{}]", "[[1],{}]",
            "[[\"\"],{}]", "[[\"version-rolling\"],null]", "[[\"version-rolling\"],[]]",
            "[[\"version-rolling\",\"version-rolling.mask\"],{}]",
            "[[\"version-rolling.mask\",\"version-rolling\"],{}]" })
        {
            await wire.SendRawAsync("{\"id\":42,\"method\":\"mining.configure\",\"params\":" + shape + "}");
            Assert.Equal((int) StratumError.Other, (await wire.ReadAsync())["error"]["code"].Value<int>());
            await Fence(wire);
            Assert.Null(wire.Connection.ContextAs<BitcoinWorkerContext>().VersionRollingMask);
        }
        await wire.SendRawAsync("{\"id\":null,\"method\":\"mining.configure\",\"params\":[[\"minimum-difficulty\"],{\"minimum-difficulty.value\":3}]}");
        Assert.Equal((int) StratumError.MinusOne, (await wire.ReadAsync())["error"]["code"].Value<int>());
        await Fence(wire);
        Assert.Equal(1, wire.Connection.Context.Difficulty);
        Assert.Equal(1, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NegotiatedMinimum_SurvivesSuggestionsAndCanBeExplicitlyReplaced(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        await Subscribe(wire);
        await wire.SendRequestAsync("mining.configure", Minimum(8));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Assignment(wire, 8);
        await wire.SendRequestAsync("mining.suggest_difficulty", 2);
        Assert.NotNull((await wire.ReadAsync())["error"]);
        await Fence(wire);
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        Assert.Equal(8, context.NegotiatedMinimumDifficulty);
        Assert.Equal(8, context.Difficulty);
        await wire.SendRequestAsync("mining.configure", Minimum(4));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Assignment(wire, 4);
        Assert.Equal(4, context.NegotiatedMinimumDifficulty);
        await wire.SendRequestAsync("mining.suggest_difficulty", 6);
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await Assignment(wire, 6);
        Assert.Equal(4, context.NegotiatedMinimumDifficulty);
        await Fence(wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreSubscriptionMinimum_SurvivesLowerNiceHashAutoDifficulty(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        wire.NicehashLookup = _ => Task.FromResult<double?>(2);
        await wire.SendRequestAsync("mining.configure", Minimum(8));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await wire.SendRequestAsync("mining.subscribe", "NiceHash/1.0");
        Assert.NotNull((await wire.ReadAsync())["result"]);
        await Assignment(wire, 8);
        await Fence(wire);
        Assert.Equal(8, wire.Connection.ContextAs<BitcoinWorkerContext>().NegotiatedMinimumDifficulty);
        Assert.Equal(8, wire.Connection.Context.Difficulty);
    }

    [Theory]
    [InlineData("proxy/NiCeHaSh/1.0", false, null, true)]
    [InlineData("ordinary-miner", false, null, false)]
    [InlineData("ordinary-miner", false, "NiceHash/old", false)]
    [InlineData("ordinary-miner", true, null, true)]
    public async Task FirstSubscribeReplyUsesIncomingAgentForExplicitNullError(string agent, bool asicBoost,
        string priorAgent, bool explicitError)
    {
        var (config, manager, clock, bus) = Fixture(false);
        config.EnableAsicBoost = asicBoost;
        var cluster = new ClusterConfig { Nicehash = new NicehashClusterConfig { EnableAutoDiff = true } };
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, canonical: true, cluster: cluster);
        wire.Connection.Context.UserAgent = priorAgent;
        wire.NicehashLookup = _ => Task.FromResult<double?>(null); // Reply compatibility does not depend on a provider result.
        await wire.SendRequestAsync("mining.subscribe", agent);
        var reply = await wire.ReadAsync();
        Assert.Equal(1, reply["id"].Value<int>());
        Assert.IsType<JArray>(reply["result"]);
        Assert.Equal(explicitError ? JTokenType.Null : (JTokenType?) null, reply["error"]?.Type);
    }

    public static IEnumerable<object[]> NicehashHandshakeCases()
    {
        foreach(var (merged, direct) in new[] { (false, false), (true, false), (false, true) })
        foreach(var authorizeFirst in new[] { true, false })
        foreach(var provider in new[] { 2, 8 })
            yield return new object[] { merged, direct, authorizeFirst, provider };
    }

    [Theory]
    [MemberData(nameof(NicehashHandshakeCases))]
    public async Task NicehashAndPassword_FirstAuthorizedAssignmentUsesHigherHint(bool merged, bool direct, bool authorizeFirst, int provider)
    {
        var (config, manager, clock, bus) = Fixture(merged, direct);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1, varDiffTimeProvider: new ManualTimeProvider(),
            varDiff: new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 1 });
        var address = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        var job = await wire.CheckNicehashPasswordHandshakeAsync(authorizeFirst, provider, address + ".worker", direct);
        var source = manager.GetJobForStratum();
        Assert.Same(source.BlockTemplate, job.BlockTemplate);
        if(direct)
            Assert.Equal(address, job.DirectPayoutAddress);
        if(merged)
            Assert.Same(((MergedMiningBitcoinJob) source).AuxiliaryBlockTemplate,
                Assert.IsType<MergedMiningBitcoinJob>(job).AuxiliaryBlockTemplate);
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        worker.SetDifficulty(16);
        var expected = (double) Math.Max(4, provider);
        Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, job));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LowerNicehashBaseline_MakesPasswordBelowStartingPortApplicableInEitherOrder(bool authorizeFirst)
    {
        var (config, manager, clock, bus) = Fixture(false);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, canonical: true, difficulty: 8);
        await wire.CheckNicehashPasswordHandshakeAsync(authorizeFirst, 2, "miner.worker", hintInitiallyApplicable: false);
    }

    [Theory]
    [InlineData(false, "miner")]
    [InlineData(false, "worker")]
    [InlineData(false, "neither")]
    [InlineData(false, "new-hint")]
    [InlineData(true, "miner")]
    [InlineData(true, "worker")]
    [InlineData(true, "neither")]
    [InlineData(true, "new-hint")]
    public async Task PreSubscriptionPasswordBelongsOnlyToTheValidatedBitcoinIdentity(bool direct, string change)
    {
        var (config, manager, clock, bus) = Fixture(false, direct);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: true, difficulty: 128);
        wire.NicehashLookup = _ => Task.FromResult<double?>(16);
        var first = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        var second = change == "miner"
            ? new KeyId(Enumerable.Repeat((byte) 1, 20).ToArray()).GetAddress(Network.RegTest).ToString() : first;
        var rig = change is "worker" or "new-hint" ? "second" : "first";
        await wire.SendRequestAsync("mining.authorize", first + ".first", "d=64");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await wire.SendRequestAsync("mining.authorize", second + "." + rig, change == "new-hint" ? "d=32" : "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await wire.SendRequestAsync("mining.subscribe", "NiceHash/1.0");
        Assert.IsType<JArray>((await wire.ReadAsync())["result"]);
        var expected = change == "neither" ? 64d : change == "new-hint" ? 32d : 16d;
        var notify = await Assignment(wire, expected);
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var job = worker.GetJob(notify["params"][0].Value<string>());
        Assert.NotNull(job);
        Assert.Equal(second, worker.Miner);
        Assert.Equal(rig, worker.Worker);
        if(direct) Assert.Equal(second, job.DirectPayoutAddress);
        Assert.Equal(expected, worker.Difficulty);
        Assert.Equal(1, wire.JobsCreated);
        worker.SetDifficulty(128);
        Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, job));
        await Fence(wire);
    }

    public static IEnumerable<object[]> EagerPasswordCases =>
        from direct in new[] { false, true }
        from dynamicPort in new[] { false, true }
        from change in new[] { "miner", "worker-with-hint", "same", "device-minimum" }
        select new object[] { direct, dynamicPort, change };

    [Theory]
    [MemberData(nameof(EagerPasswordCases))]
    public async Task FirstBitcoinJobUsesOnlyCurrentIdentityPassword(bool direct, bool dynamicPort, string change)
    {
        var (config, manager, clock, bus) = Fixture(false, direct);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, canonical: true,
            difficulty: 8, varDiff: dynamicPort ? new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 1 } : null);
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var originalVarDiff = worker.VarDiff;
        var first = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        var second = change == "miner"
            ? new KeyId(Enumerable.Repeat((byte) 1, 20).ToArray()).GetAddress(Network.RegTest).ToString() : first;
        if(change == "device-minimum")
        {
            await wire.SendRequestAsync("mining.configure", Minimum(16));
            Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        }
        await wire.SendRequestAsync("mining.authorize", first + ".first", "d=64");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await ReadDifficulty(64);
        Assert.Null(worker.VarDiff);
        var rig = change == "same" ? "first" : "second";
        await wire.SendRequestAsync("mining.authorize", second + "." + rig, change == "worker-with-hint" ? "d=32" : "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        if(change == "worker-with-hint")
            await ReadDifficulty(32);
        var expected = change switch { "same" => 64d, "worker-with-hint" => 32d, "device-minimum" => 16d, _ => 8d };
        var notify = await Subscribe(wire, expected);
        var job = worker.GetJob(notify["params"][0].Value<string>());
        Assert.Equal(expected, worker.Difficulty);
        worker.SetDifficulty(128); // A live fallback cannot pass for the original job's bound credit.
        Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, job));
        Assert.Equal(second, worker.Miner);
        Assert.Equal(rig, worker.Worker);
        Assert.Same(change == "miner" ? originalVarDiff : null, worker.VarDiff);
        if(direct) Assert.Equal(second, job.DirectPayoutAddress);
        Assert.Equal(1, wire.JobsCreated);
        await Fence(wire);

        async Task ReadDifficulty(double expectedValue)
        {
            var message = await wire.ReadAsync();
            Assert.Equal("mining.set_difficulty", message["method"].Value<string>());
            Assert.Equal(expectedValue, message["params"][0].Value<double>());
        }
    }

    [Fact]
    public async Task DeniedDirectLoginBeforeSubscribe_FirstJobUsesRestoredPolicyAndNewDestination()
    {
        var (config, manager, clock, bus) = Fixture(false, direct: true);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: true, difficulty: 8, varDiff: new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 30 },
            cluster: new ClusterConfig { Banning = new ClusterBanningConfig { BanOnLoginFailure = false } });
        var worker = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var varDiff = worker.VarDiff;
        var first = new KeyId(new byte[20]).GetAddress(Network.RegTest).ToString();
        var second = new KeyId(Enumerable.Repeat((byte) 1, 20).ToArray()).GetAddress(Network.RegTest).ToString();
        Assert.True((await wire.RequestAsync("mining.authorize", first + ".old", "d=64"))["result"].Value<bool>());
        Assert.Equal(64d, (await wire.ReadAsync())["params"][0].Value<double>());
        var denied = await wire.RequestAsync("mining.authorize", "invalid-address.old", "x");
        Assert.Equal("Authorization failed", (string)denied["error"]["message"]);
        Assert.False(worker.IsAuthorized);
        Assert.NotNull((await wire.RequestAsync("mining.subscribe", "regular"))["result"]);
        Assert.Equal(8d, (await wire.ReadAsync())["params"][0].Value<double>());
        Assert.Equal(0, wire.JobsCreated);
        Assert.True((await wire.RequestAsync("mining.authorize", second + ".new", "x"))["result"].Value<bool>());
        var notice = await wire.ReadAsync();
        Assert.Equal("mining.notify", (string)notice["method"]);
        var job = worker.GetJob((string)notice["params"][0]);
        Assert.Equal(second, job.DirectPayoutAddress);
        Assert.NotNull(varDiff);
        Assert.Same(varDiff, worker.VarDiff);
        worker.SetDifficulty(128);
        Assert.Equal(8d, worker.ValidateShareDifficulty(8, false, job));
    }

    [Fact]
    public async Task NewerDeviceNegotiationSupersedesPasswordBeforeNicehashSubscription()
    {
        var (config, manager, clock, bus) = Fixture(false);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus, canonical: true, difficulty: 1);
        wire.NicehashLookup = _ => Task.FromResult<double?>(2);
        await wire.SendRequestAsync("mining.authorize", "miner.worker", "d=8");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        var set = await wire.ReadAsync();
        Assert.Equal("mining.set_difficulty", set["method"].Value<string>());
        Assert.Equal(8d, set["params"][0].Value<double>());
        await wire.SendRequestAsync("mining.configure", Minimum(3));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());

        await wire.SendRequestAsync("mining.subscribe", "NiceHash/1.0");
        Assert.IsType<JArray>((await wire.ReadAsync())["result"]);
        await Assignment(wire, 3);
        await Fence(wire);
        Assert.Equal(3d, wire.Connection.ContextAs<BitcoinWorkerContext>().NegotiatedMinimumDifficulty.Value);
        Assert.Equal(1, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectSoloMinimum_PreservesAuthorizationAwareWorkBoundary(bool authorized)
    {
        var (config, manager, clock, bus) = Fixture(false, direct: true);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: true, difficulty: 1);
        await wire.SendRequestAsync("mining.subscribe", "direct-minimum");
        Assert.NotNull((await wire.ReadAsync())["result"]);
        Assert.Equal("mining.set_difficulty", (await wire.ReadAsync())["method"].Value<string>());
        await Fence(wire);
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        BitcoinWorkerContext.DirectPayoutAuthorization authorization = null;
        if(authorized)
        {
            var destination = new KeyId(new byte[20]).GetAddress(Network.RegTest);
            authorization = context.SetDirectPayoutAuthorization(destination.ToString(), destination);
            context.IsAuthorized = true;
        }
        await wire.SendRequestAsync("mining.configure", Minimum(8));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        if(authorized)
        {
            var notice = await Assignment(wire, 8);
            var job = context.GetJob(notice["params"][0].Value<string>());
            Assert.Equal(authorization.Generation, job.DirectPayoutGeneration);
            Assert.Equal(authorization.Address, job.DirectPayoutAddress);
        }
        else
        {
            Assert.Equal(8, (await wire.ReadAsync())["params"][0].Value<double>());
            Assert.Empty(context.validJobs);
        }
        await Fence(wire);
        Assert.Equal(authorized ? 1 : 0, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BudgetRefusal_DefinesEveryExtensionWithoutMutationAndNullIdsSpendNothing(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1, varDiffTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        for(var i = 0; i < 10; i++)
        {
            await wire.SendRawAsync("{\"id\":null,\"method\":\"mining.configure\",\"params\":[[\"minimum-difficulty\"],{\"minimum-difficulty.value\":8}]}");
            Assert.NotNull((await wire.ReadAsync())["error"]);
        }
        for(var i = 0; i < Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.Capacity; i++)
        {
            await wire.SendRequestAsync("mining.configure", Minimum(0));
            Assert.Equal(JTokenType.String, (await wire.ReadAsync())["result"]["minimum-difficulty"].Type);
        }
        await wire.SendRequestAsync("mining.configure", Minimum(8, "minimum-difficulty", "version-rolling", "unknown"));
        var refused = await wire.ReadAsync();
        Assert.Null(refused["error"]);
        Assert.Equal(JTokenType.String, refused["result"]["minimum-difficulty"].Type);
        Assert.Equal(JTokenType.String, refused["result"]["version-rolling"].Type);
        Assert.False(refused["result"]["unknown"].Value<bool>());
        Assert.Null(wire.Connection.ContextAs<BitcoinWorkerContext>().VersionRollingMask);
        Assert.Equal(1, wire.Connection.Context.Difficulty);
        await Fence(wire);
        await wire.SendRequestAsync("mining.configure", Enumerable.Range(0, 33).Select(i => "unknown-" + i).ToArray(), new { });
        Assert.NotNull((await wire.ReadAsync())["error"]);
        await Fence(wire);
    }

    [Theory]
    [InlineData(false, "options")]
    [InlineData(true, "options")]
    [InlineData(false, "reserved")]
    [InlineData(true, "reserved")]
    [InlineData(false, "limit")]
    [InlineData(true, "limit")]
    public async Task MalformedMinimumEnvelope_ConsumesAdmissionAndEventuallyClosesSession(bool merged, string shape)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1, varDiffTimeProvider: new ManualTimeProvider());
        await Subscribe(wire);
        var names = shape == "reserved" ? new[] { "minimum-difficulty", "version-rolling.mask" }
            : shape == "limit" ? Enumerable.Repeat("minimum-difficulty", 33).ToArray() : new[] { "minimum-difficulty" };
        object values = shape == "options" ? new JArray() : new JObject();
        for(var i = 0; i < Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.Capacity; i++)
        {
            await wire.SendRequestAsync("mining.configure", names, values);
            Assert.NotNull((await wire.ReadAsync())["error"]);
        }
        await wire.SendRequestAsync("mining.configure", Minimum(8));
        Assert.Equal("Too many difficulty requests; retry later", (await wire.ReadAsync())["result"]["minimum-difficulty"].Value<string>());
        for(var i = 1; i < Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.DisconnectAfterRefusals - 1; i++)
        {
            await wire.SendRequestAsync("mining.configure", names, values);
            Assert.Contains("Too many", (await wire.ReadAsync())["error"]["message"].Value<string>());
        }
        await wire.SendRequestAsync("mining.configure", names, values);
        await wire.AssertNoMoreMessagesAsync();
        Assert.True(wire.Connection.Context.DifficultyRequests.IsClosed);
        Assert.Null(wire.Connection.ContextAs<BitcoinWorkerContext>().NegotiatedMinimumDifficulty);
        Assert.Equal(1, wire.Connection.Context.Difficulty);
        Assert.Equal(1, wire.JobsCreated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PortEqualMinimum_KeepsVarDiffAndRetargetsOnlyUpToEasiestCurrentChain(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        manager.Seed(merged, "1c0ffff0", "1d00ffff"); // parent 16, aux 1
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 0.25, varDiffTimeProvider: time,
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 1000, RetargetTime = 1, VariancePercent = 10 });
        await Subscribe(wire, 0.25);
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var dynamic = context.VarDiff;
        context.EnqueueNewDifficulty(0.5);
        await wire.SendRequestAsync("mining.configure", Minimum(0.25));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Fence(wire);
        Assert.Same(dynamic, context.VarDiff);
        Assert.False(context.HasPendingDifficulty);
        Assert.Equal(1, wire.JobsCreated);
        await wire.RetargetVarDiffAsync(false);
        time.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        await wire.RetargetVarDiffAsync(false);
        var ceiling = manager.EasiestNetworkDifficulty.Value;
        await Assignment(wire, ceiling);
        Assert.Equal(ceiling, context.Difficulty);
        await wire.SendRequestAsync("mining.configure", Minimum(0.5));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Fence(wire);
        Assert.Equal(ceiling, context.Difficulty);
        Assert.Same(dynamic, context.VarDiff); // A satisfied floor does not pin a faster miner.
        // Repeated retargets at the ceiling and floor do not republish work.
        var count = wire.JobsCreated;
        time.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        await wire.RetargetVarDiffAsync(false);
        await Fence(wire);
        Assert.Equal(count, wire.JobsCreated);
        await wire.UpdateVarDiffAsync(0.1);
        await Assignment(wire, 0.5);
        await wire.UpdateVarDiffAsync(0.1);
        await Fence(wire);
        Assert.Equal(count + 1, wire.JobsCreated);
        Assert.Equal(0.5, context.NegotiatedMinimumDifficulty);
        Assert.Same(dynamic, context.VarDiff);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FallingChainCeiling_BroadcastLowersOnTargetVarDiffBeforeIssuingWork(bool merged, bool pending)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        manager.Seed(merged, "1c0ffff0", "1c0ffff0");
        var time = new ManualTimeProvider();
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: pending ? 0.25 : 8, varDiffTimeProvider: time,
            varDiff: new VarDiffConfig { MinDiff = 0.25, TargetTime = 10, RetargetTime = 1, VariancePercent = 10 });
        await Subscribe(wire, pending ? 0.25 : 8);
        await wire.SendRequestAsync("mining.authorize", "miner.worker", "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var old = Assert.Single(context.validJobs);
        await wire.RetargetVarDiffAsync(false);
        time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
        await wire.RetargetVarDiffAsync(false); // On-target: the periodic calculation does not retarget.
        await Fence(wire);
        if(pending) context.EnqueueNewDifficulty(8);
        manager.Seed(merged, merged ? "1c0ffff0" : "1d00ffff", "1d00ffff");
        await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false));
        await Assignment(wire, 1);
        await Fence(wire);
        Assert.Equal(1, context.Difficulty);
        Assert.False(context.HasPendingDifficulty);
        Assert.NotNull(context.VarDiff);
        Assert.Contains(old, context.validJobs);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IncompatibleFloor_BroadcastKeepsPolicyAndBoundsWarningsAcrossMovingChainTargets(bool merged, bool deviceFloor)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        manager.Seed(merged, "1c0ffff0", "1c0ffff0");
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 8,
            varDiff: new VarDiffConfig { MinDiff = deviceFloor ? 0.25 : 8, TargetTime = 10, RetargetTime = 1 });
        await Subscribe(wire, 8);
        await wire.SendRequestAsync("mining.authorize", "miner.worker", "x");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        if(deviceFloor)
        {
            await wire.SendRequestAsync("mining.configure", Minimum(8));
            Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        }
        using var logs = new NLog.LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${message}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(NLog.LogLevel.Warn, NLog.LogLevel.Fatal, target);
        logs.Configuration = logging;
        wire.SetLogger(logs.GetLogger("incompatible-floor"));
        foreach(var bits in new[] { "1d00ffff", "1d01fffe", "1d03fffc" })
        {
            manager.Seed(merged, merged ? "1c0ffff0" : bits, bits);
            await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false));
            Assert.Equal("mining.notify", (await wire.ReadAsync())["method"].Value<string>());
            await Fence(wire);
            Assert.Equal(8, context.Difficulty);
        }
        Assert.Single(target.Logs.Where(x => x.Contains("honest work can be under-credited")));
        Assert.Equal(deviceFloor ? 0 : 1, target.Logs.Count(x => x.Contains("VarDiff MinDiff")));
        Assert.NotNull(context.VarDiff);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AboveNetworkMinimum_WarnsOnceAndRetainsExplicitDeviceConstraint(bool merged)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        await Subscribe(wire);
        using var logs = new NLog.LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${message}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(NLog.LogLevel.Warn, NLog.LogLevel.Fatal, target);
        logs.Configuration = logging;
        wire.SetLogger(logs.GetLogger("credit-warning"));
        await wire.SendRequestAsync("mining.configure", Minimum(8));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Assignment(wire, 8);
        await wire.SendRequestAsync("mining.configure", Minimum(8));
        Assert.True((await wire.ReadAsync())["result"]["minimum-difficulty"].Value<bool>());
        await Fence(wire);
        Assert.Single(target.Logs.Where(x => x.Contains("honest work can be under-credited")));
        Assert.Equal(8, wire.Connection.Context.Difficulty);
    }

    [Fact]
    public async Task SuppressedMutationCancellation_DoesNotMislabelLaterPublicationFailure()
    {
        var (config, manager, clock, bus) = Fixture(false);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: true, difficulty: 1);
        await Subscribe(wire);
        using var logs = new NLog.LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${message}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal, target);
        logs.Configuration = logging;
        wire.SetLogger(logs.GetLogger("cancel-label"));
        using var cancel = new CancellationTokenSource();
        wire.Connection.ContextAs<BitcoinWorkerContext>().ConfigureDifficultyPolicy(1, _ =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            wire.DispatchBufferedAsync(cancel.Token, "mining.configure", Minimum(8)));
        Assert.DoesNotContain(target.Logs, x => x.Contains("AssignmentMutationFailure"));
        wire.ClosePublicationFailure(new IOException("later-publication"));
        Assert.Single(target.Logs.Where(x => x.Contains("AssignmentPublicationFailure")));
        Assert.DoesNotContain(target.Logs, x => x.Contains("AssignmentMutationFailure"));
    }

    [Fact]
    public async Task PreResponseInvariantFailure_ClosesWorkAndReportsMutationWithoutReply()
    {
        var (config, manager, clock, bus) = Fixture(false);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: true, difficulty: 1);
        await Subscribe(wire);
        using var logs = new NLog.LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${message}|${exception:format=tostring}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal, target);
        logs.Configuration = logging;
        wire.SetLogger(logs.GetLogger("pre-response"));
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        context.ConfigureDifficultyPolicy(1, _ => throw new InvalidOperationException("private-marker"));
        var responses = wire.Connection.ResponseSequence;
        await wire.SendRequestAsync("mining.configure", Minimum(8));
        await wire.ReadUntilDisconnectedAsync();
        Assert.Equal(responses, wire.Connection.ResponseSequence);
        Assert.Empty(context.validJobs);
        Assert.Contains(target.Logs, x => x.Contains("AssignmentMutationFailure"));
        Assert.DoesNotContain(target.Logs, x => x.Contains("AssignmentPublicationFailure") || x.Contains("private-marker"));
        await wire.DispatchBufferedAsync("mining.extranonce.subscribe");
        Assert.Equal(responses, wire.Connection.ResponseSequence);
    }

    [Theory]
    [InlineData(false, 16)]
    [InlineData(false, 15)]
    [InlineData(false, 14)]
    [InlineData(true, 16)]
    [InlineData(true, 15)]
    [InlineData(true, 14)]
    public async Task ResponseDifficultyOrJobEnqueueFailure_IsTerminalWithoutSecondResponse(bool merged, int queued)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        await Subscribe(wire);
        var context = wire.Connection.ContextAs<BitcoinWorkerContext>();
        var responses = wire.Connection.ResponseSequence;
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.Connection.SendMessageOverride = async (_, ct) =>
        {
            sending.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);
        };
        await wire.Connection.NotifyAsync("test.queue", Array.Empty<object>());
        await sending.Task.WaitAsync(Timeout);
        for(var i = 0; i < queued; i++)
            await wire.Connection.NotifyAsync("test.queue", Array.Empty<object>());
        await Assert.ThrowsAsync<IOException>(() => wire.DispatchBufferedAsync("mining.configure", Minimum(3)));
        await wire.AssertDisconnectedAsync();
        Assert.Equal(responses + 1, wire.Connection.ResponseSequence);
        Assert.Empty(context.validJobs);
        Assert.Throws<BitcoinJobRegistryClosedException>(() => context.AddJob(manager.GetJobForStratum(), 4));
        await wire.DispatchBufferedAsync("mining.configure", Minimum(4));
        await wire.DispatchBufferedAsync("mining.extranonce.subscribe");
        await wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(false));
        Assert.Equal(responses + 1, wire.Connection.ResponseSequence);
        Assert.Equal(3, context.Difficulty);
        Assert.Empty(context.validJobs);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task JobConstructionFailureOrCancellation_InvalidatesBeforeGateRelease(bool merged, bool cancellation)
    {
        var (config, manager, clock, bus) = Fixture(merged);
        await using var wire = new BitcoinBlake2bWireSession(container, clock, config, manager, bus,
            canonical: !merged, merged: merged, difficulty: 1);
        await Subscribe(wire);
        using var cancel = new CancellationTokenSource();
        manager.BeforeJob = () =>
        {
            Assert.Equal(0, wire.Connection.Context.AssignmentGate.CurrentCount);
            if(cancellation)
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            }
            throw new InvalidOperationException("construction failed");
        };
        var responses = wire.Connection.ResponseSequence;
        var error = await Record.ExceptionAsync(() => wire.DispatchBufferedAsync(cancel.Token, "mining.configure", Minimum(3)));
        Assert.IsAssignableFrom<Exception>(error);
        Assert.Equal(cancellation, error is OperationCanceledException);
        manager.BeforeJob = null;
        await wire.AssertDisconnectedAsync();
        Assert.Equal(responses + 1, wire.Connection.ResponseSequence);
        Assert.Empty(wire.Connection.ContextAs<BitcoinWorkerContext>().validJobs);
        Assert.Equal(1, wire.Connection.Context.AssignmentGate.CurrentCount);
        await wire.DispatchBufferedAsync("mining.configure", Minimum(4));
        Assert.Equal(3, wire.Connection.Context.Difficulty);
        Assert.Equal(responses + 1, wire.Connection.ResponseSequence);
    }
}
