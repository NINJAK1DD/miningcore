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
    private sealed class ZanoProofCache : IProgpowCache
    {
        public byte[] SeedHash { get; set; } = new byte[32];
        internal int Difficulty = 64;
        internal Barrier Rendezvous;
        public bool Compute(ILogger log, int height, byte[] header, ulong nonce, out byte[] mix, out byte[] result)
        {
            if(Rendezvous != null && !Rendezvous.SignalAndWait(Timeout))
                throw new TimeoutException();
            mix = new byte[32];
            result = new byte[32];
            var value = (ZanoConstants.Diff1b / Difficulty).ToByteArray(true, true);
            value.CopyTo(result, 32 - value.Length);
            return true;
        }
        public void Dispose() { }
    }

    private sealed class ZanoProofJob(ZanoProofCache cache) : ZanoJob(
        new GetBlockTemplateResponse { Blob = "00", Difficulty = 1000, Height = 101, SeedHash = new string('0', 64) },
        new byte[4], new ZanoCoinTemplate { ShareMultiplier = 1 }, new PoolConfig(), new ClusterConfig(), "prev", cache)
    {
        protected override byte[] EncodeBlob(uint nonce) => Enumerable.Repeat((byte) 0xab, 32).ToArray();
        protected override byte[] SerializeSubmittedBlock(ulong nonce) => BitConverter.GetBytes(nonce);
        protected override void ComputeBlockId(byte[] block, byte[] hash) => block.CopyTo(hash, 0);
    }

    [LinuxNativeTheory]
    [InlineData("login")]
    [InlineData("eth_submitLogin")]
    [InlineData("mining.authorize")]
    public async Task ZanoWireRejectsMalformedAndCreditsOnceAcrossReissues(string method)
    {
        await using var f = await Fixture.Create(this, "Zano");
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
        Assert.Throws<InvalidDataException>(job.ValidateHeader);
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
    public async Task ZanoRacingCandidatesHaveOneSubmissionOwner()
    {
        await using var f = await Fixture.Create(this, "Zano");
        using var barrier = new Barrier(2);
        using var cache = new ZanoProofCache { Difficulty = 2000, Rendezvous = barrier };
        f.InstallTemplate(new ZanoProofJob(cache));
        await f.Broadcast();
        await f.Flush();
        var worker = f.Connection.ContextAs<ZanoWorkerContext>();
        var job = worker.validJobs.Single();
        async Task<bool> Send()
        {
            try
            {
                var request = new ZanoSubmitShareRequest { Nonce = "0000000000000001" };
                return (await f.ZanoManager.SubmitShareAsync(f.Connection, request, job, CancellationToken.None)).IsBlockCandidate;
            }
            catch(StratumException ex) when(ex.Message == "duplicate share") { return false; }
        }
        Assert.Single(await Task.WhenAll(Task.Run(Send), Task.Run(Send)), ok => ok);
        Assert.Equal(1, f.DaemonCalls);
    }
}
