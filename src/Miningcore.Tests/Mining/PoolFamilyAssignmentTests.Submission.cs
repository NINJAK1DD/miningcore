using System;
using System.Linq;
using System.Threading.Tasks;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Alephium;
using Miningcore.Blockchain.Conceal;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Native;
using Miningcore.Stratum;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Mining;

public partial class PoolFamilyAssignmentTests
{
    // Keep the actual chain-index, target, job lookup and duplicate checks.
    private sealed class ProofAlephiumJob : AlephiumJob
    {
        protected override void HashProof(ReadOnlySpan<byte> data, Span<byte> hash)
        {
            hash.Clear();
            hash[4] = 0x20; // difficulty ~32; chain pair (0,0)
        }
    }

    [Fact]
    public async Task AlephiumWireSubmissionCreditsOnlyOnce()
    {
        await using var f = await Fixture.Create(this, "Alephium");
        await f.PrepareFreshLogin("mining.authorize");
        await f.DispatchRequest(new JsonRpcRequest("mining.subscribe", new[] { "fixture" }, 0));
        f.AssertOneSuccess(0);
        var job = new ProofAlephiumJob();
        job.Init(new AlephiumBlockTemplate { JobId = "wire", Height = 101, ToGroup = 0, HeaderBlob = "aabb",
            TargetBlob = "0000000001" + new string('0', 54) });
        f.InstallTemplate(job);
        await f.DispatchLogin("mining.authorize", null, 1);
        f.AssertOneSuccess(1);
        var id = f.Messages.Last(m => (string)m["method"] == "mining.notify")["params"][0]["jobId"].Value<string>();
        await AssertSubmitOnce(f, "mining.submit", new { jobId = id, nonce = new string('1', 48) });
    }

    [LinuxNativeTheory]
    [InlineData("Conceal")]
    [InlineData("Cryptonote")]
    public async Task NativeWireSubmissionCreditsOnlyOnce(string family)
    {
        await using var f = await Fixture.Create(this, family);
        await f.PrepareFreshLogin("login");
        var conceal = family == "Conceal";
        if(conceal)
            ((ConcealCoinTemplate) f.Pool.Config.Template).Hash = CryptonightHashType.CryptonightCCX;
        else
            ((CryptonoteCoinTemplate) f.Pool.Config.Template).Hash = CryptonightHashType.Cryptonight0;
        f.SetCandidateCeiling(1000);
        await f.DispatchLogin("login", null, 1);
        f.AssertOneSuccess(1);
        var issued = f.Messages.Single(m => (int?)m["id"] == 1)["result"]["job"];
        var blob = issued["blob"].Value<string>().HexToByteArray();
        var hash = new byte[32];
        for(uint nonce = 0; nonce < 1000; nonce++)
        {
            var bytes = BitConverter.GetBytes(nonce);
            bytes.CopyTo(blob, ConcealConstants.BlobNonceOffset);
            Cryptonight.CryptonightHash(blob, hash, conceal ? Cryptonight.Algorithm.CN_CCX : Cryptonight.Algorithm.CN_0, 101);
            var high = BitConverter.ToUInt64(hash, 24);
            if(high >= ulong.MaxValue / 10 || high <= ulong.MaxValue / 900)
                continue;
            await AssertSubmitOnce(f, "submit", new { id = f.Connection.ConnectionId, job_id = (string)issued["job_id"],
                nonce = bytes.ToHexString(), result = hash.ToHexString() });
            return;
        }
        throw new InvalidOperationException("No ordinary fixture proof found");
    }

    private static async Task AssertSubmitOnce(Fixture f, string method, object parameters)
    {
        var worker = f.Connection.Context;
        Assert.Equal(10, worker.Difficulty);
        await f.DispatchRequest(new JsonRpcRequest(method, parameters, 2));
        f.AssertOneSuccess(2);
        Assert.Equal(1, worker.Stats.ValidShares);
        Assert.NotNull(worker.VarDiff.LastUpdate);
        await f.DispatchRequest(new JsonRpcRequest(method, parameters, 3));
        var alephium = method == AlephiumStratumMethods.SubmitShare;
        f.AssertError(3, alephium ? (StratumError) AlephiumStratumError.DuplicatedShare : StratumError.MinusOne,
            "duplicate share");
        Assert.Equal(1, worker.Stats.InvalidShares);
        Assert.Equal(1, worker.Stats.ValidShares);
        await f.DispatchRequest(alephium
            ? new JsonRpcRequest(AlephiumStratumMethods.Noop, Array.Empty<object>(), 4)
            : new JsonRpcRequest("getjob", new { id = f.Connection.ConnectionId }, 4));
        f.AssertOneSuccess(4);
        Assert.True(worker.IsAuthorized && f.Connection.IsAlive);
        f.ShareBus.Received(1).SendMessage(Arg.Any<Share>());
        f.ShareBus.Received().SendMessage(Arg.Is<Share>(s => s.Difficulty == 10 && !s.IsBlockCandidate));
    }
}
