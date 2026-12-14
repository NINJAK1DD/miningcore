using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Dapper;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Zano;
using Miningcore.Blockchain.Zano.DaemonRequests;
using Miningcore.Blockchain.Zano.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Stratum;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;
using Database = Miningcore.Tests.Util.Postgres.WalletControlTestDatabase;
using ZanoCache = Miningcore.Crypto.Hashing.Progpow.ProgpowZ.Cache;

namespace Miningcore.Tests.Mining;

public partial class PoolFamilyAssignmentTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper output;

    public PoolFamilyAssignmentTests(Xunit.Abstractions.ITestOutputHelper output) => this.output = output;

    private sealed class ZanoGpuFactAttribute : ZanoTestnetFactAttribute
    {
        public ZanoGpuFactAttribute()
        {
            if(Environment.GetEnvironmentVariable("MININGCORE_ZANO_GPU_LAB") != "1")
                Skip = "Requires the isolated WSL2 Zano GPU lab";
        }
    }

    // Inspect the same native commitment without allocating a worker job
    // (PrepareWorkerJob advances the live template's extranonce).
    private sealed class GpuJob(GetBlockTemplateResponse template, PoolConfig pool, ClusterConfig cluster, ZanoCache cache)
        : ZanoJob(template, new byte[4], (ZanoCoinTemplate)pool.Template, pool, cluster, template.PreviousBlockhash, cache)
    {
        public string Header => EncodeBlob(0).ToHexString(true);
        public string Target(int difficulty) => EncodeTarget(difficulty);
    }

    private readonly record struct GpuProof(string Header, ulong Nonce)
    {
        public static string Hex(JToken token, int width)
        {
            Assert.Equal(JTokenType.String, token.Type);
            var text = ((string)token).StripHexPrefix();
            Assert.True(ProofHex.IsExact(text, width));
            return text.ToLowerInvariant();
        }

        public static GpuProof Read(JToken fields) => new(Hex(fields[1], 64),
            ulong.Parse(Hex(fields[0], 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
    }

    private enum GpuReply { Success, Expired, Duplicate }

    private sealed class GpuSession
    {
        private readonly HashSet<string> retired = new();
        private readonly HashSet<GpuProof> seen = new();
        public int Stale { get; private set; }
        public int Repeated { get; private set; }

        public void Retire(GpuProof proof) => retired.Add(proof.Header);

        public GpuReply Observe(GpuProof proof)
        {
            if(retired.Contains(proof.Header))
            {
                Stale++;
                return GpuReply.Expired;
            }
            if(seen.Add(proof)) return GpuReply.Success;
            Repeated++;
            return GpuReply.Duplicate;
        }
    }

    private static void CheckGpuReply(JObject response, GpuReply expected)
    {
        if(expected == GpuReply.Success)
        {
            Assert.True(response["error"]?.Type is null or JTokenType.Null,
                (string)response["error"]?["message"]);
            return;
        }
        var expired = expected == GpuReply.Expired;
        Assert.Equal((int)(expired ? StratumError.JobNotFound : StratumError.MinusOne), (int)response["error"]["code"]);
        Assert.Equal(expired ? "block expired" : "duplicate share", (string)response["error"]["message"]);
    }

    private static async Task RunBridgeAsync(ProcessStartInfo start, Func<Process, Task> collect, TimeSpan grace)
    {
        using var gpu = Process.Start(start);
        try
        {
            await collect(gpu);
            using var drain = new CancellationTokenSource(grace);
            gpu.StandardInput.Close();
            // The producer may still have queued work. Drain the bounded pipe
            // so that it cannot block while processing our shutdown request.
            await gpu.StandardOutput.BaseStream.CopyToAsync(Stream.Null, drain.Token);
            await gpu.WaitForExitAsync(drain.Token);
            if(gpu.ExitCode != 0)
                throw new InvalidDataException($"GPU bridge exited with status {gpu.ExitCode}");
        }
        catch
        {
            try
            {
                if(!gpu.HasExited) gpu.Kill(entireProcessTree: true);
                await gpu.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch(Exception) { /* Do not replace the original qualification failure. */ }
            throw;
        }
    }

    private static bool ExactCredits(IReadOnlyList<(string Pool, string Finder, long Height)> expected,
        IEnumerable<(string Pool, string Finder, long Height, double Credit, double Network)> rows) =>
        expected.Select(x => (x.Pool, x.Finder, x.Height, 1d, 1d)).SequenceEqual(rows);

    [Fact]
    public void ZanoGpuEvidence_RejectsOffsettingDuplicatesAndWrongTerms()
    {
        (string, string, long)[] expected = [("pool", "alice", 1081), ("pool", "alice", 1082)];
        var first = ("pool", "alice", 1081L, 1d, 1d);
        Assert.True(ExactCredits(expected, [first, ("pool", "alice", 1082, 1, 1)]));
        Assert.False(ExactCredits(expected, [first, first]));
        Assert.False(ExactCredits(expected, [first, ("pool", "bob", 1082, 1, 1)]));
        Assert.False(ExactCredits(expected, [first, ("other", "alice", 1082, 1, 1)]));
        Assert.False(ExactCredits(expected, [first, ("pool", "alice", 1082, 2, 1)]));
        Assert.False(ExactCredits(expected, [first, ("pool", "alice", 1082, 1, 2)]));
    }

    [Fact]
    public void ZanoGpuEvidence_CanonicalizesLiveDuplicatesAndSeparatesExpiredProofs()
    {
        var session = new GpuSession();
        var proof = GpuProof.Read(new JArray("0XFFFFFFFFFFFFFFFF", new string('A', 64)));
        var repeat = GpuProof.Read(new JArray("ffffffffffffffff", "0x" + new string('a', 64)));
        Assert.Equal(ulong.MaxValue, proof.Nonce);
        Assert.Equal(GpuReply.Success, session.Observe(proof));
        Assert.Equal(GpuReply.Duplicate, session.Observe(repeat));
        CheckGpuReply(JObject.Parse("""{"error":{"code":-1,"message":"duplicate share"}}"""), GpuReply.Duplicate);
        session.Retire(proof);
        Assert.Equal(GpuReply.Expired, session.Observe(repeat));
        Assert.Equal(GpuReply.Success, session.Observe(proof with { Header = new string('b', 64) }));
        Assert.Equal(1, session.Repeated);
        Assert.Equal(1, session.Stale);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(124)]
    [InlineData(137)]
    [InlineData(-1)]
    [InlineData(-2)]
    public async Task ZanoGpuEvidence_ChecksExitAfterFourthProof(int status)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "Miningcore.Tests.ProcessHost.dll"),
                "gpu-bridge-probe", status.ToString(CultureInfo.InvariantCulture) },
        };
        var original = new InvalidDataException("original failure");
        var collected = 0;
        var error = await Record.ExceptionAsync(() => RunBridgeAsync(start, async gpu =>
        {
            for(; collected < 4; collected++)
                Assert.Equal("proof", await gpu.StandardOutput.ReadLineAsync().WaitAsync(Timeout));
            if(status == -2) throw original;
        }, status < 0 ? TimeSpan.FromMilliseconds(200) : Timeout));
        Assert.Equal(4, collected);
        if(status == 0) Assert.Null(error);
        else if(status == -2) Assert.Same(original, error);
        else if(status == -1) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.Contains($"status {status}", Assert.IsType<InvalidDataException>(error).Message);
    }

    [ZanoGpuFact]
    public async Task ZanoGpuMiner_RecordsCanonicalProofsOncePerFinder()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = limit.Token;
        var manifest = Environment.GetEnvironmentVariable("MININGCORE_ZANO_LAB");
        var fixture = JObject.Parse(await File.ReadAllTextAsync(manifest, ct))["zano"];
        Assert.Equal(1080, (int)fixture["height"]);
        var logger = LogManager.GetLogger("zano-gpu");
        using var cache = new ZanoCache(0);
        await cache.GenerateAsync(logger, ct);
        await using var db = await Database.Create();
        var mapper = container.Resolve<IMapper>();
        var blocks = new BlockRepository(mapper);
        var proofs = new HashSet<GpuProof>();
        var evidence = new List<string>();
        var credits = new List<(string Pool, string Finder, long Height)>();
        var height = 1080u;
        const int rounds = 4;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while(root != null && !File.Exists(Path.Combine(root.FullName, "Miningcore.Tests.csproj")))
            root = root.Parent;
        Assert.NotNull(root);
        var bridge = Path.GetFullPath(Path.Combine(root.FullName, "../../scripts/test-lab/zano-rigel.sh"));
        Assert.True(File.Exists(bridge));
        foreach(var key in new[] { "recipient", "secondIntegrated" })
        {
            var finder = (string)fixture[key];
            await using var f = await Fixture.Create(this, "Zano");
            var rpc = ConfigureZanoTestnet(f, fixture);
            var cfg = f.Pool.Config;
            cfg.Enabled = true;
            var cluster = new ClusterConfig { Pools = [cfg] };
            using var recorder = new ShareRecorder(db.Factory, mapper, jsonSerializerSettings,
                new ShareRepository(mapper), blocks, cluster, new MessageBus());
            f.Candidates.ReserveZanoCandidateAsync(Arg.Any<Share>(), Arg.Any<CancellationToken>()).Returns(c =>
                recorder.ReserveZanoCandidateAsync(c.Arg<Share>(), c.Arg<CancellationToken>()));

            async Task<GpuJob> Next()
            {
                var response = await f.ZanoManager.GetBlockTemplateAsync(ct);
                Assert.Null(response.Error);
                var template = response.Response;
                Assert.Equal(++height, template.Height);
                Assert.Equal(1, template.Difficulty);
                var job = new GpuJob(template, cfg, cluster, cache);
                f.ZanoManager.VerifyWorkDomain(job);
                f.InstallTemplate(job);
                return job;
            }

            var current = await Next();
            var session = new GpuSession();
            var stream = f.OpenMinerStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var start = new ProcessStartInfo("/bin/bash")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { bridge, finder },
            };
            start.Environment.Clear();
            start.Environment["PATH"] = "/usr/bin:/bin";
            await RunBridgeAsync(start, async gpu =>
            {
                async Task<JObject> ForwardReply(GpuReply expected = GpuReply.Success)
                {
                    var reply = await reader.ReadLineAsync(ct);
                    Assert.NotNull(reply);
                    var response = JObject.Parse(reply);
                    CheckGpuReply(response, expected);
                    await gpu.StandardInput.WriteLineAsync(reply.AsMemory(), ct);
                    return response;
                }

                const int initial = 33554432;
                var accepted = 0;
                var issued = false;
                Task<string> buffered = null;
                while(accepted < rounds)
                {
                    var line = await (buffered ?? gpu.StandardOutput.ReadLineAsync(ct).AsTask());
                    buffered = null;
                    Assert.NotNull(line);
                    var request = JObject.Parse(line);
                    var method = (string)request["method"];
                    Assert.Contains(method, new[] { "eth_submitLogin", "eth_getWork", "eth_submitWork", "eth_submitHashrate" });
                    var proof = method == "eth_submitWork" ? GpuProof.Read(request["params"]) : default;
                    var expected = method == "eth_submitWork" ? session.Observe(proof) : GpuReply.Success;
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                    var reply = await ForwardReply(expected);
                    Assert.Equal((int)request["id"], (int)reply["id"]);
                    if(expected != GpuReply.Success)
                        continue;
                    if(method == "eth_getWork" && !issued)
                    {
                        var header = (string)reply["result"][0];
                        Assert.Equal(current.Header, header);
                        Assert.Equal(current.Target(initial), (string)reply["result"][2]);
                        // Publish in both directions on the very same header.
                        foreach(var diff in new[] { initial * 2, initial })
                        {
                            f.Connection.Context.EnqueueNewDifficulty(diff, DifficultyOrigin.Static);
                            await f.Broadcast();
                            var pushed = (await ForwardReply())["result"];
                            Assert.Equal(header, (string)pushed[0]);
                            Assert.Equal(current.Target(diff), (string)pushed[2]);
                        }
                        issued = true;
                    }
                    if(method != "eth_submitWork")
                        continue;

                    Assert.True(issued);
                    Assert.Equal("OK", (string)reply["result"]["status"]);
                    Assert.Equal(current.Header.StripHexPrefix(), proof.Header);
                    Assert.True(proofs.Add(proof));
                    // The private network accepts difficulty one. Independently
                    // require the GPU to have solved the much harder wire target.
                    Assert.True(cache.Compute(logger, (int)height, proof.Header.HexToByteArray(),
                        proof.Nonce, out var mix, out var hash));
                    Assert.Equal(mix.ToHexString(), GpuProof.Hex(request["params"][2], 64));
                    Assert.True(hash.AsSpan().SequenceCompareTo(current.Target(initial).StripHexPrefix().HexToByteArray()) <= 0);

                    // Replay before refreshing the tip, not against an expired job.
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                    var duplicate = JObject.Parse(await reader.ReadLineAsync(ct));
                    CheckGpuReply(duplicate, GpuReply.Duplicate);
                    if(accepted + 1 < rounds)
                        buffered = gpu.StandardOutput.ReadLineAsync(ct).AsTask();
                    var share = Assert.Single(f.ShareBus.ReceivedCalls()
                        .SelectMany(c => c.GetArguments().OfType<Share>()).Where(s => s.BlockHeight == height));
                    Assert.True(share.IsBlockCandidate && share.BlockRecordEmitted);
                    Assert.Equal(finder, share.Miner);
                    Assert.Equal(1d, share.Difficulty);
                    await recorder.PersistSharesCoreAsync([share]);
                    credits.Add((cfg.Id, finder, height));
                    // Compare the entire disposable ledger, including earlier
                    // heights and the other finder, without printing addresses.
                    var rows = await db.Admin.QueryAsync<(string, string, long, double, double)>(
                        "SELECT poolid, miner, blockheight, difficulty, networkdifficulty FROM shares ORDER BY blockheight");
                    Assert.True(ExactCredits(credits, rows));
                    var canonical = await rpc.ExecuteAsync<JToken>(logger, ZanoCommands.GetBlockHeaderByHeight,
                        ct, new GetBlockHeaderByHeightRequest { Height = height });
                    Assert.Null(canonical.Error);
                    var row = Assert.Single((await blocks.GetPendingBlocksForPoolAsync(db.Admin, cfg.Id))
                        .Where(b => b.BlockHeight == height));
                    Assert.Equal(finder, row.Miner);
                    Assert.Equal(share.BlockHash, (string)canonical.Response["block_header"]["hash"]);
                    Assert.Equal(share.BlockHash, row.Hash);
                    Assert.Equal($"zano-v1:{proof.Header}:{proof.Nonce:x16}:{row.Hash}", row.TransactionConfirmationData);
                    Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, row, canonical.Response));
                    if(++accepted < rounds)
                    {
                        // A miner can resend while persistence and header checks
                        // run. Process already buffered live repeats before retiring
                        // this header. A different nonce waits for the new tip.
                        while(buffered.IsCompletedSuccessfully)
                        {
                            var pending = await buffered;
                            Assert.NotNull(pending);
                            var next = JObject.Parse(pending);
                            if((string)next["method"] != "eth_submitWork" || GpuProof.Read(next["params"]) != proof)
                                break;
                            await writer.WriteLineAsync(pending.AsMemory(), ct);
                            var response = await ForwardReply(session.Observe(proof));
                            Assert.Equal((int)next["id"], (int)response["id"]);
                            buffered = gpu.StandardOutput.ReadLineAsync(ct).AsTask();
                        }
                        session.Retire(proof);
                        current = await Next();
                        await f.Broadcast();
                        Assert.Equal(current.Header, (string)(await ForwardReply())["result"][0]);
                    }
                }
                Assert.Equal(rounds, f.Candidates.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "ReserveZanoCandidateAsync"));
                f.ShareBus.Received(rounds).SendMessage(Arg.Any<Share>());
                Assert.Equal(rounds, await db.Admin.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM shares WHERE poolid=@id AND miner=@finder AND difficulty=1",
                    new { id = cfg.Id, finder }));
            }, TimeSpan.FromSeconds(6));
            evidence.Add($"{key}: GPU submissions={rounds + session.Stale + session.Repeated}, repeated={session.Repeated}, stale={session.Stale}, canonical={rounds}, injected duplicates refused={rounds}, shutdown=clean");
        }
        Assert.Equal(2 * rounds, proofs.Count);
        Assert.Equal(proofs.Count, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks"));
        Assert.Equal(proofs.Count, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares"));
        ct.ThrowIfCancellationRequested();
        foreach(var result in evidence) output.WriteLine(result);
    }
}
