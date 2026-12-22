using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Alephium;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Kaspa;
using Miningcore.Blockchain.Zano;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Mining;

public class DifficultyReviewHardeningTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(300)]
    public void GraceUsesReceiptTimeAndFallsBackOnlyToCurrentCredit(int grace)
    {
        var time = new ManualTimeProvider();
        var worker = new WorkerContextBase();
        worker.Init(10, null, new MockMasterClock(), time, grace);
        var source = new IssuedDifficultyTests.PolicyJob();
        var old = worker.JobForDifficulty(source, (_, _) => new IssuedDifficultyTests.PolicyJob(), "job");
        Assert.Same(source, old); // First issuance needs no worker copy.
        worker.SetDifficulty(40);
        time.AdvanceMonotonic(TimeSpan.FromSeconds(grace));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, old));
        Assert.Equal(40, worker.ValidateShareDifficulty(50, false, old));
        Assert.Equal(10, worker.ValidateShareDifficulty(20, true, old));
        if(grace == 0) return;
        time.AdvanceMonotonic(TimeSpan.FromTicks(-1));
        var timely = worker.CaptureShareReceipt();
        time.AdvanceMonotonic(TimeSpan.FromHours(1));
        using(worker.UseShareReceipt(timely))
            Assert.Equal(10, worker.ValidateShareDifficulty(20, false, old));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, old));
        using(worker.UseShareReceipt(new ShareReceipt(new ManualTimeProvider(), 0)))
            Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(50, false, old));
        using(worker.UseShareReceipt(new ShareReceipt(time, time.GetTimestamp() + 1)))
            Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(50, false, old));
        worker.CloseDifficultyAssignments();
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(50, true, old));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(50, false, new object()));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(30, true)]
    [InlineData(300, true)]
    [InlineData(301, false)]
    public void EndpointAndWorkerBoundGrace(int seconds, bool valid)
    {
        Assert.Equal(valid, new PoolEndpointValidator().Validate(new PoolEndpoint
            { Difficulty = 1, DifficultyGraceSeconds = seconds }).IsValid);
        var worker = new WorkerContextBase();
        if(valid) worker.Init(1, null, new MockMasterClock(), difficultyGraceSeconds: seconds);
        else Assert.Throws<ArgumentOutOfRangeException>(() => worker.Init(1, null, new MockMasterClock(), difficultyGraceSeconds: seconds));
        Assert.Equal(30, new PoolEndpoint().DifficultyGraceSeconds);
    }

    private sealed class Counter : JobManagerBase<object>
    {
        internal Counter() : base(Substitute.For<IComponentContext>(), Substitute.For<IMessageBus>()) { }
        protected override void ConfigureDaemons() => throw new NotSupportedException();
        protected override Task<bool> AreDaemonsHealthyAsync(System.Threading.CancellationToken ct) => throw new NotSupportedException();
        protected override Task<bool> AreDaemonsConnectedAsync(System.Threading.CancellationToken ct) => throw new NotSupportedException();
        protected override Task EnsureDaemonsSynchedAsync(System.Threading.CancellationToken ct) => throw new NotSupportedException();
        protected override Task PostStartInitAsync(System.Threading.CancellationToken ct) => throw new NotSupportedException();
        public override object GetJobForStratum() => throw new NotSupportedException();
    }

    [Fact]
    public void NativeCounterIsUniqueUnderConcurrentTemplateAndSnapshotAllocation()
    {
        var counter = new Counter();
        var ids = new ConcurrentBag<string>();
        Parallel.For(0, 10000, _ => ids.Add(counter.NextWorkerJobId("D")));
        Assert.Equal(10000, ids.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 10000), ids.Select(int.Parse).OrderBy(x => x));
        Assert.Matches("^[0-9a-f]{8}$", counter.NextWorkerJobId("x8"));
        Assert.Matches("^[0-9A-F]+$", counter.NextWorkerJobId("X"));
        typeof(JobManagerBase<object>).GetField("jobId", BindingFlags.NonPublic | BindingFlags.Instance)
            .SetValue(counter, int.MaxValue);
        Assert.Equal("00000001", counter.NextWorkerJobId());
        Assert.Equal("2", counter.NextWorkerJobId("D"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("D")]
    [InlineData("x8")]
    [InlineData("X")]
    public void NativeCounterWrapsAtomicallyWithoutDuplicatesInTheRecentWindow(string format)
    {
        var counter = new Counter();
        typeof(JobManagerBase<object>).GetField("jobId", BindingFlags.NonPublic | BindingFlags.Instance)
            .SetValue(counter, int.MaxValue - 5000);
        var ids = new ConcurrentBag<string>();
        Parallel.For(0, 10000, _ => ids.Add(counter.NextWorkerJobId(format)));
        Assert.Equal(10000, ids.Distinct().Count());
        Assert.DoesNotContain(ids, id => id.StartsWith("-", StringComparison.Ordinal));
        Assert.Contains(format == "D" ? "1" : format == "X" ? "1" : "00000001", ids);
        Assert.Equal(format == "D" ? "5001" : format == "X" ? "1389" : "00001389", counter.NextWorkerJobId(format));
    }

    [Fact]
    public void ProgpowAssignmentSnapshotsPreserveBackingIdWithoutAllocatingWireIds()
    {
        var worker = new WorkerContextBase();
        worker.Init(10, null, new MockMasterClock());
        var source = new Miningcore.Blockchain.Progpow.ProgpowJob();
        NonBitcoinCandidateCreditTests.ConfigurePolicy(source);
        typeof(Miningcore.Blockchain.Bitcoin.BitcoinJob).GetProperty("JobId").SetValue(source, "backing");
        var old = source.ForWorker(worker, () => throw new InvalidOperationException("unused"), preserveId: true);
        worker.SetDifficulty(40);
        var current = source.ForWorker(worker, () => throw new InvalidOperationException("unused"), preserveId: true);
        Assert.NotSame(old, current);
        Assert.Equal(old.JobId, current.JobId);
        Assert.Equal(10, worker.ValidateShareDifficulty(20, false, old));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, current));
    }

    private static KaspaJob Kaspa(string id)
    {
        var hash = new Sha256D();
        var job = new KaspaJob(hash, hash, hash);
        typeof(KaspaJob).GetProperty("JobId").SetValue(job, id);
        NonBitcoinCandidateCreditTests.ConfigurePolicy(job);
        return job;
    }

    [Fact]
    public void ActiveNumericRegistryAndCompatibilityKeepTemplateIdentityAcrossCounterWrap()
    {
        var counter = new Counter();
        typeof(JobManagerBase<object>).GetField("jobId", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(counter, int.MaxValue - 1);
        var worker = new KaspaWorkerContext();
        worker.Init(10, null, new MockMasterClock());
        var source = Kaspa(counter.NextWorkerJobId("D"));
        var old = source.ForWorker(worker, () => counter.NextWorkerJobId("D"));
        worker.AddJob(old, 4);
        worker.SetDifficulty(40);
        var current = source.ForWorker(worker, () => counter.NextWorkerJobId("D"));
        worker.AddJob(current, 4);
        var fresh = Kaspa(counter.NextWorkerJobId("D")).ForWorker(worker, () => counter.NextWorkerJobId("D"));
        worker.AddJob(fresh, 4);
        Assert.Equal("1", current.JobId);
        Assert.Equal("2", fresh.JobId);
        Assert.Same(current, worker.GetJob("1"));
        Assert.Same(fresh, worker.GetJob("2"));
        Assert.Same(current, KaspaJobManager.FindCompatibleJob(worker.validJobs, int.MaxValue.ToString()));
        Assert.Same(fresh, KaspaJobManager.FindCompatibleJob(worker.validJobs, "2"));
        Assert.Equal(10, worker.ValidateShareDifficulty(20, false, old));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, current));
        Assert.Equal(40, worker.ValidateShareDifficulty(40, false, current));
    }

    [Fact]
    public void ActiveGroupRegistryRetainsOldestTemplateLatestAssignmentAcrossWrap()
    {
        var counter = new Counter();
        typeof(JobManagerBase<object>).GetField("jobId", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(counter, int.MaxValue - 1);
        var worker = new AlephiumWorkerContext();
        worker.Init(10, null, new MockMasterClock());
        AlephiumJob Source()
        {
            var result = new AlephiumJob();
            typeof(AlephiumJob).GetProperty("JobId").SetValue(result, counter.NextWorkerJobId("X"));
            typeof(AlephiumJob).GetProperty("BlockTemplate").SetValue(result, new AlephiumBlockTemplate { FromGroup = 0, ToGroup = 1 });
            NonBitcoinCandidateCreditTests.ConfigurePolicy(result);
            return result;
        }
        var source = Source();
        var old = source.ForWorker(worker, () => counter.NextWorkerJobId("X"));
        worker.AddJob(old, 4);
        worker.SetDifficulty(40);
        var current = source.ForWorker(worker, () => counter.NextWorkerJobId("X"));
        worker.AddJob(current, 4);
        var fresh = Source().ForWorker(worker, () => counter.NextWorkerJobId("X"));
        worker.AddJob(fresh, 4);
        Assert.Same(current, worker.GetJob("1"));
        Assert.Same(fresh, worker.GetJob("2"));
        Assert.Same(current, AlephiumJobManager.FindCompatibleJob(worker.validJobs, 0, 1));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, current));
    }

    [Fact]
    public void NumericCompatibilityRetainsOldestTemplateAndLatestAssignment()
    {
        var worker = new WorkerContextBase();
        worker.Init(10, null, new MockMasterClock());
        var counter = new Counter();
        var first = Kaspa(counter.NextWorkerJobId("D"));
        var old = first.ForWorker(worker, () => counter.NextWorkerJobId("D"));
        worker.SetDifficulty(40);
        var updated = first.ForWorker(worker, () => counter.NextWorkerJobId("D"));
        var second = Kaspa(counter.NextWorkerJobId("D"));
        var latestTemplate = second.ForWorker(worker, () => counter.NextWorkerJobId("D"));
        Assert.Equal("1", old.JobId);
        Assert.Equal("2", updated.JobId);
        Assert.Equal("3", latestTemplate.JobId); // New work never gets an assignment suffix.
        var jobs = new[] { old, updated, latestTemplate };
        Assert.Same(updated, KaspaJobManager.FindCompatibleJob(jobs, "1"));
        Assert.Same(updated, KaspaJobManager.FindCompatibleJob(jobs, "100"));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, updated));
        Assert.Null(KaspaJobManager.FindCompatibleJob(jobs, "0"));
    }

    [Fact]
    public void GroupCompatibilityRetainsOldestTemplateAndLatestAssignment()
    {
        var worker = new WorkerContextBase();
        worker.Init(10, null, new MockMasterClock());
        AlephiumJob Template(string id, int group)
        {
            var result = new AlephiumJob();
            typeof(AlephiumJob).GetProperty("JobId").SetValue(result, id);
            typeof(AlephiumJob).GetProperty("BlockTemplate").SetValue(result,
                new AlephiumBlockTemplate { FromGroup = group, ToGroup = 3 });
            NonBitcoinCandidateCreditTests.ConfigurePolicy(result);
            return result;
        }
        var source = Template("A", 0);
        var original = source.ForWorker(worker);
        worker.SetDifficulty(40);
        var updated = source.ForWorker(worker, () => "B");
        var later = Template("C", 0).ForWorker(worker);
        var other = Template("D", 1).ForWorker(worker);
        var jobs = new[] { original, updated, later, other };
        Assert.Same(updated, AlephiumJobManager.FindCompatibleJob(jobs, 0, 3));
        Assert.Same(other, AlephiumJobManager.FindCompatibleJob(jobs, 1, 3));
        Assert.Null(AlephiumJobManager.FindCompatibleJob(jobs, 2, 3));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, updated));
    }

    [Theory]
    [InlineData("Cryptonote")]
    [InlineData("Conceal")]
    [InlineData("Zano")]
    public async Task BlobSubmissionRejectsDifferentTemplateAtSameHeightBeforeValidation(string family)
    {
        var ns = $"Miningcore.Blockchain.{family}";
        var assembly = typeof(WorkerContextBase).Assembly;
        var jobType = assembly.GetType($"{ns}.{family}Job");
        var managerType = assembly.GetType($"{ns}.{family}JobManager");
        // Keep native hashing and RPC unavailable. Zano owns accepted nonces
        // on the source template, so initialize both real template registries.
        object Template() => family == "Zano" ? new ZanoJob(
            new Miningcore.Blockchain.Zano.DaemonResponses.GetBlockTemplateResponse
                { Blob = "00", Height = 100, Difficulty = 1000 },
            new byte[4], new ZanoCoinTemplate { ShareMultiplier = 1 }, new PoolConfig(),
            new ClusterConfig(), "prev", Substitute.For<Miningcore.Crypto.Hashing.Progpow.IProgpowCache>())
            : RuntimeHelpers.GetUninitializedObject(jobType);
        var old = Template();
        var current = Template();
        if(family != "Zano")
        {
            var templateType = jobType.GetProperty("BlockTemplate").PropertyType;
            var template = Activator.CreateInstance(templateType);
            templateType.GetProperty("Height").SetValue(template, 100u);
            var field = jobType.GetField("<BlockTemplate>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            field.SetValue(old, template);
            field.SetValue(current, template);
        }
        var arguments = managerType.GetConstructors().Single().GetParameters().Select(p =>
            p.ParameterType == typeof(Miningcore.Time.IMasterClock) ? (object) new MockMasterClock() :
                Substitute.For(new[] { p.ParameterType }, Array.Empty<object>())).ToArray();
        var manager = Activator.CreateInstance(managerType, arguments);
        managerType.BaseType.GetField("currentJob", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(manager, current);
        var workerType = assembly.GetType($"{ns}.{family}WorkerJob");
        var assigned = Activator.CreateInstance(workerType, "assigned", 10d);
        workerType.GetProperty("Height").SetValue(assigned, old is ZanoJob zano ? (object) zano.Height : 100u);
        workerType.GetProperty("DifficultyTemplate", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(assigned, old);
        var context = (WorkerContextBase) Activator.CreateInstance(assembly.GetType($"{ns}.{family}WorkerContext"));
        context.Init(10, null, new MockMasterClock());
        var connection = new StratumConnection(NLog.LogManager.GetLogger("blob-template-test"),
            new Microsoft.IO.RecyclableMemoryStreamManager(), new MockMasterClock(), "blob-template-test", true);
        connection.SetContext(context);
        var request = Activator.CreateInstance(assembly.GetType($"{ns}.StratumRequests.{family}SubmitShareRequest"));
        var failure = await Assert.ThrowsAsync<StratumException>(async () =>
            await (ValueTask<Share>) managerType.GetMethod("SubmitShareAsync").Invoke(manager,
                new[] { connection, request, assigned, (object) CancellationToken.None }));
        Assert.Equal("block expired", failure.Message);
        if(old is ZanoJob stale)
        {
            Assert.Empty(stale.AcceptedNonces);
            Assert.Empty(((ZanoJob) current).AcceptedNonces);
            return;
        }
        var submissions = workerType.GetField("Submissions").GetValue(assigned);
        Assert.Equal(0, (int) submissions.GetType().GetProperty("Count").GetValue(submissions));
    }

    [Fact]
    public void BeamDownwardRetargetDoesNotApplyToEarlierReceipts()
    {
        var time = new ManualTimeProvider();
        var worker = new BeamWorkerContext();
        worker.Init(32, null, new MockMasterClock(), time);
        var template = new BeamJob();
        NonBitcoinCandidateCreditTests.ConfigurePolicy(template);
        var old = template.ForWorker(worker);
        var receipt = worker.CaptureShareReceipt();
        time.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        worker.SetDifficulty(8);
        var current = template.ForWorker(worker, nextId: () => "2");
        using(worker.UseShareReceipt(receipt))
        {
            Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(12, false, old));
            Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(12, false, current));
        }
        using(worker.UseShareReceipt(worker.CaptureShareReceipt()))
            Assert.Equal(8d, worker.ValidateShareDifficulty(12, false, current));
    }

    [Fact]
    public void BeamStableInputKeepsSeparateNumericEchoesAndIssuedTargets()
    {
        var worker = new BeamWorkerContext();
        worker.Init(10, null, new MockMasterClock());
        var template = new BeamJob();
        NonBitcoinCandidateCreditTests.ConfigurePolicy(template);
        typeof(BeamJob).GetProperty("JobId").SetValue(template, "12345");
        var old = template.ForWorker(worker);
        worker.AddJob(old, 4);
        worker.SetDifficulty(40);
        var current = template.ForWorker(worker, nextId: () => "12346");
        worker.AddJob(current, 4);
        Assert.Equal("12345", old.JobId);
        Assert.Equal("12346", current.JobId);
        Assert.Same(old, worker.GetJob(long.Parse(old.JobId).ToString()));
        Assert.Same(current, worker.GetJob(long.Parse(current.JobId).ToString()));
        Assert.Equal(10, worker.ValidateShareDifficulty(20, true, worker.GetJob(old.JobId)));
        Assert.Throws<StratumException>(() => worker.ValidateShareDifficulty(20, false, worker.GetJob(current.JobId)));
        Assert.Equal(40, worker.ValidateShareDifficulty(40, false, worker.GetJob(current.JobId)));
    }
}
