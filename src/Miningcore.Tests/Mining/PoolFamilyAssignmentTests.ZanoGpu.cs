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
using Block = Miningcore.Persistence.Model.Block;
using BlockStatus = Miningcore.Persistence.Model.BlockStatus;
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
        public byte[] BlockForNonce(ulong nonce) => SerializeSubmittedBlock(nonce);
        public byte[] ReadTarget(JToken result, int difficulty) =>
            ReadAdvertisedTarget(result, Header, "0x" + BlockTemplate.SeedHash.ToLowerInvariant(), BlockTemplate.Height, difficulty);
    }

    private const int InitialGpuDifficulty = 33554432;
    // Independent wire vectors: floor((2^256 - 1) / (255 * difficulty)) * 255,
    // encoded as 32 big-endian bytes. Do not derive expectations from EncodeTarget.
    private const string InitialGpuTarget = "0x0000007fffffffffffffffffffffffffffffffffffffffffffffffffffffff80";
    private const string RaisedGpuTarget = "0x0000003fffffffffffffffffffffffffffffffffffffffffffffffffffffffc0";

    private static byte[] ReadAdvertisedTarget(JToken result, string header, string seed, uint height, int difficulty)
    {
        var target = difficulty switch
        {
            InitialGpuDifficulty => InitialGpuTarget,
            InitialGpuDifficulty * 2 => RaisedGpuTarget,
            _ => throw new ArgumentOutOfRangeException(nameof(difficulty))
        };
        if(result is not JArray { Count: 4 } work || work.Any(x => x.Type != JTokenType.String) ||
            (string)work[0] != header || (string)work[1] != seed || (string)work[3] != $"0x{height:x16}")
            throw new InvalidDataException("Unexpected GPU work assignment");
        var advertised = (string)work[2];
        if(advertised != target)
            throw new InvalidDataException("Unexpected advertised GPU target");
        return Convert.FromHexString(advertised.AsSpan(2));
    }

    [Fact]
    public void ZanoGpuEvidence_RejectsRetainedRaisedTargetOnNewWork()
    {
        var header = "0x" + new string('a', 64);
        var seed = "0x" + new string('0', 64);
        var work = new JArray(header, seed, RaisedGpuTarget, "0x000000000000043a");
        Assert.Equal(RaisedGpuTarget, ReadAdvertisedTarget(work, header, seed, 1082, InitialGpuDifficulty * 2).ToHexString(true));
        Assert.Throws<InvalidDataException>(() => ReadAdvertisedTarget(work, header, seed, 1082, InitialGpuDifficulty));
        work[2] = InitialGpuTarget;
        Assert.Equal(InitialGpuTarget, ReadAdvertisedTarget(work, header, seed, 1082, InitialGpuDifficulty).ToHexString(true));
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

    private static string DescribeGpuError(JToken error)
    {
        if(error is not JObject obj)
            return $"error type {error.Type}";

        // Keep arbitrary RPC data and messages containing miner input out of the TRX.
        var code = obj["code"] is JValue { Value: int or long } number ? number.ToString() : "unknown";
        var message = obj["message"] is JValue { Value: string text } ? text : null;
        var reason = message switch
        {
            "duplicate share" or "block expired" or "invalid jobid" or "malformed nonce" or "bad hash" or
            "low difficulty share" or "low difficulty or expired assignment" or "stale difficulty assignment" or
            "missing request id" or "invalid request" or "invalid login" or "missing login" or "unauthorized" or
            "protocol mismatch" or "work temporarily unavailable" or "Too many difficulty requests; retry later" => message,
            _ => "unrecognized or missing message"
        };
        return $"code {code}: {reason}";
    }

    private static void CheckGpuReply(JObject response, GpuReply expected, JObject request)
    {
        // Only unsolicited work pushes lack a corresponding request.
        if(request != null && (request["id"]?.Type is not (JTokenType.Integer or JTokenType.String) ||
            !JToken.DeepEquals(request["id"], response["id"])))
            throw new InvalidDataException("Missing or mismatched GPU response ID " +
                $"(request: {request["id"]?.Type.ToString() ?? "missing"}, response: {response["id"]?.Type.ToString() ?? "missing"})");

        var error = response["error"];
        if(expected == GpuReply.Success)
        {
            if(error?.Type is not (null or JTokenType.Null))
                throw new InvalidDataException($"Unexpected GPU response error ({DescribeGpuError(error)})");
            return;
        }
        var failure = Assert.IsType<JObject>(error);
        var expired = expected == GpuReply.Expired;
        Assert.Equal((int)(expired ? StratumError.JobNotFound : StratumError.MinusOne), (int)failure["code"]);
        Assert.Equal(expired ? "block expired" : "duplicate share", (string)failure["message"]);
    }

    [Fact]
    public void ZanoGpuEvidence_AcceptsOnlyMissingOrNullErrorOnSuccess()
    {
        var request = new JObject { ["id"] = 1 };
        var reply = JObject.Parse("""{"id":1,"result":true}""");
        CheckGpuReply(reply, GpuReply.Success, request);
        reply["error"] = JValue.CreateNull();
        CheckGpuReply(reply, GpuReply.Success, request);
        reply["error"] = "null";
        Assert.Throws<InvalidDataException>(() => CheckGpuReply(reply, GpuReply.Success, request));
        reply["error"] = JObject.Parse("""{"code":23,"message":"low difficulty share","data":"private"}""");
        var failure = Assert.Throws<InvalidDataException>(() => CheckGpuReply(reply, GpuReply.Success, request));
        Assert.Equal("Unexpected GPU response error (code 23: low difficulty share)", failure.Message);
        reply["error"]["message"] = "bad nonce private";
        failure = Assert.Throws<InvalidDataException>(() => CheckGpuReply(reply, GpuReply.Success, request));
        Assert.Equal("Unexpected GPU response error (code 23: unrecognized or missing message)", failure.Message);
    }

    [Fact]
    public void ZanoGpuEvidence_RequiresExactReplayResponseId()
    {
        var replay = new JObject { ["id"] = "42" };
        var reply = JObject.Parse("""{"error":{"code":-1,"message":"duplicate share"}}""");
        var mismatch = Assert.Throws<InvalidDataException>(() => CheckGpuReply(reply, GpuReply.Duplicate, replay));
        Assert.Contains("request: String, response: missing", mismatch.Message);
        reply["id"] = 42;
        mismatch = Assert.Throws<InvalidDataException>(() => CheckGpuReply(reply, GpuReply.Duplicate, replay));
        Assert.Contains("request: String, response: Integer", mismatch.Message);
        reply["id"] = "41";
        Assert.Throws<InvalidDataException>(() => CheckGpuReply(reply, GpuReply.Duplicate, replay));
        reply["id"] = "42";
        CheckGpuReply(reply, GpuReply.Duplicate, replay);
    }

    private static async Task<string> BridgeErrorAsync(StreamReader reader)
    {
        // Drain concurrently even during collection. Keep only the diagnostic tail;
        // the miner itself has no access to this stream.
        const int limit = 2048;
        var buffer = new char[1024];
        var tail = new StringBuilder();
        int count;
        while((count = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            tail.Append(buffer, 0, count);
            if(tail.Length > limit) tail.Remove(0, tail.Length - limit);
        }
        return tail.ToString().Trim();
    }

    private async Task RunBridgeAsync(ProcessStartInfo start, Func<Process, Task> collect, TimeSpan grace)
    {
        start.RedirectStandardError = true;
        using var gpu = Process.Start(start);
        var errors = BridgeErrorAsync(gpu.StandardError);
        try
        {
            await collect(gpu);
            using var drain = new CancellationTokenSource(grace);
            gpu.StandardInput.Close();
            // The producer may still have queued work. Drain the bounded pipe
            // so that it cannot block while processing our shutdown request.
            await gpu.StandardOutput.BaseStream.CopyToAsync(Stream.Null, drain.Token);
            await gpu.WaitForExitAsync(drain.Token);
            var detail = await errors.WaitAsync(drain.Token);
            if(gpu.ExitCode != 0)
                throw new InvalidDataException($"GPU bridge exited with status {gpu.ExitCode}: {detail}");
        }
        catch
        {
            try
            {
                if(!gpu.HasExited) gpu.Kill(entireProcessTree: true);
                await gpu.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                var detail = await errors.WaitAsync(TimeSpan.FromSeconds(1));
                if(detail.Length != 0) output.WriteLine("GPU bridge stderr: " + detail);
            }
            catch(Exception) { /* Do not replace the original qualification failure. */ }
            throw;
        }
    }

    private static bool ExactCredits(IReadOnlyList<(string Pool, string Finder, long Height)> expected,
        IEnumerable<(string Pool, string Finder, long Height, double Credit, double Network)> rows) =>
        expected.Select(x => (x.Pool, x.Finder, x.Height, 1d, 1d)).SequenceEqual(rows);

    private sealed record GpuReservation(string PoolId, long BlockHeight, string Miner, string Hash,
        string TransactionConfirmationData, string Status, string OrdinaryRewardPolicy);

    private static bool ExactReservations(IReadOnlyList<GpuReservation> expected, IEnumerable<GpuReservation> rows) =>
        expected.SequenceEqual(rows);

    [Fact]
    public void ZanoGpuEvidence_RejectsRewrittenEarlierReservation()
    {
        var first = new GpuReservation("pool", 1081, "alice", "hash1", "proof1", "pending", "terms");
        var second = new GpuReservation("pool", 1082, "bob", "hash2", "proof2", "pending", "terms");
        GpuReservation[] expected = [first, second];
        Assert.True(ExactReservations(expected, [first, second]));
        foreach(var changed in new[]
        {
            first with { PoolId = "other" }, first with { BlockHeight = 1082 }, first with { Miner = "bob" },
            first with { Hash = "hash2" }, first with { TransactionConfirmationData = "proof2" },
            first with { Status = "confirmed" }, first with { OrdinaryRewardPolicy = "changed" }
        })
            Assert.False(ExactReservations(expected, [changed, second]));
    }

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
        else
        {
            var message = Assert.IsType<InvalidDataException>(error).Message;
            Assert.Contains($"status {status}", message);
            Assert.Contains("bridge probe diagnostic", message);
            Assert.True(message.Length < 2200);
        }
    }

    [ZanoGpuFact]
    public async Task ZanoGpuMiner_RecordsCanonicalProofsOncePerFinder()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = limit.Token;
        var manifest = Environment.GetEnvironmentVariable("MININGCORE_ZANO_LAB");
        var fixture = JObject.Parse(await File.ReadAllTextAsync(manifest, ct))["zano"];
        var height = fixture.Value<uint>("height");
        var extended = Environment.GetEnvironmentVariable("MININGCORE_ZANO_LAB_EXTENDED") == "1";
        Assert.True(height == 1080 || (extended && height == 500081 && fixture.Value<int>("hardFork") == 7));
        // Two bounded 90s miner sessions plus the HF7 alternative and 60
        // history scans for maturity. Do not extend the miner or RPC deadlines.
        if(height == 500081)
            limit.CancelAfter(TimeSpan.FromMinutes(6));
        var initialHeight = height;
        var logger = LogManager.GetLogger("zano-gpu");
        using var cache = new ZanoCache(checked((int)(height + 1)) / ZanoConstants.EpochLength);
        await cache.GenerateAsync(logger, ct);
        await using var db = await Database.Create();
        var mapper = container.Resolve<IMapper>();
        var blocks = new BlockRepository(mapper);
        var proofs = new HashSet<GpuProof>();
        var evidence = new List<string>();
        var credits = new List<(string Pool, string Finder, long Height)>();
        var reservations = new List<GpuReservation>();
        Block alternative = null;
        string alternativeBlob = null;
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
            var policy = Miningcore.Payments.OrdinaryRewardPolicy.Capture(cfg);
            Assert.False(string.IsNullOrEmpty(policy));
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
                if(height == initialHeight + 1 && initialHeight == 500081)
                    Assert.Equal(fixture.Value<string>("tipHash"), template.PreviousBlockhash);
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
                async Task<JObject> ForwardReply(JObject request = null, GpuReply expected = GpuReply.Success)
                {
                    var reply = await reader.ReadLineAsync(ct);
                    Assert.NotNull(reply);
                    var response = JObject.Parse(reply);
                    CheckGpuReply(response, expected, request);
                    await gpu.StandardInput.WriteLineAsync(reply.AsMemory(), ct);
                    return response;
                }

                var accepted = 0;
                byte[] advertisedTarget = null;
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
                    var reply = await ForwardReply(request, expected);
                    if(expected != GpuReply.Success)
                        continue;
                    if(method == "eth_getWork")
                    {
                        var firstPoll = advertisedTarget == null;
                        advertisedTarget = current.ReadTarget(reply["result"], InitialGpuDifficulty);
                        if(!firstPoll) continue;
                        // Publish in both directions on the very same header.
                        foreach(var diff in new[] { InitialGpuDifficulty * 2, InitialGpuDifficulty })
                        {
                            f.Connection.Context.EnqueueNewDifficulty(diff, DifficultyOrigin.Static);
                            await f.Broadcast();
                            var pushed = (await ForwardReply())["result"];
                            advertisedTarget = current.ReadTarget(pushed, diff);
                        }
                    }
                    if(method != "eth_submitWork")
                        continue;

                    Assert.NotNull(advertisedTarget);
                    Assert.Equal("OK", (string)reply["result"]["status"]);
                    Assert.Equal(current.Header.StripHexPrefix(), proof.Header);
                    Assert.True(proofs.Add(proof));
                    // The private network accepts difficulty one. Independently
                    // require the GPU to have solved the much harder wire target.
                    Assert.True(cache.Compute(logger, (int)height, proof.Header.HexToByteArray(),
                        proof.Nonce, out var mix, out var hash));
                    Assert.Equal(mix.ToHexString(), GpuProof.Hex(request["params"][2], 64));
                    Assert.True(hash.AsSpan().SequenceCompareTo(advertisedTarget) <= 0);

                    // Replay the same proof with a distinct ID before retiring the job.
                    var replay = new JObject(request) { ["id"] = $"gpu-replay-{height}" };
                    Assert.False(JToken.DeepEquals(request["id"], replay["id"]));
                    await writer.WriteLineAsync(replay.ToString(Newtonsoft.Json.Formatting.None).AsMemory(), ct);
                    var duplicate = JObject.Parse(await reader.ReadLineAsync(ct));
                    CheckGpuReply(duplicate, GpuReply.Duplicate, replay);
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
                    var confirmation = $"zano-v1:{proof.Header}:{proof.Nonce:x16}:{share.BlockHash}";
                    Assert.Equal(confirmation, row.TransactionConfirmationData);
                    reservations.Add(new GpuReservation(cfg.Id, height, finder, share.BlockHash, confirmation, "pending", policy));
                    Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, row, canonical.Response));
                    if(extended && height == initialHeight + 2 * rounds)
                    {
                        // Capture a competing tip proof, but don't block
                        // live Stratum work on a synthetic fork validation RPC.
                        var otherNonce = proof.Nonce ^ 1UL;
                        var blob = current.BlockForNonce(otherNonce);
                        var hashBytes = new byte[32];
                        Miningcore.Native.ZanonoteBindings.GetBlockId(blob, hashBytes);
                        var otherHash = hashBytes.ToHexString();
                        Assert.NotEqual(share.BlockHash, otherHash);
                        alternativeBlob = blob.ToHexString();
                        alternative = new Block
                        {
                            PoolId = cfg.Id, BlockHeight = height, Miner = finder, Status = BlockStatus.Pending,
                            Hash = otherHash, OrdinaryRewardPolicy = policy,
                            TransactionConfirmationData = $"zano-v1:{proof.Header}:{otherNonce:x16}:{otherHash}"
                        };
                    }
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
                            await ForwardReply(next, session.Observe(proof));
                            buffered = gpu.StandardOutput.ReadLineAsync(ct).AsTask();
                        }
                        session.Retire(proof);
                        current = await Next();
                        await f.Broadcast();
                        advertisedTarget = current.ReadTarget((await ForwardReply())["result"], InitialGpuDifficulty);
                    }
                }
                Assert.Equal(rounds, f.Candidates.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "ReserveZanoCandidateAsync"));
                f.ShareBus.Received(rounds).SendMessage(Arg.Any<Share>());
                Assert.Equal(rounds, await db.Admin.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM shares WHERE poolid=@id AND miner=@finder AND difficulty=1",
                    new { id = cfg.Id, finder }));
            }, TimeSpan.FromSeconds(10));
            evidence.Add($"{key}: active window processed GPU submissions={rounds + session.Stale + session.Repeated}, repeated={session.Repeated}, stale={session.Stale}, canonical={rounds}, injected duplicates refused={rounds}, shutdown=clean");
        }
        Assert.Equal(2 * rounds, proofs.Count);
        Assert.Equal(proofs.Count, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks"));
        Assert.Equal(proofs.Count, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares"));
        // Include both finders and every status. Never dump wallet identities on a mismatch.
        var persisted = await db.Admin.QueryAsync<GpuReservation>("""
            SELECT poolid, blockheight, miner, hash, transactionconfirmationdata, status, ordinaryrewardpolicy
            FROM blocks ORDER BY blockheight
            """);
        Assert.True(ExactReservations(reservations, persisted), "Final GPU reservation ledger mismatch");
        if(extended)
        {
            await using var mature = await Fixture.Create(this, "Zano");
            var rpc = ConfigureZanoTestnet(mature, fixture);
            var cfg = mature.Pool.Config;
            cfg.Enabled = true;
            // Both bridges have exited cleanly. The real daemon must accept
            // the alternative without displacing the last canonical winner.
            Assert.NotNull(alternative);
            Assert.Equal((ulong)height, alternative.BlockHeight);
            Assert.NotNull(alternativeBlob);
            var result = await rpc.ExecuteAsync<SubmitResponse>(logger, ZanoCommands.SubmitBlock,
                ct, new[] { alternativeBlob });
            Assert.Equal(-13, result.Error?.Code); // upstream BLOCK_ADDED_AS_ALTERNATIVE
            var winner = await rpc.ExecuteAsync<JToken>(logger, ZanoCommands.GetBlockHeaderByHeight,
                ct, new GetBlockHeaderByHeightRequest { Height = height });
            Assert.Null(winner.Error);
            Assert.Equal(reservations[^1].Hash, (string)winner.Response["block_header"]["hash"]);
            Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, alternative, winner.Response));
            Assert.Equal(BlockStatus.Pending, alternative.Status);
            // Always reach release depth, even when running a Debug test binary.
            for(var i = 0; i < 60; i++)
            {
                var next = await mature.ZanoManager.GetBlockTemplateAsync(ct);
                Assert.Null(next.Error);
                Assert.Equal(++height, next.Response.Height);
                Assert.Equal(1, next.Response.Difficulty);
                var added = await rpc.ExecuteAsync<SubmitResponse>(logger, ZanoCommands.SubmitBlock,
                    ct, new[] { next.Response.Blob });
                Assert.Null(added.Error);
                Assert.Equal("OK", added.Response.Status);
            }
            var pending = await blocks.GetPendingBlocksForPoolAsync(db.Admin, cfg.Id);
            Assert.Equal(proofs.Count, pending.Length);
            foreach(var candidate in pending.Append(alternative))
            {
                var canonical = await rpc.ExecuteAsync<JToken>(logger, ZanoCommands.GetBlockHeaderByHeight, ct,
                    new GetBlockHeaderByHeightRequest { Height = checked((uint)candidate.BlockHeight) });
                Assert.Null(canonical.Error);
                Assert.True((long)canonical.Response["block_header"]["depth"] >= 60);
                Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, candidate, canonical.Response));
                if(candidate == alternative)
                {
                    Assert.Equal(BlockStatus.Orphaned, candidate.Status);
                    Assert.Equal(0m, candidate.Reward);
                }
                else
                {
                    Assert.Equal(BlockStatus.Confirmed, candidate.Status);
                    Assert.True(candidate.Reward > 0);
                }
            }
            evidence.Add($"extended: tip={height}, canonical matured={pending.Length}, alternative orphaned=1");
        }
        ct.ThrowIfCancellationRequested();
        foreach(var result in evidence) output.WriteLine(result);
    }
}
