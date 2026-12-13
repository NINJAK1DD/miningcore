using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Blockchain.BitcoinBlake2b;
using Miningcore.Tests.Stratum;
using Miningcore.Tests.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin.MergedMining;

public partial class MergedMiningManagerReorgTests
{
    [Theory]
    [InlineData("vardiff")]
    [InlineData("template")]
    [InlineData("suggest")]
    public async Task PausedMergedPair_IssuesNoSubscribedOrRetargetedWorkUntilLedgerRecovers(string publisher)
    {
        var (parent,aux,cluster)=CreateConfig();
        aux.PaymentProcessing.PayoutScheme=PayoutScheme.PPS;
        parent.Extra["maxActiveJobs"]=1;
        parent.Template=new LoginTemplate { Symbol="LTC",Name="Litecoin",Family=CoinFamily.Bitcoin };
        var builder=new ContainerBuilder();
        builder.RegisterInstance(new JsonSerializerSettings());
        builder.RegisterInstance(new RecyclableMemoryStreamManager());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        using var services=builder.Build();
        var clock=new MockMasterClock { CurrentTime=DateTime.UtcNow };
        var timer=new ManualTimeProvider();
        var bus=new MessageBus();
        var recorder=Substitute.For<IBlockCandidateRecorder>();
        var ready=false;
        recorder.VerifyMergedIntakeAsync(Arg.Any<string>(),Arg.Any<string>(),true,false,Arg.Any<CancellationToken>()).Returns(_=>ready ?
            Task.CompletedTask : Task.FromException(new IOException("ledger unavailable")));
        var manager=new TestManager(services,clock,bus,new BitcoinExtraNonceProvider("wire",null),recorder){LedgerClock=timer};
        manager.Configure(parent,cluster);
        manager.Seed(CreateParentTemplate(),CreateAuxiliaryTemplate());
        Assert.False(await manager.MergedIntakeReadyAsync(default));
        await using var wire=new BitcoinBlake2bWireSession(services,clock,parent,manager,bus,merged:true,difficulty:8,
            varDiff:new VarDiffConfig { MinDiff=1,TargetTime=10,RetargetTime=30 });
        Assert.NotNull((await wire.RequestAsync("mining.subscribe","regular-miner"))["result"]);
        await wire.UpdateVarDiffAsync(16);
        // A later response is an ordered wire barrier: no timing-based negative read.
        await wire.SendRawAsync("{\"id\":99,\"method\":\"mining.extranonce.subscribe\",\"params\":[]}");
        Assert.Equal(99,(int)(await wire.ReadAsync())["id"]);
        Assert.Equal(0,wire.JobsCreated);
        ready=true;
        timer.AdvanceMonotonic(TimeSpan.FromSeconds(6));
        await wire.UpdateVarDiffAsync(16);
        Assert.Equal("mining.set_difficulty",(string)(await wire.ReadAsync())["method"]);
        var notification=await wire.ReadAsync();
        Assert.Equal("mining.notify",(string)notification["method"]);
        var worker=wire.Connection.ContextAs<MergedMiningBitcoinWorkerContext>();
        var job=worker.GetJob((string)notification["params"][0]);
        Assert.NotNull(job);
        Assert.Equal(worker.Difficulty,worker.ValidateShareDifficulty(worker.Difficulty,false,job));

        Assert.Equal(1,manager.maxActiveJobs);
        var bans=wire.EnableInvalidShareBanning();
        var between=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls=0;
        wire.BeforeMergedReadiness=async ()=>{
            if(++calls==2) { between.SetResult(); await resume.Task; }
        };
        worker.AuthorizeIdentity("ltc-finder","worker");
        if(publisher == "template")
            worker.EnqueueNewDifficulty(4);
        var retarget=publisher switch
        {
            "template" => wire.AnnounceJobAsync(manager.GetJobForStratum().GetJobParams(true)),
            "suggest" => wire.SendRawAsync("{\"id\":98,\"method\":\"mining.suggest_difficulty\",\"params\":[32]}"),
            _ => wire.UpdateVarDiffAsync(4)
        };
        try
        {
            await between.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if(publisher == "suggest")
                Assert.Equal(98,(int)(await wire.ReadAsync())["id"]);
            Assert.Equal("mining.set_difficulty",(string)(await wire.ReadAsync())["method"]);
            Assert.Same(job,worker.GetJob(job.JobId));
            ready=false;
            timer.AdvanceMonotonic(TimeSpan.FromSeconds(6));
        }
        finally { resume.TrySetResult(); }
        await retarget;
        await wire.AssertNoMoreMessagesAsync();
        Assert.Equal(0,worker.Stats.InvalidShares);
        bans.DidNotReceiveWithAnyArgs().Ban(default,default);
        Assert.Empty(worker.validJobs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedReloginBeforeSubscribe_RestoresFirstJobPolicy(bool negotiateMinimum)
    {
        static JObject Valid() => new() { ["result"] = new JObject { ["isvalid"] = true }, ["error"] = null };
        await using var parentRpc = new SequenceJsonRpcServer(Valid(), Valid(), Valid());
        await using var auxRpc = new SequenceJsonRpcServer(Valid(), SequenceJsonRpcServer.RpcError(-1, "unavailable"), Valid());
        var (parent, _, cluster) = CreateConfig(auxRpc.Port);
        parent.Daemons[0].Port = parentRpc.Port;
        parent.Template = new LoginTemplate { Symbol = "LTC", Name = "Litecoin", Family = CoinFamily.Bitcoin };
        var builder = new ContainerBuilder();
        builder.RegisterInstance(new JsonSerializerSettings());
        builder.RegisterInstance(new RecyclableMemoryStreamManager());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        using var container = builder.Build();
        var clock = new MockMasterClock { CurrentTime = DateTime.UtcNow };
        var bus = new MessageBus();
        var manager = new TestManager(container, clock, bus, new BitcoinExtraNonceProvider("login-test", null),
            Substitute.For<IBlockCandidateRecorder>());
        manager.Configure(parent, cluster);
        manager.Seed(CreateParentTemplate(), CreateAuxiliaryTemplate());
        await using var wire = new BitcoinBlake2bWireSession(container, clock, parent, manager, bus,
            merged: true, difficulty: 8, varDiff: new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 30 });
        var worker = wire.Connection.ContextAs<MergedMiningBitcoinWorkerContext>();
        var originalVarDiff = worker.VarDiff;
        Assert.NotNull(originalVarDiff);
        if(negotiateMinimum)
            Assert.True((await wire.RequestAsync("mining.configure", new[] { "minimum-difficulty" },
                new Dictionary<string, object> { ["minimum-difficulty.value"] = 8 }))["result"]["minimum-difficulty"].Value<bool>());
        Assert.True((await wire.RequestAsync("mining.authorize", "parent.first", "d=64;doge=old"))["result"].Value<bool>());
        Assert.Equal(64d, (await wire.ReadAsync())["params"][0].Value<double>());
        Assert.Null(worker.VarDiff);
        var denial = await wire.RequestAsync("mining.authorize", "parent.second", "doge=new");
        Assert.Equal("auxiliary payout-address validation is temporarily unavailable", denial["error"]["message"].Value<string>());
        Assert.False(worker.IsAuthorized);
        Assert.NotNull((await wire.RequestAsync("mining.subscribe", "regular-miner"))["result"]);
        var set = await wire.ReadAsync();
        Assert.Equal("mining.set_difficulty", (string)set["method"]);
        Assert.Equal(8d, set["params"][0].Value<double>());
        var jobNotice = await wire.ReadAsync();
        Assert.Equal("mining.notify", (string)jobNotice["method"]);
        var job = worker.GetJob(jobNotice["params"][0].Value<string>());
        Assert.NotNull(job);
        Assert.True((await wire.RequestAsync("mining.authorize", "parent.second", "doge=new"))["result"].Value<bool>());
        Assert.True((await wire.RequestAsync("mining.extranonce.subscribe"))["result"].Value<bool>());
        Assert.True(worker.IsAuthorized);
        Assert.Equal("second", worker.Worker);
        Assert.Equal("new", worker.AuxiliaryMiner);
        Assert.Same(originalVarDiff, worker.VarDiff);
        Assert.Equal(negotiateMinimum ? 8d : (double?)null, worker.NegotiatedMinimumDifficulty);
        Assert.Equal(8d, worker.Difficulty);
        worker.SetDifficulty(128);
        Assert.Equal(8d, worker.ValidateShareDifficulty(8, false, job));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    public async Task AuxiliaryValidationUnavailableDuringRelogin_AllowsRetryButExpiresAbandonedSocket(
        bool retry, int ignoredVarDiffInterval)
    {
        static JObject Valid() => new() { ["result"] = new JObject { ["isvalid"] = true }, ["error"] = null };
        await using var parentRpc = new SequenceJsonRpcServer(Valid(), Valid(), Valid());
        await using var auxiliaryRpc = new SequenceJsonRpcServer(Valid(),
            SequenceJsonRpcServer.RpcError(-1, "unavailable"), Valid());
        var (parent, _, cluster) = CreateConfig(auxiliaryRpc.Port);
        parent.Daemons[0].Port = parentRpc.Port;
        parent.Template = new LoginTemplate { Symbol = "LTC", Name = "Litecoin", Family = CoinFamily.Bitcoin };
        var builder = new ContainerBuilder();
        builder.RegisterInstance(new JsonSerializerSettings());
        builder.RegisterInstance(new RecyclableMemoryStreamManager());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        using var container = builder.Build();
        var clock = new MockMasterClock { CurrentTime = DateTime.UtcNow };
        var bus = new MessageBus();
        var manager = new TestManager(container, clock, bus, new BitcoinExtraNonceProvider("login-test", null),
            Substitute.For<IBlockCandidateRecorder>());
        manager.Configure(parent, cluster);
        manager.Seed(CreateParentTemplate(), CreateAuxiliaryTemplate());
        var sweepClock = new StaticSweepClock();
        var pool = new BitcoinBlake2bWireSession.MergedPool(container, clock, bus, container.Resolve<RecyclableMemoryStreamManager>())
            { VarDiffTimeProvider = sweepClock };
        var socket = StratumServer.CreateBoundSocket(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = new StratumEndpoint((IPEndPoint) socket.LocalEndPoint, new PoolEndpoint { Difficulty = 1 });
        using var listener = new StratumListenerReservation(parent.Id, endpoint, socket);
        parent.Ports = new Dictionary<int, PoolEndpoint> { [endpoint.IPEndPoint.Port] = endpoint.PoolEndpoint };
        parent.ClientConnectionTimeout = 60;
        parent.VardiffIdleSweepInterval = ignoredVarDiffInterval;
        parent.ConnectionAdmission = new StratumAdmissionConfig { MaxConcurrentConnections = 1, MaxConcurrentConnectionsPerAddress = 1 };
        pool.Configure(parent, cluster);
        pool.SetManager(manager);
        pool.SetLogger(new NLog.NullLogger(NLog.LogManager.LogFactory));
        listener.Activate();
        using var stop = new CancellationTokenSource();
        var lifetime = pool.RunStratum(stop.Token, new[] { listener });
        var timeout = StratumAdmissionTests.Timeout;
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(endpoint.IPEndPoint).WaitAsync(timeout);
            using var reader = new StreamReader(client.GetStream());
            async Task<JObject> Read() => JObject.Parse(await reader.ReadLineAsync().WaitAsync(timeout));
            var id = 0;
            async Task<JObject> Request(string method, params string[] parameters)
            {
                await StratumAdmissionTests.Send(client, JsonConvert.SerializeObject(new { id = ++id, method, @params = parameters }));
                var response = await Read();
                Assert.Equal(id, response["id"].Value<int>());
                return response;
            }

            Assert.NotNull((await Request("mining.subscribe", "merged-worker"))["result"]);
            Assert.Equal("mining.set_difficulty", (await Read())["method"].Value<string>());
            var issued = await Read();
            Assert.Equal("mining.notify", issued["method"].Value<string>());
            Assert.True((await Request("mining.authorize", "parent.worker", "doge=old"))["result"].Value<bool>());
            Assert.True((await Request("mining.extranonce.subscribe"))["result"].Value<bool>());
            var worker = pool.OnlyWorker;
            Assert.True(worker.IsAuthorized);
            Assert.Equal("old", worker.AuxiliaryMiner);
            var error = (await Request("mining.authorize", "parent.worker", "doge=new"))["error"];
            Assert.Equal((int) StratumError.Other, error["code"].Value<int>());
            Assert.Equal("auxiliary payout-address validation is temporarily unavailable", error["message"].Value<string>());
            Assert.False(worker.IsAuthorized);
            var denial = await Request("mining.submit", "parent.worker", issued["params"][0].Value<string>(), "00", "00000000", "00000000");
            Assert.Equal((int) StratumError.UnauthorizedWorker, denial["error"]["code"].Value<int>());
            Assert.Equal(1, pool.ConnectionAdmission.Snapshot.Active);

            if(retry)
            {
                clock.CurrentTime = worker.LastActivity.AddSeconds(parent.ClientConnectionTimeout);
                await pool.Announce(manager.Current.GetJobParams(true)).WaitAsync(timeout);
                await pool.RunIdleVarDiffPassAsync(stop.Token).WaitAsync(timeout);
                Assert.True((await Request("mining.extranonce.subscribe"))["result"].Value<bool>());
                Assert.Equal(1, pool.JobsCreated);
                Assert.True((await Request("mining.authorize", "parent.worker", "doge=new"))["result"].Value<bool>());
                Assert.True((await Request("mining.extranonce.subscribe"))["result"].Value<bool>());
                Assert.True(worker.IsAuthorized);
                Assert.Equal("new", worker.AuxiliaryMiner);
            }
            else
            {
                // No new template, explicit sweep, or client traffic. Only the scheduled static-port tick can evict it.
                clock.CurrentTime = worker.LastActivity.AddSeconds(parent.ClientConnectionTimeout + 1);
                sweepClock.Tick();
                await StratumAdmissionTests.Closed(client);
                await StratumAdmissionTests.Until(() => pool.TrackedConnectionTaskCount == 0 && pool.ConnectionAdmission.Snapshot.Active == 0);
                Assert.Equal(1, pool.JobsCreated);
                using var replacement = new TcpClient(AddressFamily.InterNetwork);
                await replacement.ConnectAsync(endpoint.IPEndPoint).WaitAsync(timeout);
                using var nextReader = new StreamReader(replacement.GetStream());
                await StratumAdmissionTests.Send(replacement, "{\"id\":1,\"method\":\"mining.extranonce.subscribe\",\"params\":[]}");
                Assert.True(JObject.Parse(await nextReader.ReadLineAsync().WaitAsync(timeout))["result"].Value<bool>());
                Assert.Equal(1, pool.ConnectionAdmission.Snapshot.Active);
            }
        }
        finally
        {
            stop.Cancel();
            await lifetime.WaitAsync(timeout);
        }
    }

    private sealed class StaticSweepClock : TimeProvider
    {
        private ITimer timer;
        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(30), dueTime);
            Assert.Equal(dueTime, period);
            return timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Tick() => Assert.True(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
    }

    // The manager fixture supplies prepared jobs; the subscribe lookup needs
    // only the algorithm name, not a native Litecoin hashing backend.
    private sealed class LoginTemplate : BitcoinTemplate
    {
        public override string GetAlgorithmName() => "Scrypt";
    }
}
