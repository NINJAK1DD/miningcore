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
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Miningcore.Time;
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

    [Theory]
    [InlineData("Handshake")]
    [InlineData("Nexa")]
    [InlineData("Progpow")]
    [InlineData("Satoshicash")]
    public Task AuthorizeFirstWaitsForSubscriptionThenPublishesSelectedCeilings(string family) =>
        CheckFamily(family, varDiff: true, authorizeFirst: true);

    [Fact]
    public Task ProgpowSubscriptionLookupFailureClosesAfterAckWithOriginalError() =>
        Check<ProgpowPool, ProgpowJobManager, ProgpowJob, ProgpowWorkerContext>("ravencoin",
            varDiff: true, authorizeFirst: true, failLookup: true);

    private Task CheckFamily(string family, bool varDiff, bool authorizeFirst = false) => family switch
    {
        "Handshake" => Check<HandshakePool, HandshakeJobManager, HandshakeJob, HandshakeWorkerContext>("handshake", varDiff, authorizeFirst),
        "Nexa" => Check<NexaPool, NexaJobManager, NexaJob, NexaWorkerContext>("nexa", varDiff, authorizeFirst),
        "Progpow" => Check<ProgpowPool, ProgpowJobManager, ProgpowJob, ProgpowWorkerContext>("ravencoin", varDiff, authorizeFirst),
        "Satoshicash" => Check<SatoshicashPool, SatoshicashJobManager, SatoshicashJob, SatoshicashWorkerContext>("satoshicash", varDiff, authorizeFirst),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DeviceSuggestionWarnsAgainstIssuedTemplateWithoutWeakeningIt(bool nexa) => nexa
        ? Check<NexaPool, NexaJobManager, NexaJob, NexaWorkerContext>("nexa", true, false, suggest: true)
        : Check<SatoshicashPool, SatoshicashJobManager, SatoshicashJob, SatoshicashWorkerContext>("satoshicash", true, false, suggest: true);

    private async Task Check<TPool, TManager, TJob, TWorker>(string coin, bool varDiff, bool authorizeFirst, bool failLookup = false, bool suggest = false)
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
        var sourceA = InstallTemplate("A", 1024);
        var poolType = authorizeFirst && typeof(TPool) == typeof(ProgpowPool) ? typeof(PausedProgpowPool) : typeof(TPool);
        var pool = (TPool) Activator.CreateInstance(poolType, scope, jsonSerializerSettings,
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
        Assert.NotNull(worker.BeforeApplyPendingDifficulty);
        Assert.NotNull(worker.AfterApplyPendingDifficulty);
        typeof(StratumServer).GetMethod("RegisterConnection", flags).Invoke(pool, new object[] { connection });

        if(authorizeFirst)
        {
            await Authorize();
            var sourceB = InstallTemplate("B", 8, liveAfterSelection: sourceA);
            manager.ClearReceivedCalls();
            await Broadcast(sourceB);
            await IdleUpdate();
            manager.DidNotReceive().GetJobForStratum();
            Assert.False(worker.IsSubscribed);
            Assert.Equal(32d, worker.Difficulty);
            Assert.False(connection.TryReceiveQueuedMessage(out _));

            string announcedNonce;
            var subscribe = Request(BitcoinStratumMethods.Subscribe, "test-miner");
            if(pool is PausedProgpowPool paused)
            {
                try
                {
                    await paused.AfterReply.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    announcedNonce = ReadAnnouncedNonce();
                    Assert.False(worker.IsSubscribed);
                    Assert.True(worker.AssignmentGate.Wait(0), "NiceHash lookup retained the assignment gate");
                    worker.AssignmentGate.Release();
                    await Broadcast(sourceB).WaitAsync(TimeSpan.FromSeconds(5));
                    await IdleUpdate().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Empty(connection.ContextAs<ProgpowWorkerContext>().validJobs);
                    Assert.Equal(32d, worker.Difficulty);
                    manager.DidNotReceive().GetJobForStratum();
                    Assert.False(connection.TryReceiveQueuedMessage(out _));

                    if(failLookup)
                    {
                        var sequence = connection.ResponseSequence;
                        var failure = new StratumException(StratumError.Other, "subscription setup failed");
                        paused.Resume.SetException(failure);
                        var observed = await Assert.ThrowsAsync<StratumException>(() => subscribe.WaitAsync(TimeSpan.FromSeconds(5)));
                        Assert.Same(failure, observed);
                        Assert.False(worker.IsSubscribed);
                        Assert.True(connection.IsDisconnectRequested);
                        Assert.Equal(sequence, connection.ResponseSequence);
                        Assert.False(connection.TryReceiveQueuedMessage(out _));
                        manager.DidNotReceive().GetJobForStratum();
                        return;
                    }
                }
                finally { paused.Resume.TrySetResult(); }
            }
            else
            {
                await subscribe;
                announcedNonce = ReadAnnouncedNonce();
            }
            await subscribe;
            manager.Received(1).GetJobForStratum();
            Assert.True(worker.IsSubscribed);
            var boundB = CandidateShareCredit.Limit(sourceB);
            CheckTarget(boundB); // Mandatory first announcement even without a queued retarget.
            var firstWork = ReadJob();
            CheckIssued(sourceB, firstWork, boundB, announcedNonce);
            Assert.False(connection.TryReceiveQueuedMessage(out _));

            var sourceC = InstallTemplate("C", 4, liveAfterSelection: sourceA);
            manager.ClearReceivedCalls();
            await Broadcast(sourceC);
            manager.Received(1).GetJobForStratum();
            var boundC = CandidateShareCredit.Limit(sourceC);
            CheckTarget(boundC);
            CheckIssued(sourceC, ReadJob(), boundC, announcedNonce);
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            Assert.False(connection.IsDisconnectRequested);
            return;
        }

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

        if(suggest)
        {
            await Authorize();
            var selected = InstallTemplate("D", 8);
            // Policy read from the manager would see the easy-to-meet ceiling of A.
            Set(manager, "currentJob", sourceA);
            Set(connection, "LocalEndpoint", endpoint);
            manager.ClearReceivedCalls();
            await Dispatch(new JsonRpcRequest(BitcoinStratumMethods.SuggestDifficulty, new object[] { 64 }, 2));
            Assert.True(connection.TryReceiveQueuedMessage(out var ack));
            Assert.True(Assert.IsType<bool>(Assert.IsType<JsonRpcResponse<object>>(ack).Result));
            CheckTarget(64);
            var suggestedJob = ReadJob();
            if(worker is SatoshicashWorkerContext)
                Assert.True(Assert.IsType<bool>(suggestedJob[^1])); // First assignment for D's new parent.
            CheckIssued(selected, suggestedJob, 64, null);
            manager.Received(1).GetJobForStratum();
            bus.Received(1).SendMessage(Arg.Is<TelemetryEvent>(e => e.Category == TelemetryCategory.DifficultyAssignment &&
                e.Info == "assignment-above-network"), Arg.Any<string>());
            Assert.False(connection.TryReceiveQueuedMessage(out _));
            return;
        }

        if(varDiff)
            worker.EnqueueNewDifficulty(64);
        var template = InstallTemplate("B", 8, liveAfterSelection: sourceA);
        await Broadcast(template);
        Assert.False(connection.TryReceiveQueuedMessage(out _));
        Assert.Equal(32d, worker.Difficulty);
        Assert.Equal(varDiff, worker.HasPendingDifficulty);
        manager.ClearReceivedCalls();
        await Authorize();
        manager.Received(1).GetJobForStratum();
        var bound = CandidateShareCredit.Limit(template);
        if(varDiff)
        {
            Assert.InRange(bound, 7.99, 8.01);
            Assert.False(worker.HasPendingDifficulty);
            Assert.Equal(bound, worker.Difficulty);
            CheckTarget(bound);
        }
        var replacement = ReadJob();
        Assert.NotEqual(first[0], replacement[0]);
        if(worker is ProgpowWorkerContext pp)
        {
            Assert.Equal("B", pp.GetJob((string) replacement[0]).Job.JobId);
            Assert.True((bool) replacement[4]);
            if(varDiff)
                WireTargetTests.AssertTarget(RavencoinConstants.Diff1B, bound, Assert.IsType<string>(replacement[3]));
        }
        else
            Assert.Equal("B", replacement[0]);
        if(worker is SatoshicashWorkerContext)
            Assert.False(Assert.IsType<bool>(replacement[^1])); // Different source ID, same parent as A.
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

        Task Broadcast(TJob job)
        {
            var notice = job is ProgpowJob progpow ? progpow.GetJobParams(true) : new object[] { "template", true };
            return (Task) typeof(TPool).GetMethod("OnNewJobAsync", flags).Invoke(pool, new[] { notice });
        }

        Task IdleUpdate() => (Task) typeof(PoolBase).GetMethod("UpdateVarDiffAsync", flags)
            .Invoke(pool, new object[] { connection, true, CancellationToken.None });

        void CheckTarget(double expected)
        {
            Assert.Equal(expected, worker.Difficulty);
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var target = Assert.IsType<JsonRpcRequest<object[]>>(message);
            var value = Assert.Single(Assert.IsType<object[]>(target.Params));
            if(worker is ProgpowWorkerContext)
            {
                Assert.Equal(ProgpowStratumMethods.SetDifficulty, target.Method);
                WireTargetTests.AssertTarget(RavencoinConstants.Diff1B, expected, Assert.IsType<string>(value));
            }
            else
            {
                Assert.Equal(BitcoinStratumMethods.SetDifficulty, target.Method);
                Assert.Equal(expected, Assert.IsType<double>(value));
            }
        }

        void CheckIssued(TJob source, object[] wire, double expected, string nonceOnWire)
        {
            var id = Assert.IsType<string>(wire[0]);
            object issued = worker switch
            {
                HandshakeWorkerContext h => h.GetJob(id),
                NexaWorkerContext n => n.GetJob(id),
                ProgpowWorkerContext p => p.GetJob(id).Job,
                SatoshicashWorkerContext s => s.GetJob(id),
                _ => throw new InvalidOperationException()
            };
            Assert.Same(source, issued); // First issuance of this template for this worker.
            if(worker is ProgpowWorkerContext pp && source is ProgpowJob templateJob)
            {
                Assert.Equal(nonceOnWire, pp.GetJob(id).ExtraNonce1);
                templateJob.PrepareWorkerJob(new ProgpowWorkerJob(id, nonceOnWire), out var expectedHeader);
                Assert.Equal(expectedHeader, wire[1]);
                WireTargetTests.AssertTarget(RavencoinConstants.Diff1B, expected, Assert.IsType<string>(wire[3]));
            }
            var receipt = worker.CaptureShareReceipt();
            worker.SetDifficulty(128);
            using(worker.UseShareReceipt(receipt))
                Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, issued));
        }

        string ReadAnnouncedNonce()
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var ack));
            return Assert.IsType<string>(Assert.IsType<JsonRpcResponse<object[]>>(ack).ResultAs<object[]>()[1]);
        }

        Task Request(string method, string arg) => Dispatch(new JsonRpcRequest(method, new[] { arg }, 1));

        Task Dispatch(JsonRpcRequest request) => (Task) typeof(TPool).GetMethod("OnRequestAsync", flags,
            null, new[] { typeof(StratumConnection), typeof(Timestamped<JsonRpcRequest>), typeof(CancellationToken) }, null)
            .Invoke(pool, new object[] { connection,
                new Timestamped<JsonRpcRequest>(request, clock.Now), CancellationToken.None });

        object[] ReadJob()
        {
            Assert.True(connection.TryReceiveQueuedMessage(out var message));
            var job = Assert.IsType<JsonRpcRequest<object>>(message);
            Assert.Equal(BitcoinStratumMethods.MiningNotify, job.Method);
            return Assert.IsType<object[]>(job.Params);
        }

        TJob InstallTemplate(string id, double ceiling, TJob liveAfterSelection = null)
        {
            var job = typeof(TJob) == typeof(ProgpowJob) ?
                (TJob) (object) JobNotificationSnapshotTests.CreateProgpowJob("progpow") : new TJob();
            Set(job, "JobId", id);
            if(job is SatoshicashJob)
                Set(job, "BlockTemplate", new Miningcore.Blockchain.Bitcoin.DaemonResponses.BlockTemplate
                {
                    Height = 101,
                    PreviousBlockhash = new string(id == "D" ? 'd' : 'a', 64),
                });
            if(job is not ProgpowJob)
                Set(job, "jobParams", new object[] { id, false });
            ConfigurePolicy(job, ceiling);
            Set(manager, "currentJob", job);
            manager.GetJobForStratum().Returns(_ =>
            {
                // A concurrent manager advance after selection must not supply this job's ceiling.
                if(liveAfterSelection != null)
                    Set(manager, "currentJob", liveAfterSelection);
                return job;
            });
            return job;
        }
    }

    private sealed class PausedProgpowPool(IComponentContext ctx, Newtonsoft.Json.JsonSerializerSettings settings,
        IConnectionFactory cf, IStatsRepository stats, IMapper mapper, IMasterClock clock, IMessageBus bus,
        RecyclableMemoryStreamManager streams, NicehashService nicehash)
        : ProgpowPool(ctx, settings, cf, stats, mapper, clock, bus, streams, nicehash)
    {
        internal readonly TaskCompletionSource AfterReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<double?> GetNicehashStaticMinDiff(WorkerContextBase context, string coinName,
            string algoName, CancellationToken ct)
        {
            AfterReply.TrySetResult();
            await Resume.Task.WaitAsync(ct);
            return null;
        }
    }
}
