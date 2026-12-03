using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Miningcore.Time;
using Miningcore.VarDiff;
using Newtonsoft.Json;
using NSubstitute;
using NLog;
using Xunit;

namespace Miningcore.Tests.Mining;

public class PoolBaseVarDiffTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static IEnumerable<object[]> Races => VarDiffMonotonicTests.Families.SelectMany(family =>
        from duringCalculation in new[] { false, true }
        from replace in new[] { false, true }
        from deferred in new[] { false, true }
        select new object[] { family[0], family[1], duringCalculation, replace, deferred });

    [Theory]
    [MemberData(nameof(Races))]
    public async Task AllFamilies_ExplicitAssignmentWaitsForCalculationAndPublicationThenWins(
        string family, bool idle, bool duringCalculation, bool replace, bool deferred)
    {
        await using var fixture = new Fixture(family, deferred);
        var worker = fixture.Connection.Context;
        var original = worker.VarDiff;
        fixture.Time.Timestamp = 5 * TimeSpan.TicksPerSecond;
        using var calculationRelease = new ManualResetEventSlim();
        var reached = Signal();
        var publicationRelease = Signal();
        if(duringCalculation)
            fixture.Time.OnSample = () =>
            {
                Assert.True(Monitor.IsEntered(original)); // After the manager identity check.
                reached.TrySetResult();
                Assert.True(calculationRelease.Wait(Timeout));
            };
        else
            fixture.Pool.BeforePublication = async () =>
            {
                Assert.NotNull(original.LastUpdate); // Calculation returned; publication has not started.
                reached.TrySetResult();
                await publicationRelease.Task.WaitAsync(Timeout);
            };

        var waiting = Signal();
        fixture.Pool.AssignmentWaiting = () => waiting.TrySetResult();
        var update = Task.Run(() => fixture.Pool.Retarget(fixture.Connection, idle));
        Task fixedAssignment = null;
        try
        {
            await reached.Task.WaitAsync(Timeout);
            fixedAssignment = fixture.Pool.AssignExplicit(fixture.Connection, replace);
            await waiting.Task.WaitAsync(Timeout); // Actual semaphore contention, not a sleep.
            Assert.False(fixedAssignment.IsCompleted);
            Assert.Same(original, worker.VarDiff);
            Assert.Equal(10, worker.Difficulty);
        }
        finally
        {
            fixture.Time.OnSample = null;
            calculationRelease.Set();
            publicationRelease.TrySetResult();
        }
        await update.WaitAsync(Timeout);
        await fixedAssignment.WaitAsync(Timeout);
        Assert.Equal(55, worker.Difficulty);
        Assert.False(worker.HasPendingDifficulty);
        Assert.False(worker.ApplyPendingDifficulty()); // Deferred work cannot resurrect the old assignment.
        Assert.Equal(replace, worker.VarDiff != null);
        if(replace)
        {
            Assert.NotSame(original, worker.VarDiff);
            Assert.Equal(0, worker.VarDiff.CreatedTimestamp);
            Assert.Null(worker.VarDiff.LastShareTimestamp);
        }
        Assert.Equal(deferred ? new[] { 55d } : new[] { 20d, 55d }, fixture.Pool.Notifications);
        // A later sweep uses the authoritative context, never the old provider.
        await fixture.Pool.Retarget(fixture.Connection, true);
        Assert.Equal(55, worker.Difficulty);
        Assert.False(worker.HasPendingDifficulty);
        Assert.Equal(55, fixture.Pool.Notifications.Last());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitAssignmentBeforeCalculation_ClearsPendingAndPreventsOldPublication(bool replace)
    {
        await using var fixture = new Fixture();
        var original = fixture.Connection.Context.VarDiff;
        fixture.Connection.Context.EnqueueNewDifficulty(20);
        await fixture.Pool.AssignExplicit(fixture.Connection, replace);
        fixture.Time.Timestamp = 30 * TimeSpan.TicksPerSecond;
        await fixture.Pool.Retarget(fixture.Connection, true);
        Assert.Null(original.LastUpdate);
        Assert.Equal(new[] { 55d }, fixture.Pool.Notifications);
        Assert.False(fixture.Connection.Context.HasPendingDifficulty);
    }

    [Fact]
    public async Task OnConnect_PassesTheProductionDefaultAndInjectedProviderThroughInit()
    {
        await using var fixture = new Fixture();
        Assert.Same(fixture.Time, fixture.Connection.Context.VarDiff.TimeProvider);
        fixture.Pool.VarDiffTimeProvider = TimeProvider.System;
        var before = TimeProvider.System.GetTimestamp();
        fixture.Pool.Connect(fixture.Connection, fixture.Connection.LocalEndpoint);
        var after = TimeProvider.System.GetTimestamp();
        Assert.Same(TimeProvider.System, fixture.Connection.Context.VarDiff.TimeProvider);
        Assert.InRange(fixture.Connection.Context.VarDiff.CreatedTimestamp, before, after);
    }

    [Fact]
    public async Task CancellationWhileWaitingForAssignment_DoesNotMutateAndReleasesNoUnownedGate()
    {
        await using var fixture = new Fixture();
        var context = fixture.Connection.Context;
        await context.AssignmentGate.WaitAsync();
        using var cancel = new CancellationTokenSource();
        var waiting = Signal();
        fixture.Pool.AssignmentWaiting = () => waiting.TrySetResult();
        try
        {
            var update = fixture.Pool.Retarget(fixture.Connection, false, cancel.Token);
            await waiting.Task.WaitAsync(Timeout);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update);
            Assert.Equal(0, context.AssignmentGate.CurrentCount);
            Assert.Null(context.VarDiff.LastUpdate);
            Assert.False(context.HasPendingDifficulty);
        }
        finally { context.AssignmentGate.Release(); }
        await fixture.Pool.AssignExplicit(fixture.Connection, false).WaitAsync(Timeout);
    }

    [Fact]
    public async Task FailedPublication_ReleasesAssignmentGateAndRejectsLaterAssignments()
    {
        await using var fixture = new Fixture();
        fixture.Time.Timestamp = 5 * TimeSpan.TicksPerSecond;
        fixture.Pool.BeforePublication = () => throw new InvalidOperationException("publication failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Pool.Retarget(fixture.Connection, true));
        await fixture.Pool.AssignExplicit(fixture.Connection, false).WaitAsync(Timeout);
        Assert.Equal(10, fixture.Connection.Context.Difficulty);
        Assert.True(fixture.Connection.IsDisconnectRequested);
        Assert.False(fixture.Connection.Context.HasPendingDifficulty);
        Assert.Equal(1, fixture.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecursiveAssignment_FailsImmediatelyAcrossAwaitAndReleasesTheGate(bool childTask)
    {
        await using var fixture = new Fixture();
        await fixture.Pool.AssignOperation(fixture.Connection, async () =>
        {
            await Task.Yield();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => childTask
                ? Task.Run(() => fixture.Pool.AssignExplicit(fixture.Connection, false))
                : fixture.Pool.AssignExplicit(fixture.Connection, false));
            Assert.Contains("re-enter", failure.Message);
            Assert.Equal(0, fixture.Connection.Context.AssignmentGate.CurrentCount);
            Assert.Equal(10, fixture.Connection.Context.Difficulty);
        }).WaitAsync(Timeout);
        await fixture.Pool.AssignExplicit(fixture.Connection, false).WaitAsync(Timeout);
        Assert.Equal(55, fixture.Connection.Context.Difficulty);
        Assert.Equal(1, fixture.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssignmentOwnership_RejectsOtherWorkersBeforeWaiting(bool childTask)
    {
        await using var first = new Fixture();
        await using var second = new Fixture();
        await first.Pool.AssignOperation(first.Connection, async () =>
        {
            await Task.Yield();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => childTask
                ? Task.Run(() => second.Pool.AssignExplicit(second.Connection, false))
                : second.Pool.AssignExplicit(second.Connection, false));
            Assert.Contains("cannot nest across workers", error.Message);
            Assert.Equal(1, second.Connection.Context.AssignmentGate.CurrentCount);
            Assert.Equal(10, second.Connection.Context.Difficulty);
        }).WaitAsync(Timeout);
        Assert.Equal(1, first.Connection.Context.AssignmentGate.CurrentCount);
        Assert.Equal(1, second.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Fact]
    public async Task IndependentOppositeOrderAssignments_BothFailWithoutDeadlockAndReleaseTheirGates()
    {
        await using var first = new Fixture();
        await using var second = new Fixture();
        var bothOwned = Signal();
        var owners = 0;
        Task Attempt(Fixture owner, Fixture target) => Task.Run(() => owner.Pool.AssignOperation(owner.Connection, async () =>
        {
            if(Interlocked.Increment(ref owners) == 2)
                bothOwned.SetResult();
            await bothOwned.Task.WaitAsync(Timeout);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => target.Pool.AssignExplicit(target.Connection, false));
            Assert.Contains("cannot nest across workers", error.Message);
        }));
        await Task.WhenAll(Attempt(first, second), Attempt(second, first)).WaitAsync(Timeout);
        await Task.WhenAll(first.Pool.AssignExplicit(first.Connection, false), second.Pool.AssignExplicit(second.Connection, false))
            .WaitAsync(Timeout);
        Assert.Equal(55, first.Connection.Context.Difficulty);
        Assert.Equal(55, second.Connection.Context.Difficulty);
        Assert.Equal(1, first.Connection.Context.AssignmentGate.CurrentCount);
        Assert.Equal(1, second.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Fact]
    public async Task DetachedBackgroundAssignment_WithSuppressedFlowWaitsThenAcquiresAfterOwnerRelease()
    {
        await using var fixture = new Fixture();
        var waiting = Signal();
        fixture.Pool.AssignmentWaiting = () => waiting.TrySetResult();
        Task child = null;
        await fixture.Pool.AssignOperation(fixture.Connection, async () =>
        {
            // Suppression applies only to synchronous task scheduling, never await.
            using(ExecutionContext.SuppressFlow())
                child = Task.Run(() => fixture.Pool.AssignExplicit(fixture.Connection, false));
            await waiting.Task.WaitAsync(Timeout);
            Assert.False(child.IsCompleted);
            Assert.Equal(10, fixture.Connection.Context.Difficulty);
        }).WaitAsync(Timeout);
        await child.WaitAsync(Timeout);
        Assert.Equal(55, fixture.Connection.Context.Difficulty);
        Assert.Equal(1, fixture.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Fact]
    public async Task ReleasedParentOwnership_DoesNotPermitChildToNestAnotherWorker()
    {
        await using var first = new Fixture();
        await using var second = new Fixture();
        var releaseChild = Signal();
        Task child = null;
        await first.Pool.AssignOperation(first.Connection, () =>
        {
            child = Task.Run(async () =>
            {
                await releaseChild.Task;
                await second.Pool.AssignOperation(second.Connection, async () =>
                {
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first.Pool.AssignExplicit(first.Connection, false));
                    Assert.Contains("cannot nest across workers", error.Message);
                });
            });
            return Task.CompletedTask;
        }).WaitAsync(Timeout);
        releaseChild.SetResult();
        await child.WaitAsync(Timeout);
        Assert.Equal(10, first.Connection.Context.Difficulty);
        Assert.Equal(1, first.Connection.Context.AssignmentGate.CurrentCount);
        Assert.Equal(1, second.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Fact]
    public async Task ChildOperation_AfterOwnerReleasedCanAcquireWithoutStaleAmbientOwnership()
    {
        await using var fixture = new Fixture();
        var releaseChild = Signal();
        Task child = null;
        await fixture.Pool.AssignOperation(fixture.Connection, () =>
        {
            child = Task.Run(async () =>
            {
                await releaseChild.Task;
                await fixture.Pool.AssignExplicit(fixture.Connection, false);
            });
            return Task.CompletedTask;
        });
        releaseChild.SetResult();
        await child.WaitAsync(Timeout);
        Assert.Equal(55, fixture.Connection.Context.Difficulty);
        Assert.Equal(1, fixture.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Fact]
    public async Task ContendedIdleSweep_SkipsWithoutTouchingTimingOrQueueingBehindTheOwner()
    {
        await using var fixture = new Fixture();
        var context = fixture.Connection.Context;
        var timestamp = context.VarDiff.LastShareTimestamp;
        fixture.Time.Timestamp = 30 * TimeSpan.TicksPerSecond;
        await context.AssignmentGate.WaitAsync();
        try
        {
            await fixture.Pool.Retarget(fixture.Connection, true).WaitAsync(Timeout);
            Assert.Equal(timestamp, context.VarDiff.LastShareTimestamp);
            Assert.Null(context.VarDiff.LastUpdate);
            Assert.False(context.HasPendingDifficulty);
            Assert.Empty(fixture.Pool.Notifications);
            Assert.Equal(0, context.AssignmentGate.CurrentCount);
        }
        finally { context.AssignmentGate.Release(); }
        await fixture.Pool.Retarget(fixture.Connection, true).WaitAsync(Timeout);
        Assert.Single(fixture.Pool.Notifications);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NestedAssignmentBroadcast_FailsBeforeIterationWithoutDisconnectingMiners(bool populated, bool guarded)
    {
        await using var owner = new Fixture();
        await using var peer = new Fixture();
        owner.Connection.Context.IsAuthorized = populated;
        peer.Connection.Context.IsAuthorized = populated;
        owner.Pool.AddConnection(peer.Connection);
        using var logs = new LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${level}|${message}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(LogLevel.Error, LogLevel.Fatal, target);
        logs.Configuration = logging;
        owner.Pool.SetLogger(logs.GetLogger("nested-broadcast"));
        var publications = 0;
        Task Publish() { Interlocked.Increment(ref publications); return Task.CompletedTask; }

        await owner.Pool.AssignOperation(owner.Connection, async () =>
        {
            if(guarded)
                await owner.Pool.BroadcastGuarded(Publish);
            else
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => owner.Pool.Broadcast(Publish));
                Assert.Contains("cannot nest", error.Message);
            }
            Assert.Equal(0, publications);
            Assert.Contains("PoolBase.NestedAssignmentBroadcast", Assert.Single(target.Logs));
            Assert.Equal(0, owner.Connection.Context.AssignmentGate.CurrentCount);
            Assert.Equal(1, peer.Connection.Context.AssignmentGate.CurrentCount);
            Assert.False(owner.Connection.IsDisconnectRequested);
            Assert.False(peer.Connection.IsDisconnectRequested);
        }).WaitAsync(Timeout);

        await owner.Pool.Broadcast(Publish).WaitAsync(Timeout);
        Assert.Equal(populated ? 2 : 0, publications);
        Assert.True(owner.Connection.IsAlive);
        Assert.True(peer.Connection.IsAlive);
        Assert.Equal(1, owner.Connection.Context.AssignmentGate.CurrentCount);
        Assert.Equal(1, peer.Connection.Context.AssignmentGate.CurrentCount);
        Assert.Single(target.Logs);
    }

    [Theory]
    [InlineData(600, 601, true)]
    [InlineData(600, 600, false)]
    [InlineData(0, 601, false)]
    public async Task MinerSweep_IdleTimeoutIsInformationalAndDoesNotInterruptPeers(int timeout, int elapsed, bool evicted)
    {
        await using var worker = new Fixture();
        await using var peer = new Fixture();
        worker.Pool.AddConnection(peer.Connection);
        worker.Pool.Config.ClientConnectionTimeout = timeout;
        worker.Connection.Context.IsAuthorized = peer.Connection.Context.IsAuthorized = true;
        // Both fixture clocks start at the same fixed instant; only this worker is aged.
        worker.Connection.Context.LastActivity = worker.Connection.Context.LastActivity.AddSeconds(-elapsed);
        using var logs = new LogFactory();
        var target = worker.Pool.CaptureSweepLogs(logs);
        var delivered = new ConcurrentBag<StratumConnection>();

        await worker.Pool.Sweep(connection =>
        {
            delivered.Add(connection);
            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        Assert.Contains(peer.Connection, delivered);
        Assert.False(peer.Connection.IsDisconnectRequested);
        Assert.Equal(!evicted, delivered.Contains(worker.Connection));
        Assert.Equal(evicted, worker.Connection.IsDisconnectRequested);
        if(evicted)
        {
            await worker.Completion.WaitAsync(Timeout);
            Assert.False(worker.Connection.IsAlive);
            Assert.False(worker.Pool.IsRegistered(worker.Connection));
            Assert.Equal($"Info|[{worker.Connection.ConnectionId}] Worker disconnected: idle timeout exceeded", Assert.Single(target.Logs));
        }
        else
            Assert.Empty(target.Logs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnauthorizedWorker_BothWorkerSweepsCheckOnlyIdleExpiry(bool idlePass)
    {
        await using var worker = new Fixture();
        var pool = worker.Pool;
        var context = worker.Connection.Context;
        context.IsAuthorized = false;
        pool.Config.Banning = new PoolShareBasedBanningConfig { Enabled = true, MinerEffortPercent = 100, MinerEffortTime = 60 };
        int attempts = 0, deliveries = 0;
        pool.EnteringAssignment = _ => attempts++;
        Task Pass() => (idlePass ? pool.RunIdleVarDiffPassAsync(default) :
            pool.Broadcast(() => { deliveries++; return Task.CompletedTask; })).WaitAsync(Timeout);

        context.LastActivity = Fixture.StartTime.AddSeconds(-601);
        pool.Config.ClientConnectionTimeout = 0;
        await Pass();
        Assert.False(worker.Connection.IsDisconnectRequested);
        context.LastActivity = Fixture.StartTime.AddSeconds(-600);
        pool.Config.ClientConnectionTimeout = 600;
        await Pass();
        Assert.False(worker.Connection.IsDisconnectRequested);
        context.LastActivity = Fixture.StartTime.AddSeconds(-601);
        await Pass();
        await worker.Completion.WaitAsync(Timeout);
        Assert.False(pool.IsRegistered(worker.Connection));
        Assert.Equal(0, attempts);
        Assert.Equal(0, deliveries);
        await pool.Database.DidNotReceive().OpenConnectionAsync();
        pool.Bus.Received(1).SendMessage(Arg.Is<TelemetryEvent>(e =>
            e.Category == TelemetryCategory.StratumAdmission && e.Info == "idle-timeout"), Arg.Any<string>());
    }

    [Fact]
    public async Task ExpiryOnlyPass_DoesNotCheckEffortOrEnterAssignmentEvenWhenAuthorized()
    {
        await using var worker = new Fixture();
        var pool = worker.Pool;
        pool.Config.ClientConnectionTimeout = 600;
        pool.Config.Banning = new PoolShareBasedBanningConfig { Enabled = true, MinerEffortPercent = 100, MinerEffortTime = 60 };
        var attempts = 0;
        pool.EnteringAssignment = _ => attempts++;
        await pool.RunIdleExpiryPassAsync(default).WaitAsync(Timeout);
        Assert.False(worker.Connection.IsDisconnectRequested);
        worker.Connection.Context.LastActivity = Fixture.StartTime.AddSeconds(-601);
        await pool.RunIdleExpiryPassAsync(default).WaitAsync(Timeout);
        await worker.Completion.WaitAsync(Timeout);
        Assert.Equal(0, attempts);
        Assert.Empty(pool.Notifications);
        await pool.Database.DidNotReceive().OpenConnectionAsync();
        pool.Bus.Received(1).SendMessage(Arg.Is<TelemetryEvent>(e =>
            e.Category == TelemetryCategory.StratumAdmission && e.Info == "idle-timeout"), Arg.Any<string>());
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(false, 60, 30)]
    [InlineData(true, 0, 7)]
    [InlineData(true, 60, 7)]
    public async Task PeriodicIdleSweep_UsesAtMostOneTimerAcrossPorts(bool mixed, int timeout, int cadence)
    {
        await using var fixture = new Fixture();
        var pool = fixture.Pool;
        var timerClock = Substitute.For<TimeProvider>();
        pool.VarDiffTimeProvider = timerClock;
        pool.Config.ClientConnectionTimeout = timeout;
        pool.Config.VardiffIdleSweepInterval = mixed ? 7 : -1;
        StratumListenerReservation Listen(VarDiffConfig varDiff)
        {
            var socket = StratumServer.CreateBoundSocket(new IPEndPoint(IPAddress.Loopback, 0));
            var endpoint = new StratumEndpoint((IPEndPoint) socket.LocalEndPoint, new PoolEndpoint { Difficulty = 1, VarDiff = varDiff });
            pool.Config.Ports[endpoint.IPEndPoint.Port] = endpoint.PoolEndpoint;
            var listener = new StratumListenerReservation(pool.Config.Id, endpoint, socket);
            listener.Activate();
            return listener;
        }

        using var first = Listen(null);
        using var second = Listen(mixed ? new VarDiffConfig() : null);
        using var stop = new CancellationTokenSource();
        var lifetime = pool.RunStratum(stop.Token, new[] { first, second });
        try
        {
            timerClock.ReceivedWithAnyArgs(cadence == 0 ? 0 : 1).CreateTimer(default, default, default, default);
            if(cadence != 0)
                timerClock.Received(1).CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object>(),
                    TimeSpan.FromSeconds(cadence), TimeSpan.FromSeconds(cadence));
        }
        finally
        {
            stop.Cancel();
            await lifetime.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task RegisteredSocket_SkipsExpiryUntilInitializedAndWorkUntilAuthorized()
    {
        var established = Signal();
        await using var worker = new Fixture(onRequest: _ => { established.TrySetResult(); return Task.CompletedTask; });
        await worker.SendRequestAsync();
        await established.Task.WaitAsync(Timeout);
        var pool = worker.Pool;
        pool.Config.ClientConnectionTimeout = 600;
        worker.Connection.Context.IsAuthorized = true;
        using var logs = new LogFactory();
        var target = pool.CaptureSweepLogs(logs);
        using var stop = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var initializing = Signal();
        var initialized = Signal();
        var allowAuthorization = Signal();
        var authorized = Signal();
        pool.AtCandidateSetup = () =>
        {
            initializing.TrySetResult();
            if(!resume.Wait(Timeout))
                throw new TimeoutException("Test did not release worker initialization");
            return true;
        };
        pool.RequestHandler = async c =>
        {
            initialized.TrySetResult();
            await allowAuthorization.Task.WaitAsync(Timeout);
            c.Context.IsAuthorized = true;
            authorized.TrySetResult();
        };
        var socket = StratumServer.CreateBoundSocket(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint) socket.LocalEndPoint;
        var port = pool.Config.Ports.Values.Single();
        pool.Config.Ports.Add(endpoint.Port, port);
        using var listener = new StratumListenerReservation(pool.Config.Id, new StratumEndpoint(endpoint, port), socket);
        listener.Activate();
        var lifetime = pool.RunAsync(stop.Token, listener);
        using var peer = new TcpClient(AddressFamily.InterNetwork);
        StratumConnection starting = null;
        try
        {
            await peer.ConnectAsync(endpoint).WaitAsync(Timeout);
            await initializing.Task.WaitAsync(Timeout);
            starting = pool.OtherThan(worker.Connection);
            Assert.Null(starting.Context); // Even the initial difficulty policies are not yet installed.
            Assert.Equal(0, pool.TrackedConnectionTaskCount);
            Assert.Equal((1, 1), pool.ConnectionAdmission.Snapshot);
            var jobs = new ConcurrentBag<StratumConnection>();
            var assignments = new ConcurrentBag<StratumConnection>();
            pool.EnteringAssignment = assignments.Add;
            await pool.RunIdleExpiryPassAsync(stop.Token).WaitAsync(Timeout);
            Assert.Empty(assignments);
            await pool.Broadcast(c => { jobs.Add(c); return Task.CompletedTask; }).WaitAsync(Timeout);
            Assert.Same(worker.Connection, Assert.Single(jobs));
            assignments.Clear();
            await pool.RunIdleVarDiffPassAsync(stop.Token).WaitAsync(Timeout);
            Assert.Same(worker.Connection, Assert.Single(assignments));
            Assert.False(starting.IsDisconnectRequested);
            resume.Set();
            await peer.GetStream().WriteAsync("{\"id\":1,\"method\":\"mining.authorize\",\"params\":[]}\n"u8.ToArray());
            await initialized.Task.WaitAsync(Timeout);
            Assert.False(starting.Context.IsAuthorized);
            jobs.Clear();
            await pool.Broadcast(c => { jobs.Add(c); return Task.CompletedTask; }).WaitAsync(Timeout);
            Assert.Same(worker.Connection, Assert.Single(jobs));
            assignments.Clear();
            await pool.RunIdleVarDiffPassAsync(stop.Token).WaitAsync(Timeout);
            Assert.Same(worker.Connection, Assert.Single(assignments));
            Assert.False(starting.IsDisconnectRequested);
            allowAuthorization.TrySetResult();
            await authorized.Task.WaitAsync(Timeout);
            jobs.Clear();
            await pool.Broadcast(c => { jobs.Add(c); return Task.CompletedTask; }).WaitAsync(Timeout);
            Assert.Contains(starting, jobs);
            Assert.Contains(worker.Connection, jobs);
        }
        finally
        {
            resume.Set();
            allowAuthorization.TrySetResult();
            stop.Cancel();
            await lifetime.WaitAsync(Timeout);
        }
        Assert.False(pool.IsRegistered(starting));
        Assert.Equal(0, pool.TrackedConnectionTaskCount);
        Assert.True(SpinWait.SpinUntil(() => pool.ConnectionAdmission.Snapshot == (0, 0), Timeout));
        Assert.DoesNotContain(target.Logs, line => line.StartsWith("Error|", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdleJobBroadcasts_ClaimOneEvictionBeforeEnteringAssignment(bool authorized)
    {
        var now = Fixture.StartTime;
        var clock = Substitute.For<IMasterClock>();
        clock.Now.Returns(now);
        await using var worker = new Fixture(poolClock: clock);
        await using var peer = new Fixture();
        worker.Pool.Config.ClientConnectionTimeout = 600;
        worker.Connection.Context.IsAuthorized = authorized;
        peer.Connection.Context.IsAuthorized = true;
        worker.Connection.Context.LastActivity = now.AddSeconds(-601);
        using var logs = new LogFactory();
        var target = worker.Pool.CaptureSweepLogs(logs);
        // Park the first sweep *inside* the timeout check with only the idle worker registered.
        // The second sweep must finish delivering to the peer and closing the worker before
        // the first can try to claim that same disconnect. Transport uses its own fixed clock.
        var sampled = Signal();
        using var resume = new ManualResetEventSlim();
        var samples = 0;
        clock.Now.Returns(_ =>
        {
            if(Interlocked.Increment(ref samples) == 1)
            {
                sampled.SetResult();
                if(!resume.Wait(Timeout))
                    throw new TimeoutException("Timed out waiting for the overlapping broadcast");
            }
            return now;
        });
        var attempts = new ConcurrentBag<StratumConnection>();
        var firstDeliveries = new ConcurrentBag<StratumConnection>();
        var secondDeliveries = new ConcurrentBag<StratumConnection>();
        worker.Pool.EnteringAssignment = attempts.Add;
        var first = worker.Pool.Broadcast(c => { firstDeliveries.Add(c); return Task.CompletedTask; });
        try
        {
            await sampled.Task.WaitAsync(Timeout);
            worker.Pool.AddConnection(peer.Connection);
            await worker.Pool.Broadcast(c => { secondDeliveries.Add(c); return Task.CompletedTask; }).WaitAsync(Timeout);
        }
        finally
        {
            resume.Set();
            await first.WaitAsync(Timeout);
        }
        await worker.Completion.WaitAsync(Timeout);
        // The in-progress enumeration need not see a newly registered peer.
        Assert.All(firstDeliveries, c => Assert.Same(peer.Connection, c));
        Assert.Same(peer.Connection, Assert.Single(secondDeliveries));
        Assert.DoesNotContain(worker.Connection, attempts);
        Assert.False(peer.Connection.IsDisconnectRequested);
        Assert.Equal(1, worker.Connection.Context.AssignmentGate.CurrentCount);
        Assert.False(worker.Pool.IsRegistered(worker.Connection));
        Assert.Equal($"Info|[{worker.Connection.ConnectionId}] Worker disconnected: idle timeout exceeded", Assert.Single(target.Logs));
        worker.Pool.Bus.Received(1).SendMessage(Arg.Is<TelemetryEvent>(e =>
            e.Category == TelemetryCategory.StratumAdmission && e.Info == "idle-timeout"), Arg.Any<string>());
    }

    [Fact]
    public async Task MinerSweep_LeavesAnAlreadyClaimedDisconnectToItsOwner()
    {
        await using var worker = new Fixture();
        worker.Pool.Config.ClientConnectionTimeout = 600;
        worker.Connection.Context.IsAuthorized = true;
        worker.Connection.Context.LastActivity = Fixture.StartTime.AddSeconds(-601);
        using var logs = new LogFactory();
        var target = worker.Pool.CaptureSweepLogs(logs);
        Assert.True(worker.Connection.TryBeginDisconnect());
        worker.Pool.Config.Banning = new PoolShareBasedBanningConfig { Enabled = true, MinerEffortPercent = 100, MinerEffortTime = 60 };
        var deliveries = 0;
        await worker.Pool.Sweep(_ => { deliveries++; return Task.CompletedTask; }).WaitAsync(Timeout);
        Assert.Equal(0, deliveries);
        Assert.True(worker.Connection.IsAlive);
        Assert.Empty(target.Logs);
        await worker.Pool.Database.DidNotReceive().OpenConnectionAsync();
        worker.Pool.Bus.DidNotReceive().SendMessage(Arg.Is<TelemetryEvent>(e =>
            e.Category == TelemetryCategory.StratumAdmission && e.Info == "idle-timeout"), Arg.Any<string>());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task MinerSweep_DrainingPeerIsNotAnIdleEviction(bool eofDuringTimeoutCheck, bool authorized)
    {
        var entered = Signal();
        var draining = Signal();
        var releaseHandler = Signal();
        var sampled = Signal();
        using var resumeClock = new ManualResetEventSlim();
        var clock = Substitute.For<IMasterClock>();
        clock.Now.Returns(Fixture.StartTime);
        await using var worker = new Fixture(poolClock: clock, onRequest: async ct =>
        {
            using var registration = ct.Register(() => draining.TrySetResult());
            entered.TrySetResult();
            await releaseHandler.Task;
        });
        worker.Pool.Config.ClientConnectionTimeout = 600;
        worker.Connection.Context.IsAuthorized = authorized;
        worker.Connection.Context.LastActivity = Fixture.StartTime.AddSeconds(-601);
        using var logs = new LogFactory();
        var target = worker.Pool.CaptureSweepLogs(logs);
        var assignments = 0;
        worker.Pool.EnteringAssignment = _ => Interlocked.Increment(ref assignments);
        var deliveries = 0;
        Task Broadcast() => worker.Pool.Broadcast(() => { deliveries++; return Task.CompletedTask; });
        Task sweep = null;
        try
        {
            await worker.SendRequestAsync();
            await entered.Task.WaitAsync(Timeout);
            if(eofDuringTimeoutCheck)
            {
                clock.Now.Returns(_ =>
                {
                    sampled.TrySetResult();
                    if(!resumeClock.Wait(Timeout))
                        throw new TimeoutException();
                    return Fixture.StartTime;
                });
                sweep = Broadcast();
                await sampled.Task.WaitAsync(Timeout);
            }
            worker.EndClientSend();
            await draining.Task.WaitAsync(Timeout); // Dispatch sets transportStopping before cancelling the handler.
            Assert.True(worker.Connection.IsTransportStopping);
            Assert.True(worker.Connection.IsAlive);
            Assert.False(worker.Connection.IsDisconnectRequested);
            resumeClock.Set();
            await (sweep ?? Broadcast()).WaitAsync(Timeout);
            Assert.False(worker.Connection.IsDisconnectRequested);
            Assert.Equal(0, assignments);
            Assert.Equal(0, deliveries);
            Assert.Empty(target.Logs);
            worker.Pool.Bus.DidNotReceive().SendMessage(Arg.Is<TelemetryEvent>(e =>
                e.Category == TelemetryCategory.StratumAdmission && e.Info == "idle-timeout"), Arg.Any<string>());
        }
        finally
        {
            resumeClock.Set();
            releaseHandler.TrySetResult();
        }
        await worker.Completion.WaitAsync(Timeout);
        Assert.False(worker.Pool.IsRegistered(worker.Connection));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentityChangeDuringEffortLookup_DoesNotActOnOldWorkersResult(bool revoked)
    {
        await using var fixture = new Fixture();
        var pool = fixture.Pool;
        pool.Config.Banning = new PoolShareBasedBanningConfig { Enabled = true, MinerEffortPercent = 100, MinerEffortTime = 60 };
        fixture.Connection.Context.AuthorizeIdentity("effort-worker", "rig");
        var entered = Signal();
        var release = Signal();
        pool.Database.OpenConnectionAsync().Returns(Task.FromResult(Substitute.For<System.Data.IDbConnection>()));
        pool.Shares.GetMinerEffortBetweenCreatedAsync(default, default, default, default, default, default).ReturnsForAnyArgs(async _ =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(Timeout);
            return (double?) 200;
        });
        var calls = 0;
        var sweep = pool.Sweep(_ => { calls++; return Task.CompletedTask; });
        try
        {
            await entered.Task.WaitAsync(Timeout);
            if(revoked)
                await pool.Revoke(fixture.Connection).WaitAsync(Timeout);
            else
                fixture.Connection.Context.AuthorizeIdentity("another-worker", "rig");
        }
        finally { release.TrySetResult(); }
        await sweep.WaitAsync(Timeout);
        Assert.Equal(revoked ? 0 : 1, calls);
        Assert.False(fixture.Connection.IsDisconnectRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EffortDisconnectAndRelogin_AreOrderedByTheWorkerGate(bool reloginFirst)
    {
        await using var fixture = new Fixture();
        var pool = fixture.Pool;
        var connection = fixture.Connection;
        var worker = connection.Context;
        worker.AuthorizeIdentity("original", "rig");
        pool.Config.Banning = new PoolShareBasedBanningConfig { Enabled = true, MinerEffortPercent = 100, MinerEffortTime = 60 };
        var bans = Substitute.For<IBanManager>();
        pool.SetBanManager(bans);
        pool.Database.OpenConnectionAsync().Returns(Task.FromResult(Substitute.For<System.Data.IDbConnection>()));
        pool.Shares.GetMinerEffortBetweenCreatedAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult<double?>(200));

        var owned = Signal();
        var release = Signal();
        var queued = Signal();
        pool.AfterAcquisition = async () => { owned.TrySetResult(); await release.Task.WaitAsync(Timeout); };
        pool.AssignmentWaiting = () => queued.TrySetResult();
        var deliveries = 0;
        Task Relogin() => pool.AssignOperation(connection, () =>
        {
            worker.AuthorizeIdentity("replacement", "rig");
            return Task.CompletedTask;
        });
        Task Sweep() => pool.Sweep(_ => { deliveries++; return Task.CompletedTask; });

        var first = reloginFirst ? Relogin() : Sweep();
        Task second;
        try
        {
            await owned.Task.WaitAsync(Timeout);
            second = reloginFirst ? Sweep() : Relogin();
            await queued.Task.WaitAsync(Timeout);
            // Both queries have completed before the effort decision takes its turn.
            await pool.Shares.Received(1).GetMinerEffortBetweenCreatedAsync(Arg.Any<System.Data.IDbConnection>(),
                pool.Config.Id, "original", Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.Equal(reloginFirst ? "replacement" : "original", worker.Miner);
        Assert.Equal(!reloginFirst, connection.IsDisconnectRequested);
        Assert.Equal(reloginFirst ? 1 : 0, deliveries);
        bans.Received(reloginFirst ? 0 : 1).Ban(IPAddress.Loopback, TimeSpan.FromSeconds(60));
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EffortPolicyDisconnect_ReportsOnlyUnexpectedBanFailureAsSweepError(bool failBan)
    {
        await using var fixture = new Fixture();
        var pool = fixture.Pool;
        using var logs = new LogFactory();
        var target = pool.CaptureSweepLogs(logs);
        fixture.Connection.Context.AuthorizeIdentity("test-miner", "rig");
        pool.Config.Banning = new PoolShareBasedBanningConfig { Enabled = true, MinerEffortPercent = 100, MinerEffortTime = 60 };
        var bans = Substitute.For<IBanManager>();
        pool.SetBanManager(bans);
        if(failBan)
            bans.When(x => x.Ban(Arg.Any<IPAddress>(), Arg.Any<TimeSpan>()))
                .Do(_ => throw new InvalidOperationException("test-only ban provider detail"));
        pool.Database.OpenConnectionAsync().Returns(Task.FromResult(Substitute.For<System.Data.IDbConnection>()));
        pool.Shares.GetMinerEffortBetweenCreatedAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult<double?>(200));

        var delivered = 0;
        await pool.Sweep(_ => { delivered++; return Task.CompletedTask; }).WaitAsync(Timeout);
        await fixture.Completion.WaitAsync(Timeout);
        bans.Received(1).Ban(IPAddress.Loopback, TimeSpan.FromSeconds(60));
        Assert.Equal(0, delivered);
        Assert.True(fixture.Connection.IsDisconnectRequested);
        Assert.False(pool.IsRegistered(fixture.Connection));
        Assert.Equal(failBan ? 1 : 0, target.Logs.Count(line => line.StartsWith("Error|") &&
            line.Contains("PoolBase.ForEachMinerAsync")));
        Assert.DoesNotContain(target.Logs, line => line.Contains("test-only ban provider detail"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationDrainsOwnedBackgroundAssignment_WithoutPublishingOrRetargeting(bool idle)
    {
        await using var fixture = new Fixture();
        var pool = fixture.Pool;
        var worker = fixture.Connection.Context;
        fixture.Time.Timestamp = 30 * TimeSpan.TicksPerSecond;
        var entered = Signal();
        var release = Signal();
        pool.AfterAcquisition = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(Timeout);
        };
        var initial = worker.Difficulty;
        var deliveries = 0;
        var sweep = idle ? pool.RunIdleVarDiffPassAsync(default) :
            pool.Broadcast(() => { deliveries++; return Task.CompletedTask; });
        Task revoke;
        try
        {
            await entered.Task.WaitAsync(Timeout);
            revoke = pool.Revoke(fixture.Connection);
            Assert.False(worker.IsAuthorized);
            Assert.False(revoke.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(sweep, revoke).WaitAsync(Timeout);
        Assert.Equal(initial, worker.Difficulty);
        Assert.Empty(pool.Notifications);
        Assert.Equal(0, deliveries);
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
        Assert.False(fixture.Connection.IsDisconnectRequested);
    }

    [Fact]
    public async Task MinerSweep_CancellationDuringEffortLookupSkipsCallback()
    {
        await using var worker = new Fixture();
        worker.Connection.Context.IsAuthorized = true;
        worker.Pool.Config.Banning = new PoolShareBasedBanningConfig { Enabled = true, MinerEffortPercent = 100, MinerEffortTime = 60 };
        var entered = Signal();
        var release = Signal();
        worker.Pool.Database.OpenConnectionAsync().Returns(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return Substitute.For<System.Data.IDbConnection>();
        });
        using var stop = new CancellationTokenSource();
        var deliveries = 0;
        var sweep = worker.Pool.Sweep(() => { deliveries++; return Task.CompletedTask; }, stop.Token);
        try
        {
            await entered.Task.WaitAsync(Timeout);
            stop.Cancel();
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep.WaitAsync(Timeout));
        Assert.Equal(0, deliveries);
        Assert.False(worker.Connection.IsDisconnectRequested);
    }

    [Fact]
    public async Task MinerSweep_IdleTelemetryFailureDoesNotInterruptPeers()
    {
        await using var worker = new Fixture();
        await using var peer = new Fixture();
        worker.Pool.AddConnection(peer.Connection);
        worker.Pool.Config.ClientConnectionTimeout = 600;
        worker.Connection.Context.IsAuthorized = peer.Connection.Context.IsAuthorized = true;
        worker.Connection.Context.LastActivity = Fixture.StartTime.AddSeconds(-601);
        using var logs = new LogFactory();
        var target = worker.Pool.CaptureSweepLogs(logs, LogLevel.Debug);
        target.Layout = "${level}|${message}${exception:format=tostring}";
        var attempts = 0;
        worker.Pool.Bus.When(x => x.SendMessage(Arg.Is<TelemetryEvent>(e =>
            e.Category == TelemetryCategory.StratumAdmission && e.Info == "idle-timeout"), Arg.Any<string>()))
            .Do(_ => { Interlocked.Increment(ref attempts); throw new InvalidOperationException("telemetry unavailable"); });

        var deliveries = new ConcurrentBag<StratumConnection>();
        await worker.Pool.Broadcast(c => { deliveries.Add(c); return Task.CompletedTask; }).WaitAsync(Timeout);
        await worker.Completion.WaitAsync(Timeout);
        Assert.Equal(1, attempts);
        Assert.False(worker.Connection.IsAlive);
        Assert.False(worker.Pool.IsRegistered(worker.Connection));
        Assert.Same(peer.Connection, Assert.Single(deliveries));
        Assert.False(peer.Connection.IsDisconnectRequested);
        Assert.Equal($"Info|[{worker.Connection.ConnectionId}] Worker disconnected: idle timeout exceeded",
            Assert.Single(target.Logs.Where(line => !line.StartsWith("Debug|"))));
        Assert.Equal("Debug|Stratum diagnostic " +
            $"{{\"event\":\"PublicationCleanupFailure\",\"connectionId\":\"{worker.Connection.ConnectionId}\",\"failure\":\"invalid-operation\"}}",
            Assert.Single(target.Logs.Where(line => line.Contains("PublicationCleanupFailure"))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MinerSweep_OnlySuppressesCancellationOfItsOwningToken(bool shutdown)
    {
        await using var fixture = new Fixture();
        using var logs = new LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${level}|${message}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(LogLevel.Error, LogLevel.Fatal, target);
        logs.Configuration = logging;
        fixture.Pool.SetLogger(logs.GetLogger("shutdown-sweep"));
        fixture.Connection.Context.IsAuthorized = true;
        using var cancel = new CancellationTokenSource();
        var sweep = fixture.Pool.Sweep(async () =>
        {
            await Task.Yield();
            if(shutdown)
                cancel.Cancel();
            throw new OperationCanceledException("sweep canceled", cancel.Token);
        }, cancel.Token);
        if(shutdown)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        else
            await sweep;
        Assert.Equal(shutdown ? 0 : 1, target.Logs.Count);
        Assert.Equal(!shutdown, fixture.Connection.IsDisconnectRequested);
    }

    [Fact]
    public async Task MinerSweep_CallbackTimeoutIsNotAnIdleEviction()
    {
        await using var fixture = new Fixture();
        await using var peer = new Fixture();
        fixture.Pool.AddConnection(peer.Connection);
        fixture.Pool.Config.ClientConnectionTimeout = 600;
        fixture.Connection.Context.IsAuthorized = peer.Connection.Context.IsAuthorized = true;
        using var logs = new LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${level}|${message}|${exception}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(LogLevel.Info, LogLevel.Fatal, target);
        logs.Configuration = logging;
        fixture.Pool.SetLogger(logs.GetLogger("broadcast-failure"));

        var deliveries = 0;
        await fixture.Pool.Sweep(connection =>
        {
            if(connection == fixture.Connection)
                throw new TimeoutException("private diagnostic sentinel");
            Interlocked.Increment(ref deliveries);
            return Task.CompletedTask;
        }).WaitAsync(Timeout);
        await fixture.Completion.WaitAsync(Timeout);

        var message = Assert.Single(target.Logs);
        Assert.StartsWith("Error|", message);
        Assert.Contains("PoolBase.ForEachMinerAsync", message);
        Assert.Contains($"\"connectionId\":\"{fixture.Connection.ConnectionId}\"", message);
        Assert.DoesNotContain("private diagnostic sentinel", message);
        Assert.True(fixture.Connection.IsDisconnectRequested);
        Assert.Equal(1, deliveries);
        Assert.True(peer.Connection.IsAlive);
        Assert.False(peer.Connection.IsDisconnectRequested);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task IdleSweep_DoesNotLogHostCancellationEvenWithoutVarDiff(bool shutdown, bool disabled)
    {
        await using var fixture = new Fixture();
        using var logs = new LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${level}|${message}" };
        var logging = new NLog.Config.LoggingConfiguration();
        logging.AddRule(LogLevel.Error, LogLevel.Fatal, target);
        logs.Configuration = logging;
        fixture.Pool.SetLogger(logs.GetLogger("idle-shutdown"));
        using var cancel = new CancellationTokenSource();
        if(disabled)
            fixture.Connection.Context.VarDiff = null;
        if(shutdown)
            cancel.Cancel();
        else
        {
            fixture.Time.Timestamp = 5 * TimeSpan.TicksPerSecond;
            fixture.Pool.BeforePublication = () => throw new OperationCanceledException("independent timeout");
        }
        await fixture.Pool.UpdateIdleVarDiffAsync(fixture.Connection, cancel.Token);
        Assert.Equal(shutdown ? 0 : 1, target.Logs.Count);
        Assert.Equal(!shutdown, fixture.Connection.IsDisconnectRequested);
    }

    private sealed class BlockingTimeProvider : TimeProvider
    {
        internal long Timestamp;
        internal Action OnSample;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            OnSample?.Invoke();
            return Timestamp;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly IContainer container;
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly CancellationTokenSource stop = new();
        private readonly TcpClient client = new(AddressFamily.InterNetwork);
        private readonly Task dispatch;
        internal readonly BlockingTimeProvider Time = new();
        internal TestPool Pool { get; }
        internal StratumConnection Connection { get; }

        internal static readonly DateTime StartTime = DateTime.UnixEpoch.AddDays(20000);
        internal Task Completion => dispatch;

        internal Fixture(string family = null, bool deferred = false, IMasterClock poolClock = null,
            Func<CancellationToken, Task> onRequest = null)
        {
            var builder = new ContainerBuilder();
            builder.RegisterInstance(Substitute.For<IBlockRepository>());
            builder.RegisterInstance(Substitute.For<IShareRepository>());
            container = builder.Build();
            var clock = new MockMasterClock { CurrentTime = StartTime };
            var streams = new RecyclableMemoryStreamManager();
            Pool = new TestPool(container, poolClock ?? clock, streams, new NicehashService(Substitute.For<IHttpClientFactory>(), cache),
                family, deferred) { VarDiffTimeProvider = Time };
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = (IPEndPoint) listener.LocalEndpoint;
            var options = new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 5, VariancePercent = 1 };
            var port = new PoolEndpoint { Difficulty = 10, VarDiff = options };
            Pool.Configure(new PoolConfig { Id = "vardiff-race", EnableInternalStratum = true,
                Ports = new Dictionary<int, PoolEndpoint> { [endpoint.Port] = port },
                Template = new BitcoinTemplate { Symbol = "BTC" } }, new ClusterConfig());
            client.Connect(endpoint);
            var socket = listener.AcceptSocket();
            Connection = new StratumConnection(new NullLogger(LogManager.LogFactory), streams, clock, Guid.NewGuid().ToString("N"), false);
            Pool.Connect(Connection, endpoint);
            Connection.Context.IsAuthorized = true; // Established worker for assignment and idle passes.
            Pool.AddConnection(Connection);
            dispatch = Connection.DispatchAsync(socket, stop.Token, new StratumEndpoint(endpoint, port),
                (IPEndPoint) socket.RemoteEndPoint, null, (_, _, ct) => onRequest?.Invoke(ct) ?? Task.CompletedTask, Pool.Completed, Pool.Failed);
            Assert.Null(VarDiffManager.Update(Connection.Context, options, clock));
        }

        internal Task SendRequestAsync() => client.GetStream().WriteAsync("{\"id\":1,\"method\":\"mining.subscribe\",\"params\":[]}\n"u8.ToArray()).AsTask();
        internal void EndClientSend() => client.Client.Shutdown(SocketShutdown.Send);

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            client.Dispose();
            await dispatch.WaitAsync(Timeout);
            stop.Dispose();
            cache.Dispose();
            container.Dispose();
        }
    }

    private sealed class TestPool : PoolBase
    {
        private readonly string family;
        private readonly bool deferred;
        internal Func<Task> BeforePublication;
        internal Action AssignmentWaiting;
        internal Func<bool> AtCandidateSetup;
        internal Func<StratumConnection, Task> RequestHandler;
        internal StratumConnection OtherThan(StratumConnection established) => connections.Values.Single(c => c != established);
        protected override bool UsesCandidateDifficultyPolicy => AtCandidateSetup?.Invoke() ?? false;
        internal List<double> Notifications { get; } = new();

        internal TestPool(IComponentContext ctx, IMasterClock clock, RecyclableMemoryStreamManager streams,
            NicehashService nicehash, string family, bool deferred) : base(ctx, new JsonSerializerSettings(),
                Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
                clock, Substitute.For<IMessageBus>(), streams, nicehash)
        {
            this.family = family;
            this.deferred = deferred;
        }

        internal void SetLogger(ILogger value) => logger = value;
        internal NLog.Targets.MemoryTarget CaptureSweepLogs(LogFactory logs, LogLevel minimum = null)
        {
            var target = new NLog.Targets.MemoryTarget { Layout = "${level}|${message}" };
            var logging = new NLog.Config.LoggingConfiguration();
            logging.AddRule(minimum ?? LogLevel.Info, LogLevel.Fatal, target);
            logs.Configuration = logging;
            SetLogger(logs.GetLogger("miner-sweep"));
            return target;
        }
        internal void Connect(StratumConnection connection, IPEndPoint endpoint) => OnConnect(connection, endpoint);
        internal void AddConnection(StratumConnection connection) => RegisterConnection(connection);
        internal Action<StratumConnection> Completed => OnConnectionComplete;
        internal Action<StratumConnection, Exception> Failed => OnConnectionError;
        internal bool IsRegistered(StratumConnection connection) => connections.ContainsKey(connection.ConnectionId);
        internal IMessageBus Bus => messageBus;
        internal void SetBanManager(IBanManager value) => banManager = value;
        internal IConnectionFactory Database => cf;
        internal IShareRepository Shares => shareRepo;
        internal Action<StratumConnection> EnteringAssignment;
        internal Func<Task> AfterAcquisition;
        internal Task Revoke(StratumConnection connection) => SetWorkerUnauthorizedAsync(connection, default);
        internal Task Sweep(Func<StratumConnection, Task> operation) => ForEachMinerAsync((c, _) => operation(c));
        internal Task Sweep(Func<Task> operation, CancellationToken ct) => ForEachMinerAsync((_, _) => operation(), ct);
        internal Task Broadcast(Func<Task> operation) => ForEachMinerAssignmentAsync((_, _) => operation());
        internal Task Broadcast(Func<StratumConnection, Task> operation) => ForEachMinerAssignmentAsync((c, _) => operation(c));
        internal Task BroadcastGuarded(Func<Task> operation) => Miningcore.Util.ActionUtils.Guard(() => Broadcast(operation));
        internal Task Retarget(StratumConnection connection, bool idle, CancellationToken ct = default) =>
            UpdateVarDiffAsync(connection, idle, ct);
        internal Task AssignOperation(StratumConnection connection, Func<Task> operation) =>
            RunAssignmentAsync(connection, operation);
        internal Task AssignExplicit(StratumConnection connection, bool replace) => RunAssignmentAsync(connection, () =>
        {
            connection.Context.VarDiff = replace ? new VarDiffContext(new ManualTimeProvider())
                { Config = connection.Context.VarDiff.Config } : null;
            connection.Context.SetDifficulty(55);
            Notifications.Add(55);
            return Task.CompletedTask;
        });

        internal override async ValueTask<WorkerAssignmentLease> EnterAssignmentAsync(StratumConnection connection, CancellationToken ct, bool skipIfBusy = false)
        {
            EnteringAssignment?.Invoke(connection);
            var wait = base.EnterAssignmentAsync(connection, ct, skipIfBusy);
            if(!wait.IsCompleted)
                AssignmentWaiting?.Invoke();
            var lease = await wait;
            try
            {
                if(lease != null && AfterAcquisition != null)
                    await AfterAcquisition();
                return lease;
            }
            catch { lease?.Release(); throw; }
        }

        protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double newDiff, CancellationToken ct)
        {
            if(BeforePublication != null)
                await BeforePublication();
            await base.OnVarDiffUpdateAsync(connection, newDiff, ct);
            if(!deferred && connection.Context.ApplyPendingDifficulty())
                Notifications.Add(connection.Context.Difficulty);
        }

        protected override WorkerContextBase CreateWorkerContext() => family == null ? new WorkerContextBase() :
            (WorkerContextBase) Activator.CreateInstance(typeof(WorkerContextBase).Assembly.GetType(family));
        protected override Task SetupJobManager(CancellationToken ct) => Task.CompletedTask;
        protected override Task OnRequestAsync(StratumConnection connection, Timestamped<JsonRpcRequest> request,
            CancellationToken ct) => RequestHandler?.Invoke(connection) ?? Task.CompletedTask;
        public override double HashrateFromShares(double shares, double interval) => 0;
    }
}
