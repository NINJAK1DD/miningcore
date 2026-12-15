using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Zano;
using Miningcore.Blockchain.Zano.DaemonResponses;
using Miningcore.Blockchain.Zano.StratumRequests;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Progpow;
using Miningcore.Extensions;
using Miningcore.Rpc;
using Miningcore.JsonRpc;
using Miningcore.Mining;
using Miningcore.Stratum;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Mining;

public partial class PoolFamilyAssignmentTests
{
    private class ZanoTestnetFactAttribute : FactAttribute
    {
        public ZanoTestnetFactAttribute()
        {
            if(!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MININGCORE_ZANO_LAB")))
                Skip = "Requires the isolated Zano testnet fixture";
        }
    }

    // Generated and checked with currency::get_block_longhash and check_hash
    // from upstream 09c052615e83 (zano-verify-vectors.cpp --epoch-proofs).
    [Miningcore.Tests.Crypto.LinuxNativeFact]
    public async Task ZanoEpochTransitionMatchesUpstreamProofs()
    {
        var logger = LogManager.GetLogger("zano-epoch");
        const string header = "7c2518396795a0874a8bceac66f007e54d69c9cdbf3e1e796439ab70bacaff18";
        foreach(var (height, nonce, expected) in new[]
        {
            (29999, 47UL, "00389783f96d830be3f6f1db39952079e24bf2186f64c6a6507484021c655d44"),
            (30000, 513UL, "005da5fd8438d7c53922e35d121c0f111d1ade743015b7e19abe2b45df7334f9")
        })
        {
            using var epoch = new Miningcore.Crypto.Hashing.Progpow.ProgpowZ.Cache(height / ZanoConstants.EpochLength);
            await epoch.GenerateAsync(logger, default);
            Assert.True(epoch.Compute(logger, height, header.HexToByteArray(), nonce, out _, out var result));
            Assert.Equal(expected, result.ToHexString());
            Assert.True(ZanoJob.MeetsNetworkTarget(new System.Numerics.BigInteger(result, true, true), 256));
        }
    }

    private RpcClient ConfigureZanoTestnet(Fixture f, JToken fixture)
    {
        f.Pool.Config.Address = (string) fixture["address"];
        f.Pool.Config.Extra = new System.Collections.Generic.Dictionary<string, object> { ["zanoNetwork"] = "testnet" };
        f.Pool.Config.Template = ModuleInitializer.CoinTemplates["zano"];
        f.Pool.Config.OrdinaryRewardPolicy = Miningcore.Payments.OrdinaryRewardPolicy.Capture(f.Pool.Config);
        SetField(f.ZanoManager, "coin", f.Pool.Config.Template);
        SetField(f.ZanoManager, "networkType", ZanoNetworkType.Test);
        var rpc = new RpcClient(new DaemonEndpointConfig { Host = "127.0.0.1",
            Port = (int) fixture["daemonPort"], HttpPath = "json_rpc" }, jsonSerializerSettings, f.ShareBus, f.Pool.Config.Id);
        SetField(f.ZanoManager, "rpc", rpc);
        return rpc;
    }

    [ZanoTestnetFact]
    public async Task ZanoTestnetMiner_BindsWorkToManagerAndSubmitsNativeCandidates()
    {
        var fixture = JObject.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("MININGCORE_ZANO_LAB")))["zano"];
        var logger = LogManager.GetLogger("zano-testnet");
        var firstHeight = checked(fixture.Value<int>("height") + 1);
        using var cache = new Miningcore.Crypto.Hashing.Progpow.ProgpowZ.Cache(firstHeight / ZanoConstants.EpochLength);
        await cache.GenerateAsync(logger, CancellationToken.None);
        async Task<ZanoJob> Work(Fixture f)
        {
            var rpc = ConfigureZanoTestnet(f, fixture);
            Assert.False(f.ZanoManager.ValidateAddress("not-an-address"));
            Assert.True(f.ZanoManager.ValidateAddress((string)fixture["integrated"]));
            Assert.False(f.ZanoManager.ValidateAddress((string)fixture["selfIntegrated"]));
            Assert.False(f.ZanoManager.ValidateAddress(
                "48nhyWcSey31ngSEhV8j8NPm6B8PistCQJBjjDjmTvRSTWYg6iocAw131vE2JPh3ps33vgQDKLrUx3fcErusYWcMJBxpm1d"));
            await Assert.ThrowsAsync<PoolStartupException>(() =>
                ZanoDeployment.VerifyChainAsync(new PoolConfig(), rpc, logger, default));
            var response = await f.ZanoManager.GetBlockTemplateAsync(CancellationToken.None);
            Assert.Null(response.Error);
            var template = response.Response;
            var tip = fixture.Value<uint>("height");
            Assert.InRange(template.Height, tip + 1, tip + 3);
            Assert.Equal(1, template.Difficulty);
            var source = new ZanoJob(template, new byte[4], (ZanoCoinTemplate) f.Pool.Config.Template,
                f.Pool.Config, new ClusterConfig(), template.PreviousBlockhash, cache);
            f.ZanoManager.VerifyWorkDomain(source);
            f.ZanoManager.VerifyUnchangedTemplate(template, source);
            var refreshed = JObject.FromObject(template).ToObject<GetBlockTemplateResponse>();
            refreshed.Blob += "00";
            Assert.Throws<InvalidDataException>(() => f.ZanoManager.VerifyUnchangedTemplate(refreshed, source));
            void Reject(Action<GetBlockTemplateResponse> corrupt)
            {
                var invalid = JObject.FromObject(template).ToObject<GetBlockTemplateResponse>();
                corrupt(invalid);
                Assert.Throws<InvalidDataException>(() =>
                {
                    // Match startup: malformed metadata must fail before
                    // cache selection and candidate-credit initialization.
                    ZanoJob.ValidateMetadata(invalid);
                    var bad = new ZanoJob(invalid, new byte[4], (ZanoCoinTemplate) f.Pool.Config.Template,
                        f.Pool.Config, new ClusterConfig(), invalid.PreviousBlockhash, cache);
                    f.ZanoManager.VerifyWorkDomain(bad);
                });
            }
            Reject(x => x.Status = "BUSY");
            Reject(x => x.Difficulty = 0);
            Reject(x => x.PreviousBlockhash = new string('a', 64));
            Reject(x => x.Height++);
            Reject(x => x.SeedHash = null);
            Reject(x => x.SeedHash = new string('a', 64));
            Reject(x => x.SeedHash = new string('g', 64));
            Reject(x => x.SeedHash = new string('0', 62));
            Reject(x => x.Blob += "00");
            Reject(x => x.Blob = "zz" + x.Blob[2..]);
            Reject(x => x.Blob += "0");
            f.InstallTemplate(source);
            return source;
        }

        foreach(var v1 in new[] { true, false })
        {
            await using var miner = await Fixture.Create(this, "Zano");
            var current = await Work(miner);
            Assert.Equal((uint)(firstHeight + (v1 ? 0 : 1)), current.BlockTemplate.Height);
            if(v1 && firstHeight == 500082)
                Assert.Equal(fixture.Value<string>("tipHash"), current.BlockTemplate.PreviousBlockhash);
            await using(var other = await Fixture.Create(this, "Zano"))
            {
                var sibling = await Work(other);
                Assert.Equal(current.Height, sibling.Height);
                Assert.Throws<InvalidDataException>(() => other.ZanoManager.VerifyWorkDomain(current));
                Assert.NotEqual(current.PrepareWorkerJob(1).Id, sibling.PrepareWorkerJob(1).Id);
            }
            await using(var restarted = await Fixture.Create(this, "Zano"))
                Assert.Throws<InvalidDataException>(() => restarted.ZanoManager.VerifyWorkDomain(current));

            var finder = (string) fixture["recipient"];
            var method = v1 ? "login" : "mining.authorize";
            await miner.PrepareFreshLogin(method);
            await miner.DispatchRequest(new JsonRpcRequest(method, v1
                ? (object) new { login = finder + ".worker", pass = "x", agent = "cpu-lab" }
                : new[] { finder + ".worker", "x" }, 29));
            miner.AssertOneSuccess(29);
            if(v1) await miner.ZanoGetJob();
            var work = v1 ? miner.Messages.Single(m => (int?)m["id"] == 30)["result"] :
                miner.Messages.Single(m => (string)m["method"] == "mining.notify")["params"];
            var header = (string) work[0];
            await using(var replacement = await Fixture.Create(this, "Zano"))
            {
                var newWork = await Work(replacement);
                Assert.NotEqual(header, newWork.PrepareWorkerJob(1).Id);
                replacement.UseWire();
                await replacement.Broadcast();
                await replacement.Flush();
                await replacement.DispatchRequest(new JsonRpcRequest("mining.submit",
                    new[] { "worker", header, "0000000000000001", header, new string('0', 64) }, 39));
                replacement.AssertError(39, StratumError.MinusOne, "invalid jobid");
                replacement.ShareBus.DidNotReceive().SendMessage(Arg.Any<Share>());
            }
            // CPU miner: solve only the advertised work. The independent
            // daemon, not a fixture hasher, decides whether the block is valid.
            Assert.True(cache.Compute(logger, (int) current.BlockTemplate.Height,
                header[2..].HexToByteArray(), 1, out var mix, out _));
            const string nonce = "0000000000000001";
            Task Submit(int id) => miner.DispatchRequest(v1
                ? new JsonRpcRequest("eth_submitWork", new[] { nonce, header, mix.ToHexString() }, id)
                : new JsonRpcRequest("mining.submit", new[] { "worker", header, nonce, header, mix.ToHexString() }, id));
            await Submit(31);
            miner.AssertOneSuccess(31);
            miner.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.IsBlockCandidate &&
                s.TransactionConfirmationData != null && s.Miner == finder));
            // Until the manager observes the new height the proof is a duplicate.
            await Submit(32);
            miner.AssertError(32, StratumError.MinusOne, "duplicate share");
            var worker = miner.Connection.ContextAs<ZanoWorkerContext>();
            var strikes = worker.Stats.InvalidShares;
            var after = await miner.ZanoManager.GetBlockTemplateAsync(CancellationToken.None);
            Assert.Equal(current.BlockTemplate.Height + 1, after.Response.Height);
            Assert.Null(miner.ZanoManager.GetJobForStratum());
            var evidence = new RpcClient(new DaemonEndpointConfig { Host = "127.0.0.1",
                Port = (int) fixture["daemonPort"], HttpPath = "json_rpc" }, jsonSerializerSettings, miner.ShareBus, miner.Pool.Config.Id);
            var canonical = await evidence.ExecuteAsync<JToken>(logger, ZanoCommands.GetBlockHeaderByHeight,
                default, new Miningcore.Blockchain.Zano.DaemonRequests.GetBlockHeaderByHeightRequest { Height = current.BlockTemplate.Height });
            Assert.Null(canonical.Error);
            var candidate = miner.Candidates.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ReserveZanoCandidateAsync");
            var reserved = (Share)candidate.GetArguments()[0];
            Assert.Equal(reserved.BlockHash, (string)canonical.Response["block_header"]["hash"]);
            var pending = new Miningcore.Persistence.Model.Block { PoolId = reserved.PoolId, BlockHeight = checked((ulong)reserved.BlockHeight),
                Hash = reserved.BlockHash, TransactionConfirmationData = reserved.TransactionConfirmationData,
                OrdinaryRewardPolicy = reserved.OrdinaryRewardPolicy, Status = Miningcore.Persistence.Model.BlockStatus.Pending };
            Assert.True(ZanoPayoutHandler.ClassifyCandidate(miner.Pool.Config, pending, canonical.Response));
            Assert.Equal(Miningcore.Persistence.Model.BlockStatus.Pending, pending.Status);
            // Once the height advances the same proof is stale, not another strike.
            await Submit(33);
            miner.AssertError(33, StratumError.JobNotFound, "block expired");
            Assert.Equal(strikes, worker.Stats.InvalidShares);
            Assert.Single(miner.Candidates.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "ReserveZanoCandidateAsync"));
            miner.ShareBus.Received(1).SendMessage(Arg.Any<Share>());
        }
        if(Environment.GetEnvironmentVariable("MININGCORE_ZANO_LAB_EXTENDED") == "1")
            output.WriteLine($"extended: CPU initial tip={firstHeight - 1}, canonical V1/V2=2");
    }

    private sealed class ZanoProofCache : IProgpowCache
    {
        public byte[] SeedHash { get; set; } = new byte[32];
        internal int Difficulty = 64;
        internal System.Numerics.BigInteger? ExactHash;
        internal Barrier Rendezvous;
        public bool Compute(ILogger log, int height, byte[] header, ulong nonce, out byte[] mix, out byte[] result)
        {
            if(Rendezvous != null && !Rendezvous.SignalAndWait(Timeout))
                throw new TimeoutException();
            mix = new byte[32];
            result = new byte[32];
            var value = (ExactHash ?? ZanoConstants.Diff1b / Difficulty).ToByteArray(true, true);
            value.CopyTo(result, 32 - value.Length);
            return true;
        }
        public void Dispose() { }
    }

    private sealed class ZanoProofJob(ZanoProofCache cache, uint height = 101, string parent = "prev") : ZanoJob(
        new GetBlockTemplateResponse { Blob = "00", Difficulty = 1000, Height = height, SeedHash = new string('0', 64) },
        new byte[4], new ZanoCoinTemplate { ShareMultiplier = 1 }, new PoolConfig(), new ClusterConfig(), parent, cache)
    {
        public Action Prepared;
        public override ZanoWorkerJob PrepareWorkerJob(double difficulty)
        {
            var result = base.PrepareWorkerJob(difficulty);
            Prepared?.Invoke();
            return result;
        }

        public byte HeaderByte { get; init; } = 0xab;
        protected override byte[] EncodeBlob(uint nonce) => Enumerable.Repeat(HeaderByte, 32).ToArray();
        protected override byte[] SerializeSubmittedBlock(ulong nonce) => BitConverter.GetBytes(nonce);
        protected override void ComputeBlockId(byte[] block, byte[] hash) => block.CopyTo(hash, 0);
    }

    private static void VerifyMultipartNotifications(ZanoJobManager manager)
    {
        static ZeroMQ.ZMessage Notification(byte tip, byte sequence) => new()
        {
            new ZeroMQ.ZFrame("hashblock"), new ZeroMQ.ZFrame(new byte[] { tip }), new ZeroMQ.ZFrame(new byte[] { sequence })
        };
        using var source = new System.Reactive.Subjects.Subject<ZeroMQ.ZMessage>();
        var hints = 0;
        var completed = false;
        using var notifications = manager.BlockNotifications(source).Subscribe(_ => hints++, () => completed = true);
        source.OnNext(Notification(1, 1));
        source.OnNext(Notification(2, 2));
        source.OnNext(Notification(2, 3));
        source.OnError(new IOException("publisher unavailable"));
        Assert.Equal(2, hints);
        Assert.True(completed); // complete only this source, not the merged polling stream
    }

    [LinuxNativeTheory]
    [InlineData("login")]
    [InlineData("eth_submitLogin")]
    [InlineData("mining.authorize")]
    public async Task ZanoWireRejectsMalformedAndCreditsOnceAcrossReissues(string method)
    {
        await using var f = await Fixture.Create(this, "Zano");
        VerifyMultipartNotifications(f.ZanoManager);
        var poolAddress = Payments.WalletPayoutControlIntegrationTests.TestZanoAddress(99);
        foreach(var invalid in new[] { poolAddress + "#" + new string('a', 64),
            Payments.WalletPayoutControlIntegrationTests.TestZanoAddress(99, 1),
            Payments.WalletPayoutControlIntegrationTests.TestZanoAddress(98, 0) })
        {
            await using var rejected = await Fixture.Create(this, "Zano");
            await rejected.PrepareFreshLogin(method);
            rejected.Pool.Config.Address = poolAddress;
            SetField(rejected.ZanoManager, "coin", ModuleInitializer.CoinTemplates["zano"]);
            rejected.Pool.Config.RewardRecipients = [new() { Address = invalid }];
            Assert.ThrowsAny<PoolStartupException>(rejected.ZanoManager.ValidateRewardRecipients);
            rejected.Pool.Config.RewardRecipients = [];
            var identity = invalid + ".worker";
            object parameters = method == "login" ? JObject.FromObject(new { login = identity, pass = "x" }) :
                new[] { identity, "x" };
            await rejected.DispatchRequest(new JsonRpcRequest(method, parameters, 22), expectDisconnect: true);
            Assert.False(rejected.Connection.Context.IsAuthorized);
            Assert.Empty(rejected.Connection.ContextAs<ZanoWorkerContext>().validJobs);
        }

        var v1 = method != "mining.authorize";
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        await f.PrepareFreshLogin(method);
        using var cache = new ZanoProofCache();
        var source = new ZanoProofJob(cache);
        f.InstallTemplate(source);
        await f.DispatchLogin(method, null, 1);
        f.AssertOneSuccess(1);
        if(v1)
            await f.ZanoGetJob();
        var header = worker.validJobs.Last().Id;
        var submit = v1 ? "eth_submitWork" : "mining.submit";
        var mix = new string('0', 64);
        string[] Params(string nonce) => v1 ? [nonce, header, mix] : ["fixture", header, nonce, header, mix];
        Task Send(int id, object values) => f.DispatchRequest(new JsonRpcRequest(submit, values, id));
        var proof = Params("0x00000000000000ab");
        var id = 100;
        foreach(var invalid in new object[] { proof[..^1], proof[..^2], new JObject(), new JArray(proof) { 0 },
                    Params("xyz"), Params("0000000000000000\n"), new JArray(proof) { [1] = 123 } })
        {
            await Send(++id, invalid);
            f.AssertError(id, StratumError.MinusOne, "invalid request");
            Assert.True(worker.IsAuthorized && f.Connection.IsAlive);
            Assert.Empty(source.AcceptedNonces);
        }
        cache.Difficulty = 2;
        await Send(2, proof);
        Assert.NotNull(f.Messages.Single(x => (int?)x["id"] == 2)["error"]);
        Assert.Empty(source.AcceptedNonces);
        cache.Difficulty = 64;
        await Send(3, proof);
        f.AssertOneSuccess(3);
        Assert.Equal(1, worker.Stats.ValidShares);
        Assert.NotNull(worker.VarDiff.LastUpdate);
        Assert.True(worker.Difficulty > 10);
        f.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.Difficulty == 10));
        for(var i = 0; i < 6; i++)
        {
            if(v1) await f.DispatchRequest(new JsonRpcRequest("eth_getWork", Array.Empty<object>(), 40 + i));
            else await f.Broadcast();
        }
        Assert.Equal(4, worker.validJobs.Count);
        Assert.Equal(header, worker.validJobs.Last().Id);
        await Send(4, Params("00000000000000AB"));
        f.AssertError(4, StratumError.MinusOne, "duplicate share");
        f.ShareBus.Received(1).SendMessage(Arg.Any<Share>());
        cache.Difficulty = 2000;
        await Send(5, Params("0000000000000002"));
        f.AssertOneSuccess(5);
        Assert.Equal(1, f.DaemonCalls);
        f.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.IsBlockCandidate && s.TransactionConfirmationData != null));
        await Send(6, Params("0000000000000002"));
        f.AssertError(6, StratumError.MinusOne, "duplicate share");
        Assert.Equal(1, f.DaemonCalls);
        Assert.Equal(2, worker.Stats.ValidShares);
        Assert.Empty(f.Errors.Logs);
    }

    [LinuxNativeTheory]
    [InlineData("00")]
    [InlineData("ff")]
    public async Task ZanoInvalidNativeHeaderNeverRegistersWork(string blob)
    {
        await using var f = await Fixture.Create(this, "Zano");
        using var cache = new ZanoProofCache();
        var job = new ZanoJob(new GetBlockTemplateResponse
            { Blob = blob, Height = 101, Difficulty = 1000, SeedHash = new string('0', 64) },
            new byte[4], new ZanoCoinTemplate { ShareMultiplier = 1 }, new PoolConfig(), new ClusterConfig(), "prev", cache);
        Assert.Throws<InvalidDataException>(() => job.PrepareWorkerJob(10));
        f.InstallTemplate(job);
        await f.Broadcast();
        await f.WaitDisconnected();
        Assert.Empty(f.Connection.ContextAs<ZanoWorkerContext>().validJobs);
        Assert.DoesNotContain(f.Messages, m => (string)m["method"] == "mining.notify");
        Assert.Equal(1, f.Connection.Context.AssignmentGate.CurrentCount);
    }

    [Fact]
    public async Task ZanoReceiptPinsCreditAcrossRetargetsAndEviction()
    {
        await using var f = await Fixture.Create(this, "Zano");
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        using var cache = new ZanoProofCache();
        var source = new ZanoProofJob(cache);
        f.InstallTemplate(source);
        async Task Issue(int difficulty)
        {
            f.Time.Timestamp += TimeSpan.TicksPerSecond;
            worker.EnqueueNewDifficulty(difficulty);
            await f.Broadcast();
            await f.Flush();
        }
        await Issue(8);
        var header = worker.validJobs.Single().Id;
        var before = worker.CaptureShareReceipt();
        async Task<double> Credit(ShareReceipt receipt, int nonce)
        {
            using var stamp = worker.UseShareReceipt(receipt);
            var job = worker.GetJob(header);
            var request = new ZanoSubmitShareRequest { Nonce = nonce.ToString("x16") };
            return (await f.ZanoManager.SubmitShareAsync(f.Connection, request, job, CancellationToken.None)).Difficulty;
        }
        await Issue(16);
        Assert.Equal(8, await Credit(before, 1));
        var high = worker.CaptureShareReceipt();
        Assert.Equal(16, await Credit(high, 2));
        await Issue(4);
        Assert.Equal(4, await Credit(worker.CaptureShareReceipt(), 3));
        Assert.Equal(16, await Credit(high, 4));
        for(var i = 0; i < 6; i++) await Issue(8 + i);
        f.Time.Timestamp += TimeSpan.FromMinutes(1).Ticks;
        Assert.Equal(8, await Credit(before, 5));
        Assert.Equal(13, await Credit(worker.CaptureShareReceipt(), 6));
        cache.Difficulty = 8;
        await Assert.ThrowsAsync<StratumException>(() => Credit(worker.CaptureShareReceipt(), 7));
        Assert.Equal(8, await Credit(before, 7));
        await Assert.ThrowsAsync<StratumException>(() => Credit(before, 7));

        // The socket window isn't authority to bypass either the manager's
        // live-template test or the assignment-session shutdown fence.
        f.InstallTemplate(new ZanoProofJob(cache));
        Assert.Equal("block expired", (await Assert.ThrowsAsync<StratumException>(() => Credit(before, 8))).Message);
        f.InstallTemplate(source);
        worker.CloseDifficultyAssignments();
        await Assert.ThrowsAsync<StratumException>(() => Credit(before, 8));
    }

    [Fact]
    public async Task ZanoWireRejectsReplayAcrossWorkersAndProtocols()
    {
        await using var first = await Fixture.Create(this, "Zano", "first");
        await using var next = await Fixture.Create(this, "Zano", "next");
        using var cache = new ZanoProofCache();
        var source = new ZanoProofJob(cache);
        first.InstallTemplate(source);
        SetField(next.Pool, "manager", first.ZanoManager);
        first.UseWire();
        next.UseWire();
        var v1 = first.Connection.ContextAs<ZanoWorkerContext>();
        var v2 = next.Connection.ContextAs<ZanoWorkerContext>();
        v1.ProtocolVersion = 1;
        v1.Miner = "first";
        v2.Miner = "next";
        await first.ZanoGetJob();
        first.AssertOneSuccess(30);
        var original = v1.validJobs.Single();
        var header = original.Id;
        var mix = new string('0', 64);
        await first.DispatchRequest(new JsonRpcRequest("eth_submitWork", new[] { "0x00000000000000ab", header, mix }, 31));
        first.AssertOneSuccess(31);
        first.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.Miner == "first" && !s.IsBlockCandidate));

        await next.Broadcast();
        await next.Flush();
        var issued = v2.validJobs.Single();
        Assert.Equal(header, issued.Id);
        Assert.NotEqual(original.ExtraNonce, issued.ExtraNonce);
        Task Submit(int id, string nonce) => next.DispatchRequest(new JsonRpcRequest("mining.submit",
            new[] { "next", header, nonce, header, mix }, id));
        await Submit(32, "00000000000000AB");
        next.AssertError(32, StratumError.MinusOne, "duplicate share");
        next.ShareBus.DidNotReceive().SendMessage(Arg.Any<Share>());
        Assert.Equal(0, v2.Stats.ValidShares);
        await Submit(33, "00000000000000AC");
        next.AssertOneSuccess(33);
        next.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.Miner == "next" && !s.IsBlockCandidate));
        Assert.Equal(2, source.AcceptedNonces.Count);
    }

    [Fact]
    public async Task ZanoReorgWithdrawsInvalidWorkAndRecovers()
    {
        await using var f = await Fixture.Create(this, "Zano");
        var manager = (ObservedZanoManager) f.ZanoManager;
        Assert.True(await manager.Observe(101, 'a'));
        var original = manager.GetJobForStratum();
        await f.Broadcast();
        await f.Flush();
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        var stale = worker.validJobs.Last();
        Assert.False(await manager.Observe(101, 'a'));
        Assert.Same(original, manager.GetJobForStratum());
        Assert.True(await manager.Observe(101, 'b'));
        Assert.NotSame(original, manager.GetJobForStratum());
        Assert.True(await manager.Observe(100, 'c'));
        Assert.False(await manager.Observe(100, 'c', true)); // even an unchanged RPC parent can be inconsistent
        Assert.Null(manager.GetJobForStratum());
        Assert.False(await manager.Observe(101, 'd', true));
        Assert.Single(f.Errors.Logs);
        worker.ProtocolVersion = 1; // eth_getWork is a V1 poll
        await f.ZanoGetJob();
        f.AssertError(30, StratumError.MinusOne, "work temporarily unavailable");
        var ex = await Assert.ThrowsAsync<StratumException>(async () => await manager.SubmitShareAsync(
            f.Connection, new ZanoSubmitShareRequest { Nonce = "0000000000000001" }, stale, default));
        Assert.Equal("block expired", ex.Message);
        Assert.True(await manager.Observe(101, 'd'));
        Assert.Equal(new string('d', 64), manager.GetJobForStratum().PrevHash);
    }

    [Fact]
    public async Task ZanoCandidateDifficultyUsesExactIntegerBoundary()
    {
        foreach(var difficulty in new long[] { 1, 5, 1000, (1L << 53) + 1, long.MaxValue })
        {
            var limit = ZanoConstants.Diff1b / difficulty;
            Assert.True(ZanoJob.MeetsNetworkTarget(limit - 1, difficulty));
            Assert.True(ZanoJob.MeetsNetworkTarget(limit, difficulty));
            Assert.False(ZanoJob.MeetsNetworkTarget(limit + 1, difficulty));
        }
        Assert.True(ZanoJob.MeetsNetworkTarget(0, 5));
        Assert.False(ZanoJob.MeetsNetworkTarget(-1, 5));
        Assert.False(ZanoJob.MeetsNetworkTarget(1, 0));

        await using var f = await Fixture.Create(this, "Zano");
        using var cache = new ZanoProofCache();
        var job = new ZanoProofJob(cache);
        f.InstallTemplate(job);
        await f.Broadcast();
        await f.Flush();
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        worker.Miner = "finder";
        var issued = worker.validJobs.Single();
        foreach(var delta in new[] { 1, 0, -1 })
        {
            cache.ExactHash = ZanoConstants.Diff1b / job.BlockTemplate.Difficulty + delta;
            var share = await f.ZanoManager.SubmitShareAsync(f.Connection,
                new ZanoSubmitShareRequest { Nonce = (delta + 2).ToString("x16") }, issued, default);
            Assert.Equal(delta <= 0, share.IsBlockCandidate);
            Assert.Equal(delta <= 0, share.BlockRecordEmitted);
        }
        Assert.Equal(2, f.DaemonCalls);
    }

    [Fact]
    public async Task ZanoWithdrawnHeaderAfterRepeatedPollsDoesNotBanMiner()
    {
        foreach(var v1 in new[] { true, false })
        {
            await using var f = await Fixture.Create(this, "Zano");
            f.UseWire();
            var worker = f.Connection.ContextAs<ZanoWorkerContext>();
            worker.ProtocolVersion = v1 ? 1 : 2;
            worker.Miner = "finder";
            f.Pool.Config.Banning = new PoolShareBasedBanningConfig
                { Enabled = true, CheckThreshold = 2, InvalidPercent = 50, Time = 60 };
            using var cache = new ZanoProofCache();
            async Task Issue()
            {
                if(v1) await f.ZanoGetJob();
                else await f.Broadcast();
                await f.Flush();
            }
            f.InstallTemplate(new ZanoProofJob(cache));
            await Issue();
            var old = worker.validJobs.Last().Id;
            f.InstallTemplate(new ZanoProofJob(cache, 102) { HeaderByte = 0xcd });
            for(var i = 0; i < 12; i++)
                await Issue();
            Assert.Null(worker.GetJob(old));
            const string nonce = "00000000000000ab";
            var mix = new string('0', 64);
            Task Send(int id, string header) => f.DispatchRequest(new JsonRpcRequest(v1 ? "eth_submitWork" : "mining.submit",
                v1 ? new[] { nonce, header, mix } : new[] { "finder", header, nonce, header, mix }, id));
            for(var i = 1; i <= 5; i++)
            {
                await Send(i, old);
                f.AssertError(i, StratumError.JobNotFound, "block expired");
            }
            Assert.Equal(0, worker.Stats.InvalidShares);
            f.AssertNoBan();
            f.ShareBus.DidNotReceive().SendMessage(Arg.Any<Share>());
            var active = worker.validJobs.Last().Id;
            await Send(6, active);
            f.AssertOneSuccess(6);
            f.ShareBus.Received(1).SendMessage(Arg.Any<Share>());
            f.Pool.Config.Banning.Enabled = false;
            await Send(7, active);
            f.AssertError(7, StratumError.MinusOne, "duplicate share");
            await Send(8, "0x" + new string('f', 64));
            f.AssertError(8, StratumError.MinusOne, "invalid jobid");
            Assert.Equal(2, worker.Stats.InvalidShares);
            f.ShareBus.Received(1).SendMessage(Arg.Any<Share>());
            // Bound the exception to the last distinct evictions, not time or poll count.
            for(byte i = 0; i < ZanoWorkerContext.RetiredHeaderLimit + 4; i++)
            {
                f.InstallTemplate(new ZanoProofJob(cache, (uint)(103 + i)) { HeaderByte = i });
                await Issue();
            }
            await Send(9, old);
            f.AssertError(9, StratumError.MinusOne, "invalid jobid");
        }
    }

    [Fact]
    public async Task ZanoWithdrawnWorkCannotBanMiner()
    {
        foreach(var v1 in new[] { true, false })
        {
            await using var f = await Fixture.Create(this, "Zano");
            f.UseWire();
            var worker = f.Connection.ContextAs<ZanoWorkerContext>();
            worker.ProtocolVersion = v1 ? 1 : 2;
            worker.Miner = "finder";
            f.Pool.Config.Banning = new PoolShareBasedBanningConfig
                { Enabled = true, CheckThreshold = 2, InvalidPercent = 50, Time = 60 };
            using var cache = new ZanoProofCache();
            async Task Issue()
            {
                f.InstallTemplate(new ZanoProofJob(cache));
                await f.Broadcast();
                await f.Flush();
            }
            await Issue();
            var header = worker.validJobs.Last().Id;
            var mix = new string('0', 64);
            const string nonce = "00000000000000ab";
            Task Send(int id) => f.DispatchRequest(new JsonRpcRequest(v1 ? "eth_submitWork" : "mining.submit",
                v1 ? new[] { nonce, header, mix } : new[] { "finder", header, nonce, header, mix }, id));
            f.InstallTemplate(null);
            for(var id = 1; id <= 5; id++)
            {
                await Send(id);
                f.AssertError(id, StratumError.JobNotFound, "block expired");
            }
            Assert.Equal(0, worker.Stats.InvalidShares);
            Assert.False(f.Connection.IsDisconnectRequested);
            f.AssertNoBan();
            f.ShareBus.DidNotReceive().SendMessage(Arg.Any<Share>());
            await Issue();
            await Send(6);
            f.AssertOneSuccess(6);
            f.ShareBus.Received(1).SendMessage(Arg.Any<Share>());
        }
    }

    private static RpcResponse<GetBlockTemplateResponse> RefreshTemplate(uint height) => new(new GetBlockTemplateResponse
    {
        Height = height, PreviousBlockhash = new string('a', 64), Status = "OK",
        SeedHash = new string('0', 64), Difficulty = 1000, Blob = "00"
    });

    [Fact]
    public async Task ZanoStartupRefusesUnpayableTermsEvenIfAlertFails()
    {
        foreach(var unavailable in new[] { false, true })
        {
            await using var f = await Fixture.Create(this, "Zano");
            var manager = f.ZanoManager;
            manager.VerifyStartupFee(new JObject { ["minimum_fee"] = 10000000000UL });
            if(unavailable)
                f.ShareBus.When(x => x.SendMessage(Arg.Any<Miningcore.Notifications.Messages.AdminNotification>()))
                    .Do(_ => throw new IOException("notification unavailable"));
            var error = Assert.Throws<PoolStartupException>(() =>
                manager.VerifyStartupFee(new JObject { ["minimum_fee"] = 10000000001UL }));
            Assert.Contains("minimum_fee", error.Message);
            f.ShareBus.Received(1).SendMessage(Arg.Any<Miningcore.Notifications.Messages.AdminNotification>());
        }
    }

    [Fact]
    public async Task ZanoReplacementWithdrawsWorkWhileGenesisIsPending()
    {
        foreach(var v1 in new[] { true, false })
        {
            await using var f = await Fixture.Create(this, "Zano");
            f.UseWire();
            var manager = (ObservedZanoManager) f.ZanoManager;
            var worker = f.Connection.ContextAs<ZanoWorkerContext>();
            worker.ProtocolVersion = v1 ? 1 : 2;
            Assert.True(await manager.Observe(101, 'a'));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.GenesisReply = () =>
            {
                started.TrySetResult();
                return release.Task;
            };
            // Cover both an advancing height and a same-height reorg.
            var next = v1 ? 102u : 101u;
            var refresh = manager.Observe(next, 'b');
            try
            {
                await started.Task.WaitAsync(Timeout);
                Assert.False(refresh.IsCompleted);
                Assert.Null(manager.GetJobForStratum());
                if(v1)
                {
                    await f.ZanoGetJob();
                    f.AssertError(30, StratumError.MinusOne, "work temporarily unavailable");
                }
                else
                {
                    await f.Broadcast();
                    await f.Flush();
                    Assert.Equal("test.assignment.fence", (string)Assert.Single(f.Messages)["method"]);
                }
                Assert.Empty(worker.validJobs);
            }
            finally { release.TrySetResult(ZanoDeployment.TestGenesis); }
            Assert.False(await refresh.WaitAsync(Timeout));
            Assert.Null(manager.GetJobForStratum());
            f.GenesisReply = null;
            Assert.True(await manager.Observe(next, 'b'));
            if(v1) await f.ZanoGetJob(); else await f.Broadcast();
            await f.Flush();
            Assert.Single(worker.validJobs);
            if(!v1)
                Assert.Single(f.Messages.Where(m => (string)m["method"] == "mining.notify"));
            Assert.Equal(new string('b', 64), manager.GetJobForStratum().PrevHash);
        }
    }

    [Fact]
    public async Task ZanoActiveWorkRefreshesWithoutNotifications()
    {
        await using var f = await Fixture.Create(this, "Zano");
        var manager = (ObservedZanoManager) f.ZanoManager;
        f.Pool.Config.Daemons = [];
        f.Pool.Config.BlockRefreshInterval = 0;
        Assert.True(await manager.Observe(101, 'a'));
        var next = 101;
        var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ReadTemplate = _ => Task.FromResult(RefreshTemplate((uint)Volatile.Read(ref next)));
        using var stop = new CancellationTokenSource(Timeout);
        manager.StartRefresh(stop.Token);
        using var sub = manager.Blocks.Subscribe(_ =>
        {
            if(manager.GetJobForStratum()?.BlockTemplate.Height == 102)
                advanced.TrySetResult();
        });
        Volatile.Write(ref next, 102);
        await advanced.Task.WaitAsync(stop.Token);
        Assert.Equal(102u, manager.GetJobForStratum().BlockTemplate.Height);
    }

    [Fact]
    public async Task ZanoWithdrawalRecoversWithoutExternalNotification()
    {
        foreach(var interval in new[] { new PoolConfig().BlockRefreshInterval, 0, -1, 25 }.Distinct())
        {
            await using var f = await Fixture.Create(this, "Zano");
            var manager = (ObservedZanoManager) f.ZanoManager;
            f.Pool.Config.Daemons = [];
            f.Pool.Config.BlockRefreshInterval = interval;
            f.InstallTemplate(null);
            var failNext = 0;
            manager.ReadTemplate = _ => Task.FromResult(Interlocked.Exchange(ref failNext, 0) == 1 ?
                new RpcResponse<GetBlockTemplateResponse>(null, new JsonRpcError(-9, "unavailable", null)) :
                RefreshTemplate(101));
            using var stop = new CancellationTokenSource(Timeout);
            manager.StartRefresh(stop.Token);
            var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = manager.Blocks.Subscribe(_ =>
            {
                if(!initial.TrySetResult()) recovered.TrySetResult();
            });
            await initial.Task.WaitAsync(stop.Token);
            Assert.NotNull(manager.GetJobForStratum());
            // A failed refresh after startup leaves no work to trigger another block-found event.
            Interlocked.Exchange(ref failNext, 1);
            manager.TriggerRefresh();
            await recovered.Task.WaitAsync(stop.Token);
            Assert.Equal(101u, manager.GetJobForStratum().BlockTemplate.Height);
        }
    }

    [Fact]
    public async Task ZanoRepeatedSlowPollsRemainBounded()
    {
        await using var f = await Fixture.Create(this, "Zano");
        var manager = (ObservedZanoManager) f.ZanoManager;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        manager.ReadTemplate = async ct =>
        {
            var n = Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return RefreshTemplate((uint)(100 + n));
        };
        using var triggers = new System.Reactive.Subjects.Subject<(string Via, string Data)>();
        using var sub = manager.RefreshLatest(triggers, default)
            .Subscribe(_ => { }, ex => completed.TrySetException(ex), () => completed.TrySetResult());
        triggers.OnNext(("poll", null));
        await started.Task.WaitAsync(Timeout);
        for(var i = 0; i < 1000; i++) triggers.OnNext(("poll", null));
        triggers.OnCompleted();
        Assert.Equal(1, Volatile.Read(ref calls));
        release.TrySetResult();
        await completed.Task.WaitAsync(Timeout);
        Assert.Equal(2, calls);
        Assert.Equal(102u, manager.GetJobForStratum().BlockTemplate.Height);
    }

    [Fact]
    public async Task ZanoTcpRetargetActivatesOnlyAfterQueueAdmission()
    {
        await using var f = await Fixture.Create(this, "Zano");
        f.UseWire();
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        worker.Miner = "finder";
        using var cache = new ZanoProofCache { Difficulty = 10 };
        var source = new ZanoProofJob(cache);
        f.InstallTemplate(source);
        worker.EnqueueNewDifficulty(8);
        await f.Broadcast();
        await f.Flush();
        var original = worker.validJobs.Single();
        var header = original.Id;
        Task Send(int id) => f.DispatchRequest(new JsonRpcRequest("mining.submit",
            new[] { "finder", header, id.ToString("x16"), header, new string('0', 64) }, id));
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        source.Prepared = () =>
        {
            prepared.TrySetResult();
            if(!release.Wait(Timeout)) throw new TimeoutException();
        };
        worker.EnqueueNewDifficulty(16);
        var retarget = Task.Run(f.Broadcast);
        Task pending;
        try
        {
            await prepared.Task.WaitAsync(Timeout);
            pending = Send(41);
            await f.RequestEntered.Task.WaitAsync(Timeout);
            Assert.Same(original, worker.GetJob(header));
        }
        finally { release.Set(); }
        await retarget;
        await pending;
        f.AssertOneSuccess(41);
        f.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.Difficulty == 8));
        await Send(42);
        f.AssertError(42, StratumError.JobNotFound, "stale difficulty assignment");
        Assert.Equal(0, worker.Stats.InvalidShares);
        f.AssertNoBan();
        f.Time.Timestamp += TimeSpan.FromMinutes(1).Ticks;
        await Send(43);
        Assert.Equal(1, worker.Stats.InvalidShares);
        var current = worker.GetJob(header);
        var registry = (System.Collections.IDictionary) typeof(WorkerContextBase)
            .GetField("blobDifficulties", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .GetValue(worker);
        var count = registry.Count;
        Assert.True(count > 0);
        for(var i = 0; i < 10; i++)
        {
            var denied = source.PrepareWorkerJob(worker.Difficulty);
            Assert.Throws<IOException>(() => worker.Publish(denied, 4, () => throw new IOException("send queue closed")));
            Assert.DoesNotContain(denied, worker.validJobs);
            Assert.Equal(count, registry.Count);
            Assert.False(registry.Contains(((object) source, denied.ExtraNonce)));
        }
        Assert.Same(current, worker.GetJob(header));
    }

    [Fact]
    public async Task ZanoThrowingCandidateNotificationsPreserveWireAckAndCredit()
    {
        foreach(var lost in new[] { false, true })
        {
            await using var f = await Fixture.Create(this, "Zano");
            f.UseWire();
            f.LoseSubmissionReply = lost;
            using var cache = new ZanoProofCache { Difficulty = 2000 };
            f.InstallTemplate(new ZanoProofJob(cache));
            var worker = f.Connection.ContextAs<ZanoWorkerContext>();
            worker.Miner = "finder";
            await f.Broadcast();
            await f.Flush();
            var header = worker.validJobs.Single().Id;
            var notifications = 0;
            void Fail()
            {
                Interlocked.Increment(ref notifications);
                throw new IOException("private-subscriber-detail");
            }
            if(lost)
                f.ShareBus.When(b => b.SendMessage(Arg.Is<Miningcore.Notifications.Messages.AdminNotification>(
                    n => n.Subject == "Zano candidate awaiting reconciliation"))).Do(_ => Fail());
            else
                f.ShareBus.When(b => b.SendMessage(Arg.Any<Miningcore.Notifications.Messages.BlockFoundNotification>()))
                    .Do(_ => Fail());
            Task Submit(int id) => f.DispatchRequest(new JsonRpcRequest("mining.submit",
                new[] { "finder", header, "0000000000000001", header, new string('0', 64) }, id));
            await Submit(71);
            f.AssertOneSuccess(71);
            Assert.Equal(1, notifications);
            Assert.Contains(f.Errors.Logs, line => line.Contains("ZanoJobManager.CandidateNotification"));
            Assert.DoesNotContain(f.Errors.Logs, line => line.Contains("private-subscriber-detail"));
            await Submit(72);
            f.AssertError(72, StratumError.MinusOne, "duplicate share");
            Assert.Equal(1, f.DaemonCalls);
            Assert.Single(f.Candidates.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "ReserveZanoCandidateAsync"));
            f.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.BlockRecordEmitted && s.IsBlockCandidate && s.Miner == "finder"));
            Assert.True(worker.IsAuthorized && f.Connection.IsAlive);
        }
    }

    [Fact]
    public async Task ZanoLostDaemonReplyKeepsOriginalReservedProof()
    {
        await using var f = await Fixture.Create(this, "Zano");
        using var cache = new ZanoProofCache { Difficulty = 2000 };
        f.InstallTemplate(new ZanoProofJob(cache));
        await f.Broadcast();
        await f.Flush();
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        worker.Miner = "finder";
        var job = worker.validJobs.Single();
        f.LoseSubmissionReply = true;
        // A failing height-zero RPC must not consume the one send attempt.
        f.GenesisReply = () => Task.FromResult<string>(null);
        var reserved = false;
        f.Candidates.ReserveZanoCandidateAsync(Arg.Any<Share>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Assert.Equal(0, f.DaemonCalls);
            var share = call.Arg<Share>();
            Assert.Equal("finder", share.Miner);
            Assert.NotNull(share.OrdinaryRewardPolicy);
            Assert.Contains(job.Id.StripHexPrefix(), share.TransactionConfirmationData);
            reserved = true;
            return new Miningcore.Persistence.Model.Block { Hash = share.BlockHash };
        });
        async Task<Share> Send() => await f.ZanoManager.SubmitShareAsync(f.Connection,
            new ZanoSubmitShareRequest { Nonce = "0000000000000001" }, job, default);
        var result = await Send();
        Assert.True(reserved && result.BlockRecordEmitted && result.IsBlockCandidate);
        Assert.Equal(0, f.GenesisCalls);
        Assert.Equal(1, f.DaemonCalls);
        Assert.Equal("duplicate share", (await Assert.ThrowsAsync<StratumException>(Send)).Message);
        Assert.Equal(1, f.DaemonCalls);
        Assert.Equal(ZanoJobManager.Submission.Rejected, ZanoJobManager.Outcome(new(null, new JsonRpcError(-7, "rejected", null))));
        Assert.Equal(ZanoJobManager.Submission.Unknown, ZanoJobManager.Outcome(new(new SubmitResponse())));
    }

    [Fact]
    public async Task ZanoCandidateSurvivesDisconnectAndShutdown()
    {
        foreach(var stage in new[] { "reservation", "committed", "submission", "shutdown" })
        {
            await using var f = await Fixture.Create(this, "Zano");
            using var cache = new ZanoProofCache { Difficulty = 2000 };
            f.InstallTemplate(new ZanoProofJob(cache));
            await f.Broadcast();
            await f.Flush();
            var worker = f.Connection.ContextAs<ZanoWorkerContext>();
            worker.Miner = "winner";
            var job = worker.validJobs.Single();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commits = 0;
            f.Candidates.ReserveZanoCandidateAsync(Arg.Any<Share>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var token = call.Arg<CancellationToken>();
                var share = call.Arg<Share>();
                Assert.Equal("winner", share.Miner);
                Assert.True(token.CanBeCanceled);
                if(stage == "committed") commits++;
                if(stage != "submission")
                {
                    entered.TrySetResult();
                    await resume.Task.WaitAsync(Timeout, token);
                }
                token.ThrowIfCancellationRequested();
                if(stage != "committed") commits++;
                return new Miningcore.Persistence.Model.Block { Hash = share.BlockHash };
            });
            if(stage == "submission")
                f.OnSubmission = () =>
                {
                    entered.TrySetResult();
                    resume.Task.Wait(Timeout);
                };
            const string nonce = "0000000000000001";
            await f.SendFrame(new JsonRpcRequest("mining.submit",
                new[] { "winner", job.Id, nonce, job.Id, new string('0', 64) }, 63));
            try
            {
                await entered.Task.WaitAsync(Timeout);
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var observed = f.RequestToken.Register(() => cancelled.TrySetResult());
                if(stage == "shutdown") f.StopHost(); else f.EndPeer();
                await cancelled.Task.WaitAsync(Timeout);
                Assert.Equal("duplicate share", (await Assert.ThrowsAsync<StratumException>(async () =>
                    await f.ZanoManager.SubmitShareAsync(f.Connection, new ZanoSubmitShareRequest { Nonce = nonce },
                        job, default))).Message);
            }
            finally { resume.TrySetResult(); }
            await f.WaitDisconnected();
            Assert.Equal(1, commits);
            Assert.Equal(1, f.DaemonCalls);
            f.ShareBus.Received(1).SendMessage(Arg.Is<Share>(s => s.BlockRecordEmitted && s.Miner == "winner" && s.IsBlockCandidate));
        }
    }

    [Fact]
    public async Task ZanoReservationFailureCannotReachDaemon()
    {
        foreach(var failure in new Exception[] { new IOException("storage unavailable"),
            new InvalidDataException("denied"), new OperationCanceledException(),
            new TransactionCommitOutcomeUncertainException("unknown outcome", new IOException()) })
        {
            await using var f = await Fixture.Create(this, "Zano");
            using var cache = new ZanoProofCache { Difficulty = 2000 };
            f.InstallTemplate(new ZanoProofJob(cache));
            await f.Broadcast();
            await f.Flush();
            var worker = f.Connection.ContextAs<ZanoWorkerContext>();
            worker.Miner = "finder";
            f.Candidates.ReserveZanoCandidateAsync(Arg.Any<Share>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<Miningcore.Persistence.Model.Block>(failure));
            async Task<Share> Send() => await f.ZanoManager.SubmitShareAsync(f.Connection,
                new ZanoSubmitShareRequest { Nonce = "0000000000000001" }, worker.validJobs.Single(), default);
            var count = ZanoJobManager.ReservationFailures(f.Pool.Config.Id);
            if(failure is IOException)
                f.ShareBus.When(x => x.SendMessage(Arg.Any<Miningcore.Notifications.Messages.AdminNotification>()))
                    .Do(_ => throw new InvalidOperationException("notification unavailable"));
            Assert.Same(failure, await Record.ExceptionAsync(Send));
            Assert.Equal(count + 1, ZanoJobManager.ReservationFailures(f.Pool.Config.Id));
            f.ShareBus.Received(1).SendMessage(Arg.Any<Miningcore.Notifications.Messages.AdminNotification>());
            Assert.Equal("duplicate share", (await Assert.ThrowsAsync<StratumException>(Send)).Message);
            Assert.Equal(0, f.DaemonCalls);
        }
    }

    [Fact]
    public async Task ZanoRacingCandidatesHaveOneSubmissionOwner()
    {
        await using var f = await Fixture.Create(this, "Zano");
        await using var peer = await Fixture.Create(this, "Zano", "peer");
        using var barrier = new Barrier(2);
        using var cache = new ZanoProofCache { Difficulty = 2000, Rendezvous = barrier };
        f.InstallTemplate(new ZanoProofJob(cache));
        SetField(peer.Pool, "manager", f.ZanoManager);
        await f.Broadcast();
        await f.Flush();
        await peer.Broadcast();
        await peer.Flush();
        async Task<bool> Send(Fixture miner)
        {
            var job = miner.Connection.ContextAs<ZanoWorkerContext>().validJobs.Single();
            try
            {
                var request = new ZanoSubmitShareRequest { Nonce = "0000000000000001" };
                return (await f.ZanoManager.SubmitShareAsync(miner.Connection, request, job, CancellationToken.None)).IsBlockCandidate;
            }
            catch(StratumException ex) when(ex.Message == "duplicate share") { return false; }
        }
        Assert.Single(await Task.WhenAll(Task.Run(() => Send(f)), Task.Run(() => Send(peer))), ok => ok);
        Assert.Equal(1, f.DaemonCalls);
    }
}
