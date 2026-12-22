using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain.Alephium;
using Miningcore.Blockchain.Conceal;
using Miningcore.Blockchain.Cryptonote;
using Miningcore.Blockchain.Zano;
using Miningcore.JsonRpc;
using Miningcore.Mining;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Miningcore.Tests.Mining;

public partial class PoolFamilyAssignmentTests
{
    [Fact]
    public Task AlephiumAssignmentPinsTemplateThroughRetarget() => ExerciseTemplateBinding("Alephium", "mining.authorize");

    [LinuxNativeTheory]
    [InlineData("Cryptonote", "login")]
    [InlineData("Conceal", "login")]
    [InlineData("Zano", "login")]
    [InlineData("Zano", "eth_submitLogin")]
    [InlineData("Zano", "mining.authorize")]
    public Task NativeAssignmentPinsTemplateThroughRetarget(string family, string method) =>
        ExerciseTemplateBinding(family, method);

    private async Task ExerciseTemplateBinding(string family, string method)
    {
        await using var f = await Fixture.Create(this, family);
        var worker = f.Connection.Context;
        var v1 = family == "Zano" && method != "mining.authorize";
        var shortTarget = family is "Conceal" or "Cryptonote";
        await f.PrepareFreshLogin(method);
        var original = worker.AfterApplyPendingDifficulty;
        var selected = f.SetCandidateCeiling(8);
        var applied = 0;
        worker.AfterApplyPendingDifficulty = () =>
        {
            original?.Invoke();
            Assert.Equal(0, worker.AssignmentGate.CurrentCount);
            applied++;
            f.SetCandidateCeiling(6);
        };

        // Advance the manager after the ceiling was applied, before encoding.
        await f.DispatchLogin(method, null, 1);
        f.AssertOneSuccess(1);
        if(v1)
        {
            Assert.Equal(0, applied);
            Assert.Empty(((ZanoWorkerContext) worker).validJobs);
            await f.DispatchRequest(new JsonRpcRequest(method == "login" ? "getjob" : "eth_getWork",
                Array.Empty<object>(), 2));
            f.AssertOneSuccess(2);
        }
        Assert.Equal(1, applied);
        var first = AssertIssued(f, selected, 8);
        if(shortTarget)
        {
            selected = f.SetCandidateCeiling(7);
            await f.DispatchRequest(new JsonRpcRequest("getjob", new JObject { ["id"] = f.Connection.ConnectionId }, 2));
            f.AssertOneSuccess(2);
            AssertIssued(f, selected, 7);
        }

        // Real share-rate calculation: swap at the clock read, after the
        // maximum was selected but before the new difficulty is calculated.
        worker.AfterApplyPendingDifficulty = original;
        selected = f.SetCandidateCeiling(6);
        // Also cover the window *before* CalculateVarDiff receives its maximum.
        // Re-reading the manager there would produce 4 instead of 6.
        if(family == "Zano") f.SwapAfterZanoRead(4);
        f.Time.Block = true;
        var share = Task.Run(() => (Task) Invoke(f.Pool, "UpdateVarDiffAsync", f.Connection, false, CancellationToken.None));
        try
        {
            await f.Time.Entered.Task.WaitAsync(Timeout);
            Assert.Equal(0, worker.AssignmentGate.CurrentCount);
            f.SetCandidateCeiling(4);
        }
        finally
        {
            f.Time.Block = false;
            f.Time.Release.Set();
        }
        await share.WaitAsync(Timeout);
        await f.Flush();
        AssertIssued(f, selected, 6);
        Assert.Equal(8d, worker.ValidateShareDifficulty(8, false, first));

        async Task Issue(int limit, int next, Func<Task> publish)
        {
            var source = f.SetCandidateCeiling(limit);
            var count = 0;
            worker.AfterApplyPendingDifficulty = () =>
            {
                original?.Invoke();
                Assert.Equal(0, worker.AssignmentGate.CurrentCount);
                count++;
                f.SetCandidateCeiling(next);
            };
            await publish();
            await f.Flush();
            Assert.Equal(1, count);
            AssertIssued(f, source, limit);
            worker.AfterApplyPendingDifficulty = original;
        }

        f.Time.Timestamp += TimeSpan.FromSeconds(6).Ticks;
        await Issue(4, 3, f.Idle);
        await Issue(3, 2, f.Broadcast);
        var final = f.SetCandidateCeiling(2);
        await f.Broadcast();
        await f.Flush();
        AssertIssued(f, final, 2);

        // A device floor is not lowered to fit the chain. Even if the next
        // template is compatible, the warning and credit cap belong to this one.
        worker.SetDifficulty(5, DifficultyOrigin.Device);
        worker.SetDifficulty(9);
        var belowFloor = f.SetCandidateCeiling(2);
        worker.AfterApplyPendingDifficulty = () =>
        {
            original?.Invoke();
            f.SetCandidateCeiling(100);
        };
        await f.Broadcast();
        await f.Flush();
        worker.AfterApplyPendingDifficulty = original;
        AssertIssued(f, belowFloor, 5, 2);
        Assert.Contains(f.Warnings.Logs, line => line.Contains("VarDiff floor 5 is incompatible with candidate target 2"));

        // A missing source cannot consume a queued change or publish null work.
        f.RemoveTemplateForFault();
        worker.EnqueueNewDifficulty(9);
        var count = f.Messages.Count;
        await f.Broadcast();
        await f.Flush();
        Assert.Equal(count + 1, f.Messages.Count); // only the flush fence
        Assert.Equal(5, worker.Difficulty);
        Assert.True(worker.HasPendingDifficulty);
        if(shortTarget || v1)
        {
            Task Poll(int id) => f.DispatchRequest(new JsonRpcRequest(
                method == "eth_submitLogin" ? "eth_getWork" : "getjob",
                shortTarget ? new JObject { ["id"] = f.Connection.ConnectionId } : Array.Empty<object>(), id));
            await Poll(31);
            f.AssertError(31, Miningcore.Stratum.StratumError.MinusOne, "work temporarily unavailable");
            Assert.True(worker.IsAuthorized && worker.HasPendingDifficulty);
            Assert.Equal(5, worker.Difficulty);
            var recovered = f.SetCandidateCeiling(12);
            await Poll(32);
            f.AssertOneSuccess(32);
            AssertIssued(f, recovered, 9);
            Assert.False(worker.HasPendingDifficulty);
        }
        Assert.Equal(1, worker.AssignmentGate.CurrentCount);
        Assert.Empty(f.Errors.Logs);
    }

    private static object AssertIssued(Fixture f, object source, int difficulty, int? candidateCredit = null)
    {
        var worker = f.Connection.Context;
        Assert.Null(worker.SelectedCandidateLimit);
        Assert.Equal(difficulty, worker.Difficulty);
        var wire = f.Messages.Where(m => m["method"]?.Value<string>() != "test.assignment.fence").ToArray();
        var last = wire[^1];
        object key;
        if(worker is AlephiumWorkerContext alephium)
        {
            Assert.Equal("mining.notify", last["method"].Value<string>());
            Assert.Equal(difficulty, wire[^2]["params"][0].Value<double>());
            var job = alephium.validJobs.Last();
            Assert.Same(source, job.SourceTemplate);
            Assert.Equal(job.JobId, last["params"][0]["jobId"].Value<string>());
            Assert.Equal(AlephiumUtils.EncodeTarget(difficulty), last["params"][0]["targetBlob"].Value<string>());
            key = job;
        }
        else
        {
            // Independent calculation of the protocol's 255-scaled quotient.
            var target = CryptonoteConstants.Diff1b / (difficulty * 255) * 255;
            if(worker is ZanoWorkerContext zano)
            {
                var job = zano.validJobs.Last();
                Assert.Same(source, job.DifficultyTemplate);
                Assert.Equal(1u, job.ExtraNonce); // first issuance from this fresh template
                Assert.Equal(difficulty, job.Difficulty);
                var work = zano.ProtocolVersion == 1 ? last["result"] : last["params"];
                if(zano.ProtocolVersion == 2)
                {
                    Assert.Equal("mining.set_difficulty", wire[^2]["method"].Value<string>());
                    Assert.Equal(difficulty, wire[^2]["params"][0].Value<double>());
                    Assert.Equal("mining.notify", last["method"].Value<string>());
                }
                Assert.Equal(job.Id, work[0].Value<string>());
                Assert.Equal("0x" + target.ToString("x").PadLeft(64, '0'), work[2].Value<string>());
                key = (source, job.ExtraNonce);
            }
            else
            {
                var (template, nonce, id, issued) = worker is CryptonoteWorkerContext cn
                    ? Identity(cn.validJobs.Last()) : IdentityConceal(((ConcealWorkerContext)worker).validJobs.Last());
                Assert.Same(source, template);
                Assert.Equal(1u, nonce);
                Assert.Equal(difficulty, issued);
                var work = last["params"] ?? last["result"]?["job"] ?? last["result"];
                Assert.Equal(id, work["job_id"].Value<string>());
                Assert.False(string.IsNullOrEmpty(work["blob"].Value<string>()));
                var bytes = target.ToByteArray(isUnsigned: true, isBigEndian: true);
                Assert.Equal(Convert.ToHexStringLower(bytes.Take(4).Reverse().ToArray()), work["target"].Value<string>());
                key = (source, nonce);
            }
        }
        Assert.Equal(difficulty, worker.ValidateShareDifficulty(difficulty, false, key));
        Assert.Equal(candidateCredit ?? difficulty, worker.ValidateShareDifficulty(difficulty, true, key));
        return key;

        static (object, uint, string, double) Identity(CryptonoteWorkerJob job) =>
            (job.DifficultyTemplate, job.ExtraNonce, job.Id, job.Difficulty);
        static (object, uint, string, double) IdentityConceal(ConcealWorkerJob job) =>
            (job.DifficultyTemplate, job.ExtraNonce, job.Id, job.Difficulty);
    }
}
