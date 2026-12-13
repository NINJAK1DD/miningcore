using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reactive;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Dapper;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Blockchain.Beam.StratumResponses;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Native;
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

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamLoginReadinessTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string Prefix = "1234";

    [Fact]
    public async Task MissingApiKeyRevokesReloginWithOneNativeReply()
    {
        using var f=new Fixture();
        f.Pool.Validated.SetResult(true);
        await f.Login();
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess,f.Read<BeamLoginResponse>().Code);
        f.Read<BeamJobResponse>();
        await f.Pool.WireRequest(f.Connection,new JsonRpcRequest(BeamStratumMethods.Login,null,"retry-id"),default);
        Assert.False(f.Worker.IsAuthorized);
        var denied=f.Read<BeamLoginResponse>();
        Assert.Equal("retry-id",denied.Id);
        Assert.Equal(BeamConstants.BeamRpcLoginFailure,denied.Code);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
    }

    [Fact]
    public async Task SustainedDurabilityRefusalPausesOnlyThisBeamPool()
    {
        var time=new ManualTimeProvider();
        using var a=new Fixture(time:time);
        using var b=new Fixture(time:time);
        Assert.False(a.Pool.ObserveIntake(false));
        time.AdvanceMonotonic(TimeSpan.FromSeconds(29));
        Assert.False(a.Pool.ObserveIntake(true));
        Assert.False(a.Pool.ObserveIntake(false));
        time.AdvanceMonotonic(TimeSpan.FromSeconds(30));
        Assert.True(a.Pool.ObserveIntake(false));
        Assert.False(a.Pool.ObserveIntake(false)); // one alert for the outage
        Assert.False(await a.Pool.IntakeAvailableAsync(default));
        Assert.True(await b.Pool.IntakeAvailableAsync(default));
    }

    internal static async Task CheckPinnedRecoveryProbeAsync(IConnectionFactory database,Func<Task> restore)
    {
        var time=new ManualTimeProvider();
        using var f=new Fixture(time:time,database:database);
        Assert.False(f.Pool.ObserveIntake(false));
        time.AdvanceMonotonic(TimeSpan.FromSeconds(31));
        Assert.True(f.Pool.ObserveIntake(false));
        for(var i=0;i<3;i++)
        {
            time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            Assert.False(await f.Pool.IntakeAvailableAsync(default));
        }
        await restore();
        for(var i=0;i<3;i++)
        {
            time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            Assert.Equal(i==2,await f.Pool.IntakeAvailableAsync(default));
        }
    }

    internal static async Task CheckMissingPendingPrivilegeAsync(IConnectionFactory database,Func<Task> repair)
    {
        var time=new ManualTimeProvider();
        using var f=new Fixture(time:time,database:database);
        await f.Pool.CheckStartupIntakeAsync(default);
        for(var i=0;i<3;i++)
        {
            time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            Assert.False(await f.Pool.IntakeAvailableAsync(default));
        }
        await repair();
        for(var i=0;i<3;i++)
        {
            time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            Assert.False(await f.Pool.IntakeAvailableAsync(default));
        }
        Assert.Null(f.Pool.ApprovedIntakeOrigin);
        using var restarted=new Fixture(time:time,database:database);
        await restarted.Pool.CheckStartupIntakeAsync(default);
        Assert.NotNull(restarted.Pool.ApprovedIntakeOrigin);
    }

    internal static async Task CheckRecoveryProbeAsync(IConnectionFactory database)
    {
        var time=new ManualTimeProvider();
        using var con=await database.OpenConnectionAsync();
        using(var startup=new Fixture(time:time,database:database))
        {
            await con.ExecuteAsync("ALTER TABLE share_recovery_imports RENAME TO offline_probe_manifest");
            try
            {
                await startup.Pool.CheckStartupIntakeAsync(default);
                for(var i=0;i<3;i++)
                {
                    time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
                    Assert.False(await startup.Pool.IntakeAvailableAsync(default));
                }
                await startup.Login().WaitAsync(Timeout);
                Assert.Equal(BeamConstants.BeamRpcLoginFailure,startup.Read<BeamLoginResponse>().Code);
                Assert.False(startup.Worker.IsAuthorized);
                Assert.False(startup.Connection.TryReceiveQueuedMessage(out _));
            }
            finally { await con.ExecuteAsync("ALTER TABLE offline_probe_manifest RENAME TO share_recovery_imports"); }
        }
        using var f=new Fixture(time:time,database:database);
        await con.ExecuteAsync(@"INSERT INTO beam_receipt_gate(poolid) VALUES('beam-first-login') ON CONFLICT DO NOTHING;
            ALTER TABLE shares RENAME TO original_probe_shares;
            CREATE TABLE shares (LIKE original_probe_shares INCLUDING DEFAULTS) PARTITION BY LIST(poolid)");
        using(var missing=new Fixture(time:time,database:database))
        {
            await missing.Pool.CheckStartupIntakeAsync(default);
            Assert.Null(missing.Pool.ApprovedIntakeOrigin);
            Assert.False(await missing.Pool.IntakeAvailableAsync(default));
        }
        await con.ExecuteAsync("CREATE TABLE probe_partition PARTITION OF shares FOR VALUES IN ('beam-first-login')");
        await f.Pool.CheckStartupIntakeAsync(default);
        Assert.NotNull(f.Pool.ApprovedIntakeOrigin);
        Assert.True(f.Pool.ObserveIntake(false,true));
        for(var i=0;i<2;i++)
        {
            time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            Assert.False(await f.Pool.IntakeAvailableAsync(default));
        }
        time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
        Assert.True(await f.Pool.IntakeAvailableAsync(default));
        Assert.Equal(0,await con.ExecuteScalarAsync<int>("SELECT count(*) FROM shares"));
        Assert.Equal(0,await con.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_receipt_windows WHERE poolid='beam-first-login'"));
        f.Pool.Validated.SetResult(true);
        await f.Login().WaitAsync(Timeout);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess,f.Read<BeamLoginResponse>().Code);
        Assert.False(f.Pool.ObserveIntake(false));
        time.AdvanceMonotonic(TimeSpan.FromSeconds(30));
        Assert.True(f.Pool.ObserveIntake(false));
        for(var i=1;i<=6;i++)
        {
            time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
            Assert.Equal(i==6,await f.Pool.IntakeAvailableAsync(default));
        }
        await con.ExecuteAsync("DROP TABLE shares; ALTER TABLE original_probe_shares RENAME TO shares");
        Assert.False(f.Pool.ObserveIntake(false));
        time.AdvanceMonotonic(TimeSpan.FromSeconds(31));
        Assert.True(f.Pool.ObserveIntake(false));
        for(var i=0;i<3;i++)
        {
            time.AdvanceMonotonic(TimeSpan.FromMinutes(2));
            Assert.False(await f.Pool.IntakeAvailableAsync(default)); // writable, but not the approved ledger
        }
        f.Bus.Received(1).SendMessage(Arg.Is<Miningcore.Notifications.Messages.AdminNotification>(x =>
            x.Message.Contains("different ledger") && x.Importance==Miningcore.Notifications.Messages.AdminNotificationImportance.FinancialOrSecurity));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(null)]
    public Task CandidateUsesIssuingLoginAndWaitsForCorrelatedResult(int? code) => CheckCandidate(code);

    internal static async Task CheckCandidate(int? code, string physicalNonce = null, string physicalProof = null,
        IConnectionFactory database=null, Action<Share> publish=null, Func<bool,Task> manifestVisible=null)
    {
        var upstreamPrefix = physicalNonce?[..2] ?? "abc";
        var suffix = physicalNonce?.Substring(2, 4) ?? Prefix;
        using var f = new Fixture(suffix: suffix,database:database);
        if(database!=null)
        {
            await f.Pool.CheckStartupIntakeAsync(default);
            Assert.NotNull(f.Pool.ApprovedIntakeOrigin);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        f.Manager.BlockchainStats.NetworkType = "mainnet";
        var jobs = System.Threading.Channels.Channel.CreateUnbounded<object[]>();
        using var subscription = f.Manager.ObserveJobs(deadline.Token,
            new DaemonEndpointConfig { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port },
            new Miningcore.Blockchain.Beam.DaemonRequests.GetLoginRequest { ApiKey = "fixture" })
            .Subscribe(frame => jobs.Writer.TryWrite(frame));
        using var daemon = await listener.AcceptTcpClientAsync(deadline.Token);
        using var reader = new StreamReader(daemon.GetStream(), Encoding.UTF8, leaveOpen: true);
        Assert.Equal("login", (string)JObject.Parse(await reader.ReadLineAsync(deadline.Token))["method"]);
        Task Send(string line) => daemon.GetStream().WriteAsync(Encoding.UTF8.GetBytes(line), deadline.Token).AsTask();
        await Send("{\"id\":\"login\",\"method\":\"result\",\"code\":0,\"nonceprefix\":\"" + upstreamPrefix);
        await Send("\"}\n");
        string Work(string id, ulong height, char input) => JsonConvert.SerializeObject(new { method = "job", id,
            height, difficulty = 0, input = new string(input, 64) }) + "\n";
        foreach(var (height, pow) in new[] { (321320, 0), (321321, 1), (777776, 1), (777777, 2) })
        {
            await Send(Work(height == 777777 ? "42" : height.ToString(), (ulong)height, '0'));
            await jobs.Reader.ReadAsync(deadline.Token);
            Assert.Equal(pow, f.Manager.GetJobForStratum().BlockTemplate.PowType);
        }
        var job = f.Manager.GetJobForStratum();
        if(code == 1 && physicalProof == null)
        {
            // A stalled receipt never holds the socket. An independently durable
            // candidate can get a correlated reply while the first is still pending.
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = Substitute.For<IMessageBus>();
            waiting.When(b => b.SendMessage(Arg.Any<Share>())).Do(c => c.Arg<Share>().SetPersistenceAdmission(stalled.Task));
            var writable = true;
            var delayed = job.DaemonSession.SubmitLateAsync("stale", prefixForProbe(), "aa", Timeout,
                new object(), () => true, () => writable, waiting, new Share());
            var live = job.DaemonSession.SubmitCurrentAsync("fresh", prefixForProbe(), "bb", Timeout,
                new object(), () => true,f.Bus,new Share());
            var msg = JObject.Parse(await reader.ReadLineAsync(deadline.Token));
            Assert.Equal("fresh",(string)msg["id"]);
            await Send("{\"method\":\"result\",\"id\":\"fresh\",\"code\":1}\n");
            Assert.Equal(BeamDaemonSession.Outcome.Accepted,await live.WaitAsync(deadline.Token));
            writable = false;
            stalled.SetResult();
            Assert.Equal(BeamDaemonSession.Outcome.NotSent,await delayed.WaitAsync(deadline.Token));
            string prefixForProbe() => upstreamPrefix.PadRight(16,'0');
        }
        f.Pool.Validated.SetResult(true);
        await f.Login().WaitAsync(deadline.Token);
        var prefix = (physicalNonce == null ? "abc0" : upstreamPrefix) + suffix;
        Assert.Equal(prefix, f.Read<BeamLoginResponse>().Nonceprefix);
        var first = f.Read<BeamJobResponse>();
        Assert.Equal(prefix, first.Nonceprefix);
        var nonce = physicalNonce ?? (prefix + "fedcba98").ToUpperInvariant();
        var proof = physicalProof ?? new string('1', BeamConstants.SolutionSize);
        var share = new Share { BlockHeight = 777777, IsBlockCandidate = true, BlockHash = new string('a',64), Difficulty = 12 };
        var finds = 0;
        using var watch = f.Manager.OnFind(() => finds++);
        async Task Submit()
        {
            if(physicalProof == null) await f.Manager.SubmitCandidateAsync(job, share, nonce, proof);
            else
            {
                typeof(StratumConnection).GetProperty(nameof(StratumConnection.RemoteEndpoint))
                    .SetValue(f.Connection, new IPEndPoint(IPAddress.Loopback, 12345));
                var result = await f.Manager.SubmitShareAsync(f.Connection, first.Id, nonce, proof, deadline.Token,f.Pool.ApprovedIntakeOrigin);
                Assert.Equal(BeamConstants.BeamRpcShareAccepted, result.stratumError);
                share = result.share;
            }
        }
        if(physicalProof != null)
        {
            // Same current-job native proof, without replacing the worker assignment.
            var refuse = true;
            f.Bus.When(b => b.SendMessage(Arg.Is<Share>(s => s.BeamOriginReceipt && !s.BlockOnly))).Do(c => {
                if(publish!=null) publish(c.Arg<Share>());
                else c.Arg<Share>().SetPersistenceAdmission(refuse ? Task.FromException(new BeamAdmissionRefusedException()) : Task.CompletedTask);
            });
            if(manifestVisible!=null) await manifestVisible(false);
            await Assert.ThrowsAsync<BeamAdmissionRefusedException>(Submit);
            Assert.False(daemon.GetStream().DataAvailable);
            Assert.Equal(0,f.Worker.Stats.InvalidShares);
            refuse=false;
            if(manifestVisible!=null) await manifestVisible(true);
        }
        var submit = Submit();
        var wire = JObject.Parse(await reader.ReadLineAsync(deadline.Token));
        Assert.Equal("solution", (string)wire["method"]);
        Assert.Equal("42", (string)wire["id"]);
        Assert.Equal(upstreamPrefix + nonce[upstreamPrefix.Length..], (string)wire["nonce"]);
        Assert.Equal(proof, (string)wire["output"]);
        await Send("{\"id\":\"other-job\",\"method\":\"result\",\"code\":1}\n");
        Assert.Equal(BeamDaemonSession.Outcome.NotSent,
            await job.DaemonSession.SubmitAsync("42", nonce, proof, TimeSpan.FromMilliseconds(50)));
        var queued = code == 1 && physicalProof == null ?
            job.DaemonSession.SubmitAsync("43", nonce, proof, TimeSpan.FromSeconds(4)) : null;
        if(code.HasValue)
            await Send($"{{\"id\":\"42\",\"method\":\"result\",\"code\":{code.Value}}}\n");
        // No matching response: let the real submission deadline retire the socket.
        await submit.WaitAsync(deadline.Token);
        if(queued != null)
        {
            Assert.Equal("43", (string) JObject.Parse(await reader.ReadLineAsync(deadline.Token))["id"]);
            await Send("{\"id\":\"43\",\"method\":\"result\",\"code\":2}\n");
            Assert.Equal(BeamDaemonSession.Outcome.Rejected, await queued.WaitAsync(deadline.Token));
        }
        Assert.Equal(code is 1 or null, share.IsBlockCandidate);
        Assert.Equal(code == null ? BeamConstants.UncertainBlockType : null, share.BlockType);
        Assert.Equal(code == 1 ? 1 : 0, finds);
        Assert.Equal(physicalProof == null ? 12 : 1, share.Difficulty);
        Assert.Equal(code is 1 or null ? (proof + nonce).ToLowerInvariant() : null, share.BlockHash);
        Assert.Equal(code is 1 or null ? "777777" : null, share.TransactionConfirmationData);
        daemon.Dispose();
        using var replacement = await listener.AcceptTcpClientAsync(deadline.Token);
        Assert.Null(f.Manager.GetJobForStratum());
        Assert.True(f.Worker.IsAuthorized);
        var stale = await f.Manager.SubmitShareAsync(f.Connection, first.Id, nonce, proof, deadline.Token);
        Assert.Equal(BeamConstants.BeamRpcExpired, stale.stratumError);
        Assert.Equal(0, f.Worker.Stats.InvalidShares);
        var unsent = new Share { BlockHeight = 777777, IsBlockCandidate = true };
        await f.Manager.SubmitCandidateAsync(job, unsent, nonce, proof);
        Assert.False(unsent.IsBlockCandidate);
        Assert.Null(unsent.BlockType);
        f.Bus.DidNotReceiveWithAnyArgs().SendMessage(default(Miningcore.Notifications.Messages.AdminNotification));
        await f.Pool.Retarget(f.Connection);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
        await f.Login().WaitAsync(deadline.Token);
        Assert.Equal(BeamConstants.BeamRpcLoginFailure, f.Read<BeamLoginResponse>().Code);
        Assert.False(f.Worker.IsAuthorized);
        var newPrefix = code == 2 && physicalProof == null ? "DD" : upstreamPrefix;
        using var nextReader = new StreamReader(replacement.GetStream(), Encoding.UTF8, leaveOpen:true);
        Assert.Equal("login", (string)JObject.Parse(await nextReader.ReadLineAsync(deadline.Token))["method"]);
        await replacement.GetStream().WriteAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new {
            id = "login", method = "result", code = 0, nonceprefix = newPrefix
        }) + "\n" + (physicalProof == null ? Work("42", 777778, 'f') : Work("42", 777777, '0'))), deadline.Token);
        await jobs.Reader.ReadAsync(deadline.Token);
        await f.Login().WaitAsync(deadline.Token);
        var login = f.Read<BeamLoginResponse>();
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, login.Code);
        Assert.StartsWith(newPrefix, login.Nonceprefix);
        var next = f.Read<BeamJobResponse>();
        Assert.NotEqual(first.Id, next.Id);
        Assert.Same(job.BlockTemplate, f.Worker.GetJob(first.Id).BlockTemplate);
        Assert.Equal(new string(physicalProof == null ? 'f' : '0',64), f.Worker.GetJob(next.Id).BlockTemplate.Input);
        if(physicalProof != null)
        {
            var replay = await f.Manager.SubmitShareAsync(f.Connection, next.Id, nonce, proof, deadline.Token);
            Assert.Equal(BeamConstants.BeamRpcDuplicateShare, replay.stratumError);
            var foreign = nonce[..upstreamPrefix.Length] + (nonce[upstreamPrefix.Length] == '0' ? "1" : "0") + nonce[(upstreamPrefix.Length + 1)..];
            var crossWorker = await f.Manager.SubmitShareAsync(f.Connection, next.Id, foreign, proof, deadline.Token);
            Assert.Equal(BeamConstants.BeamRpcShareBadNonce, crossWorker.stratumError);
            Assert.Equal(code == 1 ? 1 : 0, finds);
        }
        Assert.False(f.Connection.IsDisconnectRequested);
    }

    internal static async Task ExerciseLateNegativeAsync(Share share,IMessageBus bus,bool send,Func<Task> beforeResult)
    {
        using var f=new Fixture();
        f.Bus.When(b=>b.SendMessage(Arg.Is<Share>(s=>s.BeamOriginReceipt && s.BlockOnly)))
            .Do(call=>bus.SendMessage(call.Arg<Share>()));
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var client=new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,limit.Token);
        using var peer=await listener.AcceptTcpClientAsync(limit.Token);
        using var lines=new StreamReader(peer.GetStream());
        using var session=new BeamDaemonSession(client);
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receive=session.RunAsync(new {method="login",id="login"},_=>ready.TrySetResult(),limit.Token);
        Assert.NotNull(await lines.ReadLineAsync(limit.Token));
        await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes("{\"method\":\"result\",\"id\":\"login\",\"code\":0}\n{\"method\":\"job\",\"id\":\"work\"}\n"),limit.Token);
        await ready.Task.WaitAsync(limit.Token);
        var job=f.Seed("work",(ulong)share.BlockHeight,session:session);
        var submit=f.Manager.SubmitCandidateAsync(job,share,new string('0',BeamConstants.NonceSize),
            new string('a',BeamConstants.SolutionSize),()=>true,()=>send);
        if(send)
        {
            Assert.NotNull(await lines.ReadLineAsync(limit.Token));
            await beforeResult();
            await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes("{\"method\":\"result\",\"id\":\"work\",\"code\":2}\n"),limit.Token);
        }
        Assert.Equal(send ? BeamDaemonSession.Outcome.Rejected : BeamDaemonSession.Outcome.NotSent,await submit.WaitAsync(limit.Token));
        peer.Close();
        await receive.WaitAsync(limit.Token);
    }

    [Theory]
    [InlineData("d=64", "miner")]
    [InlineData("x", "NiceHash/1.0")]
    public async Task LoginAdmissionUsesNativePasswordAndAgent(string password, string agent)
    {
        using var f = new Fixture();
        for(var i = 0; i < Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget.Capacity; i++)
            f.Worker.DifficultyRequests.TryAcquire();
        Task Request(string pass, string ua, string nestedPass, string nestedAgent) =>
            f.Pool.WireRequest(f.Connection, new JsonRpcRequest(BeamStratumMethods.Login,
                new JObject { ["pass"] = nestedPass, ["agent"] = nestedAgent }, "login-17")
                { Extra = new Dictionary<string, object> { ["api_key"] = "test-miner.rig", ["pass"] = pass, ["agent"] = ua } }, default);
        await Request(password, agent, "x", "ordinary").WaitAsync(Timeout);
        var refusal = JObject.FromObject(f.Read<BeamLoginResponse>());
        Assert.Equal("result", (string)refusal["method"]);
        Assert.Equal("login-17", (string)refusal["id"]);
        Assert.Equal(BeamConstants.BeamRpcLoginFailure, (short)refusal["code"]);
        Assert.Equal("Too many difficulty requests; retry later", (string)refusal["description"]);
        Assert.Null(refusal["error"]);
        Assert.False(f.Pool.Validating.Task.IsCompleted);
        Assert.Equal(0, f.Pool.ProviderLookups);
        Assert.False(f.Worker.IsAuthorized);
        Assert.Null(f.Worker.UserAgent);
        Assert.Equal(1d, f.Worker.Difficulty);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));

        f.Pool.Validated.SetResult(true);
        await Request("x", "ordinary", "d=64", "NiceHash/1.0").WaitAsync(Timeout);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        f.AssertJob("1", 1);
        Assert.Equal("ordinary", f.Worker.UserAgent);
        Assert.Equal(1d, f.Worker.Difficulty);
    }

    [Fact]
    public async Task UnknownWalletNetworkAndIncompleteWorkRecoverWithoutRestart()
    {
        using var f = new Fixture();
        f.Manager.Seed(null);
        f.Manager.WalletVersion = n => n == 1 ? null : new GetVersionResponse { Network = "mainnet" };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var jobs = System.Threading.Channels.Channel.CreateUnbounded<object[]>();
        using var sub = f.Manager.ObserveJobs(deadline.Token,
            new DaemonEndpointConfig { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port },
            new Miningcore.Blockchain.Beam.DaemonRequests.GetLoginRequest { ApiKey = "fixture" })
            .Subscribe(frame => jobs.Writer.TryWrite(frame));
        await f.Login().WaitAsync(deadline.Token);
        Assert.Equal(BeamConstants.BeamRpcLoginFailure, f.Read<BeamLoginResponse>().Code);
        Assert.False(f.Pool.Validating.Task.IsCompleted);
        Assert.Equal(0, f.Pool.ProviderLookups);
        for(var attempt = 0; attempt < 3; attempt++)
        {
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            using var reader = new StreamReader(peer.GetStream());
            Assert.Equal("login", (string) JObject.Parse(await reader.ReadLineAsync(deadline.Token))["method"]);
            var input = attempt == 1 ? null : new string('0',64);
            var frame = JsonConvert.SerializeObject(new { method = "job", id = "1", height = 777777, difficulty = 0, input });
            await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes("{\"method\":\"result\",\"id\":\"login\",\"code\":0}\n" + frame + "\n"), deadline.Token);
            if(attempt < 2)
            {
                Assert.Null(await reader.ReadLineAsync(deadline.Token));
                Assert.False(jobs.Reader.TryRead(out _));
                Assert.Null(f.Manager.GetJobForStratum());
            }
            else
            {
                await jobs.Reader.ReadAsync(deadline.Token);
                Assert.Equal(2, f.Manager.GetJobForStratum().BlockTemplate.PowType);
            }
        }
        Assert.Equal(2, f.Manager.VersionCalls);
        Assert.True(BeamJobManager.CanFastRetry(true, null, Timeout));
        Assert.False(BeamJobManager.CanFastRetry(false, null, Timeout));
        Assert.False(BeamJobManager.CanFastRetry(true, Timeout - TimeSpan.FromTicks(1), Timeout));
        Assert.True(BeamJobManager.CanFastRetry(true, Timeout, Timeout));
    }

    internal static async Task CheckSaturatedRetarget(JArray samples)
    {
        await CheckCapacityIsolation(samples);
        using var f = new Fixture(historyCapacity: 1, suffix:"0001");
        // Earlier cases exercise socket ordering only; the final case below
        // replaces this acknowledgment with the real recorder and commit barrier.
        f.Bus.When(bus => bus.SendMessage(Arg.Any<Share>())).Do(c => c.Arg<Share>().SetPersistenceAdmission(Task.CompletedTask));
        using var deadline = new CancellationTokenSource(Timeout);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        f.Manager.BlockchainStats.NetworkType = "mainnet";
        var jobs = System.Threading.Channels.Channel.CreateUnbounded<object[]>();
        using var sub = f.Manager.ObserveJobs(deadline.Token,
            new DaemonEndpointConfig { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port },
            new Miningcore.Blockchain.Beam.DaemonRequests.GetLoginRequest { ApiKey = "fixture" }).Subscribe(j => jobs.Writer.TryWrite(j));
        using var node = await listener.AcceptTcpClientAsync(deadline.Token);
        using var reader = new StreamReader(node.GetStream());
        Task Send(object msg) => node.GetStream().WriteAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(msg) + "\n"), deadline.Token).AsTask();
        async Task Work(string id, double target, ulong height = 777777, char input = '0')
        {
            await Send(new { method = "job", id, height, input = new string(input,64), difficulty = BeamUtils.PackedDifficulty(target) });
            await jobs.Reader.ReadAsync(deadline.Token);
        }
        Assert.Equal("login", (string)JObject.Parse(await reader.ReadLineAsync(deadline.Token))["method"]);
        await Send(new { method = "result", id = "login", code = 0, nonceprefix = "00" });
        await Work("first", 1e9);
        f.Pool.Validated.SetResult(true);
        await f.Login();
        Assert.Equal("000001", f.Read<BeamLoginResponse>().Nonceprefix);
        var ordinary = f.Read<BeamJobResponse>();
        typeof(StratumConnection).GetProperty(nameof(StratumConnection.RemoteEndpoint))
            .SetValue(f.Connection, new IPEndPoint(IPAddress.Loopback, 12345));
        Task<(Share share, short stratumError, StratumError rejection)> Submit(string id, int sample) =>
            f.Manager.SubmitShareAsync(f.Connection, id, samples[sample].Value<string>("nonce"),
                samples[sample].Value<string>("solution"), deadline.Token);
        var fill = await Submit(ordinary.Id, 0);
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, fill.stratumError);
        Assert.False(fill.share.IsBlockCandidate);
        Assert.Equal(BeamConstants.BeamRpcCapacityRejected, (await Submit(ordinary.Id,1)).stratumError);
        var wireRequest = new JsonRpcRequest(BeamStratumMethods.Submit, null, ordinary.Id)
        {
            Extra = new Dictionary<string, object> { ["nonce"] = samples[1].Value<string>("nonce"),
                ["output"] = samples[1].Value<string>("solution") }
        };
        await f.Pool.WireRequest(f.Connection, wireRequest, deadline.Token);
        var refused = f.Read<BeamSubmitResponse>();
        Assert.Equal(BeamConstants.BeamRpcCapacityRejected, refused.Code);
        Assert.Contains("job remains active", refused.Description);
        Assert.False(f.Worker.TrySampleCapacity(777777)); // the wire refusal sampled this height exactly once
        Assert.Equal(0, f.Worker.Stats.InvalidShares);
        Assert.Equal(0, f.Worker.Stats.ValidShares);
        await Work("issuing", 1);
        var template = f.Manager.GetJobForStratum();
        await f.Pool.Broadcast(template);
        var old = f.Read<BeamJobResponse>();
        var received = f.Worker.CaptureShareReceipt();
        f.Worker.SetDifficulty(32, DifficultyOrigin.Static);
        await f.Pool.Broadcast(template);
        var fresh = f.Read<BeamJobResponse>();
        Assert.NotEqual(old.Id, fresh.Id);
        Task<(Share share, short stratumError, StratumError rejection)> first;
        using(f.Worker.UseShareReceipt(received)) first = Submit(old.Id, 1);
        async Task AssertWire(int sample, string id = "issuing")
        {
            var msg = JObject.Parse(await reader.ReadLineAsync(deadline.Token));
            Assert.Equal(id, (string)msg["id"]);
            Assert.Equal(samples[sample].Value<string>("solution"), (string)msg["output"]);
        }
        await AssertWire(1);
        var second = Submit(fresh.Id, 2);
        Assert.False(second.IsCompleted);
        await Send(new { method = "result", id = "issuing", code = 1 });
        var accepted = await first.WaitAsync(deadline.Token);
        Assert.True(accepted.share.IsBlockCandidate);
        Assert.Equal(1d, accepted.share.Difficulty);
        await AssertWire(2);
        await Send(new { method = "result", id = "issuing", code = 2 });
        var rejected = await second.WaitAsync(deadline.Token);
        Assert.False(rejected.share.IsBlockCandidate);
        Assert.Equal(1d, rejected.share.Difficulty); // candidate cap remains in force
        foreach(var sample in new[] { 0, 1, 2 })
            Assert.Equal(BeamConstants.BeamRpcDuplicateShare, (await Submit(fresh.Id, sample)).stratumError);
        f.Manager.RetireStaleWork(template, 777777);
        Assert.Null(f.Manager.GetJobForStratum());
        Task Wire(string id, int sample, string output = null) => f.Pool.WireRequest(f.Connection,
            new JsonRpcRequest(BeamStratumMethods.Submit, null, id) { Extra = new Dictionary<string, object> {
                ["nonce"] = samples[sample].Value<string>("nonce"), ["output"] = output ?? samples[sample].Value<string>("solution")
            } }, deadline.Token);
        await Wire(ordinary.Id, 3, new string('0', BeamConstants.SolutionSize));
        Assert.Equal(BeamConstants.BeamRpcInvalidShare, f.Read<BeamSubmitResponse>().Code);
        Assert.Equal(1, f.Worker.Stats.InvalidShares);
        await Wire(ordinary.Id, 3);
        Assert.Equal(BeamConstants.BeamRpcExpired, f.Read<BeamSubmitResponse>().Code);
        Assert.Equal(1, f.Worker.Stats.InvalidShares);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(Share share, short stratumError, StratumError rejection)> Race(int i)
        {
            await start.Task;
            return await Submit(fresh.Id, i);
        }
        var race = new[]{ Race(3), Race(4) };
        start.SetResult();
        var outputs = new HashSet<string>();
        for(var i=0; i<2; i++)
        {
            var frame = JObject.Parse(await reader.ReadLineAsync(deadline.Token));
            Assert.True(outputs.Add((string)frame["output"]));
            await Send(new { method = "result", id = "issuing", code = i + 1 });
        }
        var outcomes = await Task.WhenAll(race);
        Assert.True(Assert.Single(outcomes, x => x.stratumError == BeamConstants.BeamRpcShareAccepted).share.IsBlockCandidate);
        Assert.Equal(0d, Assert.Single(outcomes, x => x.stratumError == BeamConstants.BeamRpcExpired).share.Difficulty);
        await Work("stage2", 1, 777778, '1'); // The remaining GPU vectors belong to this puzzle.
        var stage2 = f.Manager.GetJobForStratum();
        await f.Pool.Broadcast(stage2);
        var stage2Id = f.Read<BeamJobResponse>().Id;
        f.Manager.RetireStaleWork(stage2, 777778);
        var occupying = Submit(stage2Id, 6);
        await AssertWire(6, "stage2"); // The next verified candidate must wait behind this outstanding write.
        var queued = Submit(stage2Id, 7);
        Assert.False(queued.IsCompleted);
        await Work("advanced", 1, 777779);
        await Send(new { method = "result", id = "stage2", code = 1 });
        Assert.True((await occupying).share.IsBlockCandidate);
        Assert.Equal(BeamConstants.BeamRpcExpired, (await queued).stratumError);
        f.Manager.RetireStaleWork(f.Manager.GetJobForStratum(), 777777);
        await Work("rolled-back", 1, 777778, '1');
        var rollback = f.Manager.GetJobForStratum();
        await f.Pool.Broadcast(rollback);
        var replay = f.Read<BeamJobResponse>();
        f.Manager.RetireStaleWork(rollback, 777778);
        f.Manager.UseRelay(true);
        Assert.Equal(BeamConstants.BeamRpcExpired, (await Submit(replay.Id, 7)).stratumError);
        f.Manager.UseRelay(false); // relay refusal must not consume the proof or send it to the node
        using var stream = new System.Reactive.Subjects.Subject<Share>();
        f.Bus.Listen<Share>().Returns(stream);
        f.Bus.When(bus => bus.SendMessage(Arg.Any<Share>())).Do(call => stream.OnNext(call.Arg<Share>()));
        var db = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<System.Data.IDbConnection>();
        var tx = Substitute.For<System.Data.IDbTransaction>();
        db.OpenConnectionAsync().Returns(Task.FromResult(con));
        con.BeginTransaction(Arg.Any<System.Data.IsolationLevel>()).Returns(tx);
        var blocks = Substitute.For<IBlockRepository>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> FailLedgerWrite()
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(deadline.Token);
            throw new TimeoutException("Simulated ledger timeout after inbox commit");
        }
        blocks.InsertAsync(con, tx, Arg.Any<Miningcore.Persistence.Model.Block>(), Arg.Any<CancellationToken>())
            .Returns(_ => FailLedgerWrite());
        var dir = Directory.CreateTempSubdirectory("beam-recorder-");
        using var recorder = new ShareRecorder(db, AutoMapperFactory.CreateMapper(), new JsonSerializerSettings(),
            Substitute.For<IShareRepository>(), blocks, new ClusterConfig { Pools = Array.Empty<PoolConfig>(),
                ShareRecoveryFile = Path.Combine(dir.FullName,"shares.txt") }, f.Bus);
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capacity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flush = recorder.RecoveryJournalFlush;
        recorder.RecoveryJournalFlush = async output =>
        {
            flushing.TrySetResult();
            await allowFlush.Task.WaitAsync(deadline.Token);
            await flush(output);
        };
        await recorder.StartAsync(deadline.Token);
        try
        {
            tx.ClearReceivedCalls();
            db.OpenConnectionAsync().Returns(Task.FromException<System.Data.IDbConnection>(new TimeoutException("offline")));
            await Wire(replay.Id,7);
            Assert.Equal(BeamConstants.BeamRpcCapacityRejected,f.Read<BeamSubmitResponse>().Code);
            Assert.False(node.GetStream().DataAvailable);
            Assert.False(File.Exists(Path.Combine(dir.FullName,"shares.txt")));
            db.OpenConnectionAsync().Returns(Task.FromResult(con));
            blocks.FenceBeamShareBatchAsync(con,tx,Arg.Is<Miningcore.Persistence.Model.Block>(b=>b.PoolId=="held"))
                .Returns(capacity.Task);
            var held = Enumerable.Range(0,100).Select(_ => new Share { PoolId="held", BeamOriginReceipt=true }).ToArray();
            foreach(var s in held) f.Bus.SendMessage(s);
            Assert.All(held,s => Assert.False(s.PersistenceAdmission.IsCompleted));
            var unknown = Wire(replay.Id, 7);
            await entered.Task.WaitAsync(deadline.Token);
            Assert.False(unknown.IsCompleted);
            Assert.False(node.GetStream().DataAvailable);
            Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
            release.SetResult();
            var admission = f.Bus.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<Share>()
                .Last(s => s.BeamOriginReceipt && s.BlockOnly).PersistenceAdmission;
            await (await Task.WhenAny(flushing.Task,admission)).WaitAsync(deadline.Token);
            Assert.False(admission.IsCompleted);
            Assert.False(unknown.IsCompleted);
            Assert.False(node.GetStream().DataAvailable);
            allowFlush.SetResult();
            var pending = JObject.Parse(await reader.ReadLineAsync(deadline.Token));
            Assert.Equal("rolled-back", (string)pending["id"]); // never submitted on the old job
            Assert.Equal(samples[7].Value<string>("solution"), (string)pending["output"]);
            node.Close(); // node read the frame but gave no answer
            await unknown.WaitAsync(deadline.Token);
            // Reservation committed first; after the socket closed without a
            // reply a second transaction recorded the unknown-outcome release.
            await blocks.Received(1).RecordUnknownBeamOutcomeAsync(con,tx,Arg.Any<Miningcore.Persistence.Model.Block>(),Arg.Any<string>());
            tx.Received(2).Commit();
            tx.Received(1).Rollback();
            capacity.SetResult();
            await Task.WhenAll(held.Select(s => s.PersistenceAdmission)).WaitAsync(deadline.Token);
            Assert.True(File.Exists(Path.Combine(dir.FullName,"shares.txt")));
            var reply = f.Read<BeamSubmitResponse>();
            Assert.Equal(BeamConstants.BeamRpcExpired, reply.Code);
            Assert.Contains("do not resubmit", reply.Description);
            f.Bus.Received(1).SendMessage(Arg.Is<Share>(s => s.PersistenceAdmission.IsCompletedSuccessfully &&
                s.BlockHash == (string)pending["output"] + (string)pending["nonce"] && s.BlockOnly && s.IsBlockCandidate &&
                s.BlockType == BeamConstants.UncertainBlockType && s.TransactionConfirmationData == BeamDeferredCredit.Encode(1)));
            Assert.Equal(0, f.Worker.Stats.ValidShares);
            Assert.Equal(1, f.Worker.Stats.InvalidShares);

        }
        finally
        {
            release.TrySetResult();
            allowFlush.TrySetResult();
            capacity.TrySetResult();
            await recorder.StopAsync(CancellationToken.None);
            dir.Delete(true);
        }
        f.Manager.Dispose();
        Assert.Null(f.Manager.GetJobForStratum());
        Assert.Equal(BeamConstants.BeamRpcExpired, (await Submit(fresh.Id, 1)).stratumError);
    }

    private static async Task CheckCapacityIsolation(JArray samples)
    {
        // The native vectors have distinct eight-digit prefixes. Seed exactly the first
        // prefix's allowance, then exercise both peers against the same physical template.
        using var saturated = new Fixture(suffix: samples[0].Value<string>("nonce")[..8]);
        using var other = new Fixture(suffix: samples[1].Value<string>("nonce")[..8]);
        using var history = new BeamProofHistory(16);
        var source = saturated.Seed("capacity", 777777, BeamUtils.PackedDifficulty(1e9), history: history);
        other.Manager.Seed(source);
        var input = BeamProofHistory.Input(2, source.BlockTemplate.Input);
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, history.Check(history.Observe(777777, input), input, "prior",
            true, workerPrefix: samples[0].Value<string>("nonce")[..8]));
        async Task<BeamSubmitResponse> Request(Fixture f, int index)
        {
            f.Pool.Validated.SetResult(true);
            await f.Login();
            f.Read<BeamLoginResponse>();
            var job = f.Read<BeamJobResponse>();
            typeof(StratumConnection).GetProperty(nameof(StratumConnection.RemoteEndpoint))
                .SetValue(f.Connection, new IPEndPoint(IPAddress.Loopback, 12345));
            await f.Pool.WireRequest(f.Connection, new JsonRpcRequest(BeamStratumMethods.Submit, null, job.Id)
            {
                Extra = new Dictionary<string,object> { ["nonce"] = samples[index].Value<string>("nonce"),
                    ["output"] = samples[index].Value<string>("solution") }
            }, default);
            return f.Read<BeamSubmitResponse>();
        }
        Assert.Equal(BeamConstants.BeamRpcCapacityRejected, (await Request(saturated, 0)).Code);
        Assert.Equal(BeamConstants.BeamRpcShareAccepted, (await Request(other, 1)).Code);
        Assert.Equal(0, saturated.Worker.Stats.ValidShares);
        Assert.Equal(0, saturated.Worker.Stats.InvalidShares);
        Assert.Equal(1, other.Worker.Stats.ValidShares);

        // A proven pre-commit ledger refusal must release the real job's
        // proof reservation. Retrying the identical request is not a duplicate.
        using var retry = new Fixture(suffix: samples[1].Value<string>("nonce")[..8]);
        retry.Seed("ledger-retry", 777777, BeamUtils.PackedDifficulty(1e9));
        retry.Pool.Validated.SetResult(true);
        await retry.Login();
        retry.Read<BeamLoginResponse>();
        var issued = retry.Read<BeamJobResponse>();
        typeof(StratumConnection).GetProperty(nameof(StratumConnection.RemoteEndpoint))
            .SetValue(retry.Connection, new IPEndPoint(IPAddress.Loopback, 12345));
        using var stream = new System.Reactive.Subjects.Subject<Share>();
        retry.Bus.Listen<Share>().Returns(stream);
        retry.Bus.When(b => b.SendMessage(Arg.Any<Share>())).Do(c => stream.OnNext(c.Arg<Share>()));
        var factory = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<System.Data.IDbConnection>();
        var tx = Substitute.For<System.Data.IDbTransaction>();
        factory.OpenConnectionAsync().Returns(Task.FromResult(con));
        con.BeginTransaction(Arg.Any<System.Data.IsolationLevel>()).Returns(tx);
        var blocks = Substitute.For<IBlockRepository>();
        var shares = Substitute.For<IShareRepository>();
        var refuse = true;
        tx.When(t => t.Rollback()).Do(_ => throw new InvalidOperationException("connection already closed"));
        blocks.FenceBeamShareBatchAsync(con,tx,Arg.Any<Miningcore.Persistence.Model.Block>()).Returns(_ =>
            refuse ? Task.FromException(new Miningcore.Persistence.Postgres.Repositories.LedgerVerificationException("ledger changed")) : Task.CompletedTask);
        var dir = Directory.CreateTempSubdirectory("beam-admission-retry-");
        using var recorder = new ShareRecorder(factory, AutoMapperFactory.CreateMapper(), new JsonSerializerSettings(),
            shares, blocks, new ClusterConfig { Pools = [], ShareRecoveryFile = Path.Combine(dir.FullName,"shares.txt") }, retry.Bus);
        await recorder.StartAsync(default);
        try
        {
            async Task<short?> SendProof()
            {
                await retry.Pool.WireRequest(retry.Connection, new JsonRpcRequest(BeamStratumMethods.Submit, null, issued.Id)
                {
                    Extra = new Dictionary<string,object> { ["nonce"] = samples[1].Value<string>("nonce"),
                        ["output"] = samples[1].Value<string>("solution") }
                }, default);
                return retry.Read<BeamSubmitResponse>().Code;
            }
            Assert.Equal(BeamConstants.BeamRpcCapacityRejected, await SendProof());
            tx.Received(1).Rollback();
            refuse = false;
            Assert.Equal(BeamConstants.BeamRpcShareAccepted, await SendProof());
            Assert.Equal(1, retry.Worker.Stats.ValidShares);
            Assert.Equal(0, retry.Worker.Stats.InvalidShares);
            Assert.Single(shares.ReceivedCalls().Where(c=>c.GetMethodInfo().Name == nameof(IShareRepository.BatchInsertAsync)));
        }
        finally { await recorder.StopAsync(default); dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SilentPeerBeforeFirstWorkIsReplaced(bool acknowledgesLogin)
    {
        using var f = new Fixture();
        f.Manager.Seed(null);
        f.Manager.BlockchainStats.NetworkType = "mainnet";
        f.Manager.StartupTimeout = TimeSpan.FromSeconds(1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var ready = System.Threading.Channels.Channel.CreateUnbounded<object[]>();
        using var sub = f.Manager.ObserveJobs(deadline.Token,
            new DaemonEndpointConfig { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port },
            new Miningcore.Blockchain.Beam.DaemonRequests.GetLoginRequest { ApiKey = "fixture" }).Subscribe(j => ready.Writer.TryWrite(j));
        var ack = "{\"method\":\"result\",\"id\":\"login\",\"code\":0}\n";
        using var silent = await listener.AcceptTcpClientAsync(deadline.Token);
        using var reader = new StreamReader(silent.GetStream());
        Assert.NotNull(await reader.ReadLineAsync(deadline.Token));
        if(acknowledgesLogin) await silent.GetStream().WriteAsync(Encoding.UTF8.GetBytes(ack), deadline.Token);
        Assert.Null(await reader.ReadLineAsync(deadline.Token));
        Assert.Null(f.Manager.GetJobForStratum());
        using var healthy = await listener.AcceptTcpClientAsync(deadline.Token);
        var frame = JsonConvert.SerializeObject(new { method = "job", id = "healthy", height = 777777, input = new string('0',64), difficulty = 0 });
        await healthy.GetStream().WriteAsync(Encoding.UTF8.GetBytes(ack + frame + "\n"), deadline.Token);
        await ready.Reader.ReadAsync(deadline.Token);
        Assert.Equal("healthy", f.Manager.GetJobForStratum().BlockTemplate.JobId);
        var job = f.Manager.GetJobForStratum();
        f.Manager.RetireStaleWork(job, 777776);
        Assert.Same(job, f.Manager.GetJobForStratum());
        f.Manager.RetireStaleWork(job, 777777);
        Assert.Null(f.Manager.GetJobForStratum());
        Assert.False(job.DaemonSession.IsClosed);
        async Task Work(TcpClient peer, string id, int height) =>
            await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new {
                method = "job", id, height, input = new string('1',64), difficulty = 0 }) + "\n"), deadline.Token);
        // A healthy node need not reconnect just because the explorer got there first.
        await Work(healthy, "next", 777778);
        await ready.Reader.ReadAsync(deadline.Token);
        Assert.Same(job.DaemonSession, f.Manager.GetJobForStratum().DaemonSession);
        healthy.Close();
        using var replacement = await listener.AcceptTcpClientAsync(deadline.Token);
        await replacement.GetStream().WriteAsync(Encoding.UTF8.GetBytes(ack), deadline.Token);
        await Work(replacement, "obsolete", 777777);
        await Work(replacement, "usable", 777778);
        Assert.Equal(777778UL, (ulong)(await ready.Reader.ReadAsync(deadline.Token))[1]);
        Assert.Equal("usable", f.Manager.GetJobForStratum().BlockTemplate.JobId);
        f.Manager.RetireStaleWork(f.Manager.GetJobForStratum(), 777776);
        await Work(replacement, "rollback", 777777);
        Assert.Equal(777777UL, (ulong)(await ready.Reader.ReadAsync(deadline.Token))[1]);
    }

    internal static async Task CheckRetirementBoundary(string nonce, string solution, bool retarget = false, bool prefixChange = false)
    {
        var time = new ReceiptClock();
        using var f = new Fixture(suffix: nonce[..4], time: time, maxActiveJobs: 1);
        using var session = new BeamDaemonSession(new TcpClient(), time: time);
        var source = f.Seed(f.Manager.NextWorkerJobId("D"), 777777, retarget ? BeamUtils.PackedDifficulty(1e9) : 0, session);
        f.Pool.Validated.SetResult(true);
        await f.Login();
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        var issued = f.Read<BeamJobResponse>();
        var other = new BeamWorkerContext();
        other.Init(1, null, new MockMasterClock());
        var otherJob = source.ForWorker(other, nonce.StartsWith("0000") ? "0001" : "0000");
        Assert.Equal(BeamConstants.BeamRpcShareBadNonce, otherJob.ProcessShare(f.Connection, nonce, solution).stratumError);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var socket = await listener.AcceptSocketAsync();
        using var stop = new CancellationTokenSource(Timeout);
        using var reader = new StreamReader(client.GetStream());
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handledSolutions = 0;
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(prefixChange) f.Connection.OutputStreamOverride = wire => new HeldReply(wire, flushing, releaseFlush.Task);
        var dispatch = f.Connection.DispatchAsync(socket, stop.Token,
            new StratumEndpoint((IPEndPoint)listener.LocalEndpoint, new PoolEndpoint()), (IPEndPoint)socket.RemoteEndPoint, null,
            async (c, req, ct) =>
            {
                if(req.Method == "barrier") { blocked.TrySetResult(); await release.Task.WaitAsync(ct); }
                else { Interlocked.Increment(ref handledSolutions); await f.Pool.WireRequest(c, req, ct); handlerDone.TrySetResult(); }
            }, _ => { }, (_, _) => { });
        Task Send(object frame) => client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(frame) + "\n"), stop.Token).AsTask();
        var proof = new { method = "solution", id = issued.Id, nonce, output = solution };
        async Task<short> Reply() => (short)JObject.Parse(await reader.ReadLineAsync(stop.Token))["code"];
        try
        {
            await Send(new { method = "barrier", id = "gate" });
            await blocked.Task.WaitAsync(stop.Token);
            var received = time.NextSample();
            await Send(proof);
            await received.WaitAsync(stop.Token); // transport sampled the complete frame; dispatch still blocked
            time.Tick();
            if(retarget)
            {
                f.Worker.SetDifficulty(32);
                await f.Pool.Broadcast(source);
                var announced = JObject.Parse(await reader.ReadLineAsync(stop.Token));
                Assert.NotEqual(issued.Id, (string)announced["id"]);
                Assert.Null(f.Worker.GetJob(issued.Id));
                Assert.Single(f.Worker.validJobs);
            }
            else
            {
                session.Dispose();
                if(prefixChange)
                {
                    using var next = new BeamDaemonSession(new TcpClient(), time: time);
                    typeof(BeamDaemonSession).GetProperty(nameof(BeamDaemonSession.Login),
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .SetValue(next, new BeamLoginResponse { Nonceprefix = "ab" });
                    await f.Pool.Broadcast(f.Seed("replacement", 777778, session: next));
                    Assert.True(f.Connection.IsBufferedDisconnectPending);
                    Assert.False(f.Connection.IsDisconnectRequested);
                    await Send(proof); // beyond the frozen frame boundary
                }
            }
            f.MoveWallClock(TimeSpan.FromMinutes(-5));
            release.TrySetResult();
            if(prefixChange)
            {
                await Task.WhenAll(flushing.Task, handlerDone.Task).WaitAsync(stop.Token);
                Assert.False(dispatch.IsCompleted);
                releaseFlush.SetResult();
                Assert.Equal(BeamConstants.BeamRpcShareAccepted, await Reply());
                Assert.Null(await reader.ReadLineAsync(stop.Token));
                await dispatch.WaitAsync(stop.Token);
            }
            else
            {
                Assert.Equal(BeamConstants.BeamRpcShareAccepted, await Reply());
                await Send(proof);
                Assert.Equal(BeamConstants.BeamRpcExpired, await Reply()); // equal monotonic timestamp
                time.Tick();
                await Send(proof);
                Assert.Equal(BeamConstants.BeamRpcExpired, await Reply());
            }
        }
        finally { release.TrySetResult(); releaseFlush.TrySetResult(); stop.Cancel(); await dispatch.WaitAsync(Timeout); }
        Assert.Equal(1, f.Worker.Stats.ValidShares);
        Assert.Equal(0, f.Worker.Stats.InvalidShares);
        Assert.Equal(prefixChange ? 1 : 3, handledSolutions);
    }

    private sealed class HeldReply(Stream wire, TaskCompletionSource entering, Task release) : MemoryStream
    {
        public override async Task FlushAsync(CancellationToken ct)
        {
            entering.TrySetResult();
            await release.WaitAsync(ct);
            await wire.WriteAsync(ToArray(), ct);
            await wire.FlushAsync(ct);
        }
    }

    [Theory]
    [InlineData("flush", true)]
    [InlineData("deadline", true)]
    [InlineData("deadline", false)]
    [InlineData("fail-stop", true)]
    [InlineData("fail-stop", false)]
    public async Task PrefixChangeWithFinalHandlerPendingHonorsFullQueueAndCancellation(string outcome, bool drainReplies)
    {
        using var failStop = new CancellationTokenSource();
        using var f = new Fixture(failStop: failStop.Token);
        var connection = f.Connection;
        var timer = new Miningcore.Tests.Stratum.StratumDiagnosticTests.DrainClock();
        connection.PeerDrainTimeProvider = timer;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        using var limit = new CancellationTokenSource(Timeout);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
        using var socket = await listener.AcceptSocketAsync(limit.Token);
        using var reader = new StreamReader(client.GetStream());
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.OutputStreamOverride = wire => new HeldReply(wire, writing, releaseWriter.Task);
        Exception failure = null;
        var dispatch = connection.DispatchAsync(socket, limit.Token,
            new StratumEndpoint((IPEndPoint)listener.LocalEndpoint, new PoolEndpoint()), (IPEndPoint)socket.RemoteEndPoint, null,
            async (c, _, ct) =>
            {
                c.DisconnectAfterBufferedFrames();
                await c.RespondNativeAsync(new { id = 16 });
                full.SetResult();
                // The barrier can only be posted after this handler returns.
                await releaseHandler.Task.WaitAsync(ct);
            }, _ => { }, (_, ex) => failure = ex);
        try
        {
            await connection.RespondNativeAsync(new { id = 0 });
            await writing.Task.WaitAsync(limit.Token);
            for(var i=1; i<=15; i++)
                await connection.RespondNativeAsync(new { id = i });
            await client.GetStream().WriteAsync("{\"id\":16,\"method\":\"solution\"}\n"u8.ToArray(), limit.Token);
            await full.Task.WaitAsync(limit.Token);
            await Assert.ThrowsAsync<IOException>(() => connection.RespondNativeAsync(new { id = 17 }));
            if(drainReplies)
            {
                releaseWriter.SetResult();
                for(var i=0; i<=16; i++)
                {
                    var line = await reader.ReadLineAsync(limit.Token);
                    Assert.NotNull(line);
                    Assert.Equal(i, (int)JObject.Parse(line)["id"]);
                }
                Assert.False(dispatch.IsCompleted);
            }
            if(outcome == "flush")
            {
                releaseHandler.SetResult();
                Assert.Null(await reader.ReadLineAsync(limit.Token));
            }
            else if(outcome == "deadline")
                await timer.Expire();
            else
                failStop.Cancel();

            await dispatch.WaitAsync(limit.Token);
            Assert.False(limit.IsCancellationRequested);
            if(outcome == "deadline")
            {
                Assert.True(connection.IsDisconnectRequested);
                Assert.NotEqual(StratumConnectionCompletionReason.BufferedDrainCompleted, connection.CompletionReason);
            }
            else
            {
                Assert.Null(failure);
                Assert.Equal(outcome == "flush" ? StratumConnectionCompletionReason.BufferedDrainCompleted :
                    StratumConnectionCompletionReason.MiningFailStop, connection.CompletionReason);
            }
        }
        finally
        {
            releaseWriter.TrySetResult();
            releaseHandler.TrySetResult();
            limit.Cancel();
            await dispatch.WaitAsync(Timeout);
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 14)]
    [InlineData(true, 15)]
    [InlineData(true, 16)]
    [InlineData(false, 0)]
    [InlineData(false, 16)]
    public async Task PrefixChangeWithNoPendingFramesFlushesQueuedReplyOrAbortsAtDeadline(bool release, int depth)
    {
        using var f = new Fixture();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        using var limit = new CancellationTokenSource(Timeout);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
        using var socket = await listener.AcceptSocketAsync(limit.Token);
        using var reader = new StreamReader(client.GetStream());
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Connection.OutputStreamOverride = wire => new HeldReply(wire, flushing, gate.Task);
        if(!release) f.Connection.PeerDrainGrace = TimeSpan.FromMilliseconds(100);
        var dispatch = f.Connection.DispatchAsync(socket, limit.Token,
            new StratumEndpoint((IPEndPoint)listener.LocalEndpoint, new PoolEndpoint()), (IPEndPoint)socket.RemoteEndPoint, null,
            (_, _, _) => Task.CompletedTask, _ => { }, (_, _) => { });
        try
        {
            await f.Connection.RespondNativeAsync(new { id = 0 });
            await flushing.Task.WaitAsync(limit.Token);
            for(var i=1; i<=depth; i++)
                await f.Connection.RespondNativeAsync(new { id = i });
            if(depth == 16)
                await Assert.ThrowsAsync<IOException>(() => f.Connection.RespondNativeAsync(new { id = 17 }));
            f.Connection.DisconnectAfterBufferedFrames();
            await Assert.ThrowsAsync<StratumConnectionClosedException>(() => f.Connection.NotifyAsync(new { id = "late" }));
            if(release)
            {
                gate.SetResult();
                for(var i=0; i<=depth; i++)
                    Assert.Equal(i, (int)JObject.Parse(await reader.ReadLineAsync(limit.Token))["id"]);
                Assert.Null(await reader.ReadLineAsync(limit.Token));
            }
            await dispatch.WaitAsync(limit.Token);
            Assert.Equal(!release, f.Connection.IsDisconnectRequested);
            Assert.Equal(release, f.Connection.CompletionReason == StratumConnectionCompletionReason.BufferedDrainCompleted);
        }
        finally { gate.TrySetResult(); limit.Cancel(); await dispatch.WaitAsync(Timeout); }
    }

    [Fact]
    public async Task WalletOutageAllowsLoginRetryButInvalidAddressStillTriggersPolicy()
    {
        using var f = new Fixture();
        f.Pool.EnableLoginBans();
        f.Pool.Validated.SetResult(true);
        f.Pool.ValidatorOffline = true;
        await f.Login();
        Assert.Contains("retry", f.Read<BeamLoginResponse>().Description);
        Assert.False(f.Worker.IsAuthorized);
        Assert.False(f.Connection.IsDisconnectRequested);
        f.Pool.ValidatorOffline = false;
        await f.Login();
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        f.AssertJob("1", 1);
        await f.Login("invalid");
        Assert.Equal(BeamConstants.BeamRpcLoginFailure, f.Read<BeamLoginResponse>().Code);
        Assert.True(f.Connection.IsDisconnectRequested);
    }

    private sealed class ReceiptClock : TimeProvider
    {
        private long ticks;
        private TaskCompletionSource sample;
        internal Task NextSample()
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref sample, next);
            return next.Task;
        }
        internal void Tick() => Interlocked.Increment(ref ticks);
        public override long GetTimestamp()
        {
            var value = Volatile.Read(ref ticks);
            Interlocked.Exchange(ref sample, null)?.TrySetResult();
            return value;
        }
    }

    [Fact]
    public async Task FirstLogin_BroadcastAfterSnapshotQueuesNewTemplateBehindFirstJob()
    {
        using var f = new Fixture();
        using var pause = new SnapshotPause(f.Manager);
        var login = Task.Run(() => f.Login());
        await f.Pool.Validating.Task.WaitAsync(Timeout);
        Assert.False(f.Worker.IsAuthorized);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
        f.Pool.Validated.SetResult(true);
        try
        {
            await pause.Entered.Task.WaitAsync(Timeout);
            Assert.True(f.Worker.IsAuthorized);
            Assert.Equal(0, f.Worker.AssignmentGate.CurrentCount);
            Assert.Equal(Prefix, f.Worker.ExtraNonce1);
            var reply = f.Read<BeamLoginResponse>();
            Assert.Equal(BeamConstants.BeamRpcLoginSuccess, reply.Code);
            Assert.Equal(Prefix, reply.Nonceprefix);
            var newer = f.Seed("2", 2);
            var broadcast = f.Pool.BroadcastAndObserveWait(newer, out var waiting);
            Assert.Same(waiting, await Task.WhenAny(waiting, broadcast).WaitAsync(Timeout));
            Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
            pause.Release.Set();
            await Task.WhenAll(login, broadcast).WaitAsync(Timeout);
        }
        finally { pause.Release.Set(); }

        f.AssertJob("1", 1);
        f.AssertJob("2", 2);
        Assert.True(f.Worker.IsSubscribed);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
    }

    [Fact]
    public async Task LoginBoundsDifficultyAgainstTheTemplateItActuallyIssues()
    {
        using var f = new Fixture(varDiff: new VarDiffConfig { MinDiff = 1 });
        f.Pool.Validated.SetResult(true);
        f.Seed("2", 2, 0x05000000);
        f.Worker.EnqueueNewDifficulty(32);
        // The manager's current job is harder on either side of the snapshot.
        f.Manager.BeforeSnapshot = () => f.Seed("3", 3, 0x00800000); // chain difficulty 1.5
        f.Manager.AfterSnapshot = () => f.Seed("4", 4, 0x04000000);
        await f.Login().WaitAsync(Timeout);

        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        var wire = f.Read<BeamJobResponse>();
        Assert.Equal("3", wire.Id);
        Assert.Equal(0x00800000L, wire.Difficulty);
        var issued = f.Worker.GetJob(wire.Id);
        Assert.NotNull(issued);
        Assert.Equal(1.5, issued.Difficulty);
        var receipt = f.Worker.CaptureShareReceipt();
        f.Worker.SetDifficulty(32);
        using(f.Worker.UseShareReceipt(receipt))
            Assert.Equal(1.5, f.Worker.ValidateShareDifficulty(1.5, false, issued));
    }

    [Theory]
    [InlineData("d=1.50000001", 0x00800001L, 1.500000059604644775390625, true)]
    [InlineData("d=0.25", 0L, 1d, false)]
    public async Task LoginHintsLeaveWireAndIssuedCreditInAgreement(string hint, long word, double credit, bool applied)
    {
        using var f = new Fixture(varDiff: new VarDiffConfig { MinDiff = 1 });
        f.Pool.Validated.SetResult(true);
        await f.Login(password: hint).WaitAsync(Timeout);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        var wire = f.Read<BeamJobResponse>();
        Assert.Equal(word, wire.Difficulty);
        Assert.Equal(applied, f.Worker.VarDiff == null);
        Assert.Equal(credit, f.Worker.Difficulty);
        Assert.Equal(credit, f.Worker.ValidateShareDifficulty(credit, false, f.Worker.GetJob(wire.Id)));
        Assert.False(f.Connection.IsDisconnectRequested);
    }

    [Theory]
    [InlineData("d=1e70")]
    [InlineData("d=1e309")]
    [InlineData("d=NaN")]
    public async Task ImpossibleStaticMinimumDeclinesReloginWithoutSuccessJobOrSharePenalty(string hint)
    {
        using var f = new Fixture();
        f.Pool.Validated.SetResult(true);
        await f.Login().WaitAsync(Timeout);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        f.AssertJob("1", 1);
        var sequence = f.Connection.ResponseSequence;
        await f.Login(password: hint).WaitAsync(Timeout);
        var denial = f.Read<BeamLoginResponse>();
        Assert.Equal(BeamConstants.BeamRpcLoginFailure, denial.Code);
        Assert.Equal("Difficulty outside Beam protocol range", denial.Description);
        Assert.False(f.Worker.IsAuthorized);
        Assert.Equal(0, f.Worker.Stats.InvalidShares);
        Assert.Equal(sequence + 1, f.Connection.ResponseSequence);
        Assert.False(f.Connection.IsDisconnectRequested);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
    }

    [Fact]
    public void ConfigureRejectsUnsupportedEndpointAndUnusableVarDiffBounds()
    {
        using var f = new Fixture();
        foreach(var (seed, lower, upper) in new[]
        {
            (0.75, 1d, 2d), (double.PositiveInfinity, 1d, 2d), (1d, 0.5, 2d),
            (1d, 1d, 1e70), (1.5, 1.50000001, 1.50000002)
        })
        {
            var pc = new PoolConfig { Id = "beam-config", Template = new BeamCoinTemplate(),
                Ports = new() { [1234] = new PoolEndpoint { Difficulty = seed,
                    VarDiff = new VarDiffConfig { MinDiff = lower, MaxDiff = upper } } } };
            var failure = Assert.Throws<PoolStartupException>(() => f.Pool.Configure(pc, new ClusterConfig()));
            Assert.Equal(pc.Id, failure.PoolId);
        }
    }

    [Fact]
    public void VarDiffFloorDoesNotRepairAnInvalidStartingValue()
    {
        var worker = new BeamWorkerContext();
        foreach(var seed in new[] { double.NaN, double.PositiveInfinity, 0d, 0.75 })
            Assert.Throws<ArgumentOutOfRangeException>(() => worker.Init(seed,
                new VarDiffConfig { MinDiff = 2, MaxDiff = 4 }, new MockMasterClock()));
    }

    [Fact]
    public async Task StartingBelowVarDiffFloorBindsFirstJobToRaisedWireDifficulty()
    {
        using var f = new Fixture(varDiff: new VarDiffConfig { MinDiff = 2, MaxDiff = 4 }, difficulty: 1);
        f.Seed("floor", 2, 0x02000000); // Network difficulty 4.
        f.Pool.Validated.SetResult(true);
        await f.Login().WaitAsync(Timeout);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        var wire = f.Read<BeamJobResponse>();
        Assert.Equal(0x01000000L, wire.Difficulty);
        Assert.Equal(2d, f.Worker.Difficulty);
        var job = f.Worker.GetJob(wire.Id);
        Assert.Equal(4d, job.Difficulty); // The template's network difficulty is not the worker's retained credit.
        var receipt = f.Worker.CaptureShareReceipt();
        f.Worker.SetDifficulty(4);
        using(f.Worker.UseShareReceipt(receipt))
            Assert.Equal(2d, f.Worker.ValidateShareDifficulty(2, false, job));
    }

    [Fact]
    public async Task FractionalVarDiffMinimumRemainsAFloorOnTheFirstJob()
    {
        using var f = new Fixture(varDiff: new VarDiffConfig { MinDiff = 1.50000001, MaxDiff = 2 }, difficulty: 1.50000001);
        f.Pool.Validated.SetResult(true);
        await f.Login().WaitAsync(Timeout);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        var wire = f.Read<BeamJobResponse>();
        Assert.Equal(0x00800001L, wire.Difficulty);
        Assert.Equal(1.500000059604644775390625, f.Worker.Difficulty);
    }

    [Fact]
    public async Task FailedRelogin_DrainsActiveBroadcastAndSuppressesWaitingBroadcast()
    {
        using var f = new Fixture();
        f.Pool.Validated.SetResult(true);
        await f.Login().WaitAsync(Timeout);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        f.AssertJob("1", 1);

        using var pause = new SnapshotPause(f.Manager);
        var active = f.Pool.Broadcast(f.Seed("2", 2));
        try
        {
            await pause.Entered.Task.WaitAsync(Timeout);
            var waiting = f.Pool.BroadcastAndObserveWait(f.Seed("3", 3), out var atGate);
            Assert.Same(atGate, await Task.WhenAny(atGate, waiting).WaitAsync(Timeout));
            var rejected = f.Login("rejected.rig");
            Assert.False(f.Worker.IsAuthorized);
            Assert.False(rejected.IsCompleted);
            Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
            pause.Release.Set();
            await Task.WhenAll(active, waiting, rejected).WaitAsync(Timeout);
        }
        finally { pause.Release.Set(); }

        f.AssertJob("2", 2);
        Assert.Equal(BeamConstants.BeamRpcLoginFailure, f.Read<BeamLoginResponse>().Code);
        Assert.Null(f.Worker.GetJob("3"));
        Assert.False(f.Worker.IsAuthorized);
        Assert.Equal("test-miner", f.Worker.Miner);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
        Assert.False(f.Connection.IsDisconnectRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tcp_SolutionDenialsAreNativeAndCountOnce_ConnectionWorksUntilBanThreshold(bool faultAfterFinalReply)
    {
        using var logs = new LogFactory();
        var target = new NLog.Targets.MemoryTarget { Layout = "${level}|${message}" };
        var config = new NLog.Config.LoggingConfiguration();
        config.AddRule(LogLevel.Info, LogLevel.Fatal, target);
        logs.Configuration = config;
        using var f = new Fixture(log: logs.GetLogger("beam-denials"), difficulty: 1.5);
        var bans = Substitute.For<IBanManager>();
        var banFault = new StratumException(StratumError.Other, "fixture: ban bookkeeping failed");
        if(faultAfterFinalReply)
            bans.When(x => x.Ban(IPAddress.Loopback, TimeSpan.FromSeconds(30))).Do(_ => throw banFault);
        f.Pool.EnableShareBans(bans, threshold: 7);
        f.Pool.Validated.SetResult(true);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new StratumEndpoint((IPEndPoint) listener.LocalEndpoint, new PoolEndpoint());
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint.IPEndPoint).WaitAsync(Timeout);
        using var socket = await listener.AcceptSocketAsync().WaitAsync(Timeout);
        using var stop = new CancellationTokenSource();
        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, false, 1024, true);
        var processed = 0;
        Exception terminal = null;
        var dispatch = f.Connection.DispatchAsync(socket, stop.Token, endpoint, (IPEndPoint) socket.RemoteEndPoint, null,
            async (c, req, ct) => { await f.Pool.WireRequest(c, req, ct); Interlocked.Increment(ref processed); },
            _ => { }, (_, ex) => terminal = ex);
        try
        {
            await Solution("before-login");
            await AssertDenial("before-login", BeamConstants.BeamRpcUnauthorizedWorker);

            // A second frame for the first request (or a silent disconnect) would break this login.
            await LoginAndReadJob();
            Assert.Equal(1, f.Worker.Stats.InvalidShares);
            Assert.Equal(2, f.Connection.ResponseSequence); // Job pushes do not own replies.
            await Solution("missing-template");
            await AssertDenial("missing-template", -32008, "job not found");
            await Solution("1");
            await AssertDenial("1", BeamConstants.BeamRpcShareBadNonce);
            await Solution("1", Prefix.PadRight(BeamConstants.NonceSize, '0'));
            await AssertDenial("1", BeamConstants.BeamRpcShareBadSolution);
            await Send(new { method = "solution", nonce = "00", output = "00" });
            await AssertDenial(null, BeamConstants.BeamRpcInvalidShare, "missing id");
            await Send(new { method = "solution", id = "1", output = "00" });
            await AssertDenial("1", BeamConstants.BeamRpcShareBadNonce, "missing nonce");
            await Send(new { method = "solution", id = "1", nonce = "00" });
            await AssertDenial("1", BeamConstants.BeamRpcShareBadSolution, "missing output");
            await LoginAndReadJob(); // Fence after every below-threshold denial.
            Assert.Equal(7, f.Worker.Stats.InvalidShares);
            Assert.Equal(0, f.Worker.Stats.ValidShares);
            Assert.Equal(9, f.Connection.ResponseSequence);
            Assert.False(f.Connection.IsDisconnectRequested);
            Assert.Null(terminal);
            bans.DidNotReceiveWithAnyArgs().Ban(default, default);

            // An abortive ban can beat transport delivery of its final queued reply.
            await Send(new { method = "solution", id = "1", nonce = "00" });
            await dispatch.WaitAsync(Timeout);
            Assert.Equal(faultAfterFinalReply ? 9 : 10, processed);
            if(faultAfterFinalReply)
                Assert.Same(banFault, terminal);
            else
                Assert.DoesNotContain(target.Logs, line => line.StartsWith("Error|"));
            Assert.Single(target.Logs, line => line.StartsWith("Info|") && line.Contains("\"failure\":\"job-not-found\""));
            Assert.DoesNotContain(target.Logs, line => line.Contains("missing-template"));
            Assert.Equal(10, f.Connection.ResponseSequence);
            Assert.Equal(8, f.Worker.Stats.InvalidShares);
            Assert.True(f.Connection.IsDisconnectRequested);
            bans.Received(1).Ban(IPAddress.Loopback, TimeSpan.FromSeconds(30));
        }
        finally
        {
            stop.Cancel();
            await dispatch.WaitAsync(Timeout);
        }

        Task Send(object frame) => client.GetStream().WriteAsync(
            Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(frame) + "\n")).AsTask().WaitAsync(Timeout);
        Task Solution(string id, string nonce = "00") => Send(new { method = "solution", id, nonce, output = "00" });

        async Task<JObject> Read(params string[] keys)
        {
            var line = await reader.ReadLineAsync().WaitAsync(Timeout);
            Assert.NotNull(line);
            var frame = JObject.Parse(line);
            Assert.Equal(keys.OrderBy(k => k), frame.Properties().Select(p => p.Name).OrderBy(k => k));
            return frame;
        }
        async Task AssertDenial(string id, short code, string description = null)
        {
            var frame = await Read("id", "method", "code", "description");
            Assert.Equal(id, frame.Value<string>("id"));
            Assert.Equal("result", frame.Value<string>("method"));
            Assert.Equal(code, frame.Value<short>("code"));
            if(description != null)
                Assert.Equal(description, frame.Value<string>("description"));
        }
        async Task LoginAndReadJob()
        {
            await Send(new { method = "login", id = "login", api_key = "test-miner.rig" });
            var reply = await Read("id", "method", "code", "description", "nonceprefix");
            Assert.Equal("login", reply.Value<string>("id"));
            Assert.Equal(BeamConstants.BeamRpcLoginSuccess, reply.Value<short>("code"));
            var job = await Read("id", "method", "height", "difficulty", "input", "nonceprefix");
            Assert.Equal("job", job.Value<string>("method"));
            Assert.Equal("1", job.Value<string>("id"));
            Assert.Equal(JTokenType.Integer, job["difficulty"].Type);
            Assert.Equal(0x00800000L, job.Value<long>("difficulty"));
        }
    }

    [Fact]
    public async Task ProtocolFaultAfterNativeLoginReply_ClosesWithoutReplacementDenial()
    {
        using var f = new Fixture();
        var fault = new StratumException(StratumError.JobNotFound, "fixture: template unavailable");
        f.Manager.AfterSnapshot = () => throw fault;
        f.Pool.Validated.SetResult(true);
        Assert.Same(fault, await Assert.ThrowsAsync<StratumException>(() => f.Login().WaitAsync(Timeout)));
        Assert.True(f.Connection.IsDisconnectRequested);
        Assert.False(f.Worker.IsAuthorized);
        Assert.Equal(1, f.Connection.ResponseSequence);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
    }

    [Fact]
    public async Task FailedFirstJobPublication_ClearsReadinessBeforeReleasingGate()
    {
        using var f = new Fixture();
        f.Manager.AfterSnapshot = f.Connection.CompleteSendQueue;
        f.Pool.Validated.SetResult(true);
        await Assert.ThrowsAsync<IOException>(() => f.Login().WaitAsync(Timeout));
        Assert.True(f.Connection.IsDisconnectRequested);
        Assert.False(f.Worker.IsAuthorized);
        Assert.Equal(1, f.Worker.AssignmentGate.CurrentCount);
        Assert.Equal(BeamConstants.BeamRpcLoginSuccess, f.Read<BeamLoginResponse>().Code);
        Assert.False(f.Connection.TryReceiveQueuedMessage(out _));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly PoolConfig config = new() { Id = "beam-first-login", Template = new BeamCoinTemplate() };
        private readonly ClusterConfig cluster = new() { Banning = new ClusterBanningConfig { BanOnLoginFailure = false } };
        private readonly IContainer container;
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly MockMasterClock clock = new() { CurrentTime = DateTime.UnixEpoch };
        internal readonly SeededManager Manager;
        internal readonly LoginPool Pool;
        internal readonly StratumConnection Connection;
        internal readonly BeamWorkerContext Worker;
        internal readonly IMessageBus Bus = Substitute.For<IMessageBus>();

        internal void MoveWallClock(TimeSpan delta) => clock.CurrentTime += delta;
        internal Fixture(VarDiffConfig varDiff = null, ILogger log = null, double difficulty = 1, string suffix = Prefix,
            TimeProvider time = null, int historyCapacity = 65536, int maxActiveJobs = 4, IConnectionFactory database = null,
            CancellationToken failStop = default)
        {
            var builder = new ContainerBuilder();
            builder.RegisterInstance(new JsonSerializerSettings());
            builder.RegisterInstance<IBlockRepository>(database==null ? Substitute.For<IBlockRepository>() :
                new Miningcore.Persistence.Postgres.Repositories.BlockRepository(AutoMapperFactory.CreateMapper()));
            builder.RegisterInstance<IShareRepository>(database==null ? Substitute.For<IShareRepository>() :
                new Miningcore.Persistence.Postgres.Repositories.ShareRepository(AutoMapperFactory.CreateMapper()));
            container = builder.Build();
            var clients = Substitute.For<IHttpClientFactory>();
            var bus = Bus;
            bus.When(b => b.SendMessage(Arg.Is<Share>(s => s.BeamOriginReceipt && !s.BlockOnly)))
                .Do(c => c.Arg<Share>().SetPersistenceAdmission(Task.CompletedTask));
            var nonce = Substitute.For<IExtraNonceProvider>();
            nonce.Next().Returns(suffix);
            Manager = new SeededManager(container, clock, clients, bus, nonce, historyCapacity);
            Manager.Initialize(config);
            Seed("1", 1);
            var streams = new RecyclableMemoryStreamManager();
            Pool = new LoginPool(container, clock, bus, streams, new NicehashService(clients, cache), Manager,database);
            // Only the TCP test starts a transport sender.
            Connection = new StratumConnection(log ?? LogManager.GetCurrentClassLogger(), streams, clock, "first-login", false, failStop) { IsAlive = true };
            const int port = 1234;
            config.EnableInternalStratum = true;
            config.Extra = new Dictionary<string, object> { ["maxActiveJobs"] = maxActiveJobs };
            config.Ports = new() { [port] = new PoolEndpoint { Difficulty = difficulty, VarDiff = varDiff } };
            Pool.Configure(config, cluster);
            if(time != null) Pool.VarDiffTimeProvider = time;
            Pool.Connect(Connection, new IPEndPoint(IPAddress.Loopback, port), log);
            Worker = Connection.ContextAs<BeamWorkerContext>();
            Pool.Register(Connection);
        }

        internal BeamJob Seed(string id, ulong height, long packedDifficulty = 0, BeamDaemonSession session = null,
            BeamProofHistory history = null)
        {
            var job = new BeamJob { DaemonSession = session, ProofHistory = history ?? new() };
            job.Init(new BeamBlockTemplate { JobId = id, Height = height, Input = new string('0', 64), PackedDifficulty = packedDifficulty, PowType = 2 },
                id, config, cluster, clock, new BeamHash());
            Manager.Seed(job);
            return job;
        }

        internal Task Login(string miner = "test-miner.rig", string password = null)
        {
            var request = new JsonRpcRequest(BeamStratumMethods.Login, null, "login")
                { Extra = new Dictionary<string, object> { ["api_key"] = miner } };
            if(password != null)
                request.Extra["pass"] = password;
            return Pool.Request(Connection, new Timestamped<JsonRpcRequest>(request, clock.Now));
        }

        internal T Read<T>()
        {
            Assert.True(Connection.TryReceiveQueuedMessage(out var message));
            return Assert.IsType<T>(message);
        }

        internal void AssertJob(string id, ulong height)
        {
            var job = Read<BeamJobResponse>();
            Assert.Equal(id, job.Id);
            Assert.Equal(height, job.Height);
            Assert.Equal(Prefix, job.Nonceprefix);
            Assert.Equal(height, Worker.GetJob(id).BlockTemplate.Height);
        }

        public void Dispose()
        {
            Manager.Dispose();
            cache.Dispose();
            container.Dispose();
        }
    }

    private sealed class SnapshotPause : IDisposable
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();

        internal SnapshotPause(SeededManager manager) => manager.AfterSnapshot = () =>
        {
            Entered.SetResult();
            if(!Release.Wait(Timeout))
                throw new TimeoutException("Beam snapshot was not released");
        };

        public void Dispose() => Release.Dispose();
    }

    private sealed class SeededManager(IComponentContext ctx, IMasterClock clock, IHttpClientFactory clients,
        IMessageBus bus, IExtraNonceProvider nonce, int historyCapacity) : BeamJobManager(ctx, clock, clients, bus, nonce, historyCapacity)
    {
        internal Action BeforeSnapshot, AfterSnapshot;
        internal Func<int, GetVersionResponse> WalletVersion;
        internal int VersionCalls;
        internal void UseRelay(bool enabled) => clusterConfig.ShareRelay = enabled ? new ShareRelayConfig() : null;
        protected override Task<GetVersionResponse> ReadWalletVersionAsync(CancellationToken ct) =>
            WalletVersion == null ? base.ReadWalletVersionAsync(ct) : Task.FromResult(WalletVersion(++VersionCalls));
        internal void Initialize(PoolConfig config) { poolConfig = config; clusterConfig = new ClusterConfig(); logger = LogManager.GetCurrentClassLogger(); }
        internal IDisposable OnFind(Action action) => blockFoundSubject.Subscribe(_ => action());
        public void Seed(BeamJob job) => currentJob = job;

        public override BeamJob GetJobForStratum()
        {
            Interlocked.Exchange(ref BeforeSnapshot, null)?.Invoke();
            var job = base.GetJobForStratum();
            Interlocked.Exchange(ref AfterSnapshot, null)?.Invoke();
            return job;
        }
    }

    private sealed class LoginPool : BeamPool
    {
        public LoginPool(IComponentContext ctx, IMasterClock clock, IMessageBus bus, RecyclableMemoryStreamManager streams,
            NicehashService nicehash, BeamJobManager jobs, IConnectionFactory database) : base(ctx, new JsonSerializerSettings(),
            database ?? Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            clock, bus, streams, nicehash) => manager = jobs;

        internal void Register(StratumConnection connection) => RegisterConnection(connection);
        internal void Connect(StratumConnection connection, IPEndPoint endpoint, ILogger log)
        {
            if(log != null)
                logger = log;
            OnConnect(connection, endpoint);
        }
        internal Task Broadcast(BeamJob job) => OnNewJobAsync(job.GetJobParamsForStratum());
        internal Task Retarget(StratumConnection connection) => OnVarDiffUpdateAsync(connection, 8, default);
        internal Task Request(StratumConnection connection, Timestamped<JsonRpcRequest> request) => OnRequestAsync(connection, request, default);
        internal Task WireRequest(StratumConnection connection, JsonRpcRequest request, CancellationToken ct) =>
            OnRequestAsync(connection, request, ct);
        internal void EnableShareBans(IBanManager bans, int threshold)
        {
            banManager = bans;
            poolConfig.Banning = new PoolShareBasedBanningConfig { Enabled = true, CheckThreshold = threshold, InvalidPercent = 50, Time = 30 };
            clusterConfig.Banning.BanOnInvalidShares = true;
        }
        internal void EnableLoginBans() => clusterConfig.Banning.BanOnLoginFailure = true;
        private TaskCompletionSource gateWaiter;
        internal Task BroadcastAndObserveWait(BeamJob job, out Task waiting)
        {
            gateWaiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting = gateWaiter.Task;
            return Broadcast(job);
        }

        internal override ValueTask<WorkerAssignmentLease> EnterAssignmentAsync(StratumConnection connection, CancellationToken ct, bool skipIfBusy = false)
        {
            var lease = base.EnterAssignmentAsync(connection, ct, skipIfBusy);
            if(!lease.IsCompleted)
                gateWaiter?.TrySetResult();
            return lease;
        }

        internal TaskCompletionSource Validating { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ProviderLookups { get; private set; }
        protected override Task<double?> GetNicehashStaticMinDiff(WorkerContextBase context, string coinName,
            string algorithm, CancellationToken ct)
        {
            ProviderLookups++;
            return base.GetNicehashStaticMinDiff(context, coinName, algorithm, ct);
        }
        internal TaskCompletionSource<bool> Validated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool ValidatorOffline;
        internal override async Task<bool?> ValidateLoginAddressAsync(string address, CancellationToken ct)
        {
            Validating.TrySetResult();
            if(ValidatorOffline) return null;
            return address == "test-miner" && await Validated.Task;
        }
    }
}
