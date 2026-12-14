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
using Database = Miningcore.Tests.Payments.WalletPayoutControlIntegrationTests.Database;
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

    [ZanoGpuFact]
    public async Task ZanoGpuMiner_RecordsCanonicalProofsOncePerFinder()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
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
        var proofs = new HashSet<string>();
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

            async Task<ZanoJob> Next()
            {
                var response = await f.ZanoManager.GetBlockTemplateAsync(ct);
                Assert.Null(response.Error);
                var template = response.Response;
                Assert.Equal(++height, template.Height);
                Assert.Equal(1, template.Difficulty);
                var job = new ZanoJob(template, new byte[4], (ZanoCoinTemplate)cfg.Template,
                    cfg, cluster, template.PreviousBlockhash, cache);
                f.ZanoManager.VerifyWorkDomain(job);
                f.InstallTemplate(job);
                return job;
            }

            var current = await Next();
            var retired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stale = 0;
            var repeated = 0;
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
            using var gpu = Process.Start(start);
            try
            {
                async Task<JObject> ForwardReply(bool expired = false)
                {
                    var reply = await reader.ReadLineAsync(ct);
                    Assert.NotNull(reply);
                    var response = JObject.Parse(reply);
                    if(expired)
                    {
                        Assert.Equal((int)StratumError.JobNotFound, (int)response["error"]["code"]);
                        Assert.Equal("block expired", (string)response["error"]["message"]);
                    }
                    else
                        Assert.True(response["error"]?.Type is null or JTokenType.Null,
                            (string)response["error"]?["message"]);
                    await gpu.StandardInput.WriteLineAsync(reply.AsMemory(), ct);
                    return response;
                }

                const int initial = 33554432;
                var accepted = 0;
                var issued = false;
                while(accepted < rounds)
                {
                    var line = await gpu.StandardOutput.ReadLineAsync(ct);
                    Assert.NotNull(line);
                    var request = JObject.Parse(line);
                    var method = (string)request["method"];
                    Assert.Contains(method, new[] { "eth_submitLogin", "eth_getWork", "eth_submitWork", "eth_submitHashrate" });
                    // A second nonce can already be in flight while the first
                    // is being committed. Only a known retired header may expire.
                    var expired = false;
                    if(method == "eth_submitWork")
                    {
                        var header = (string)request["params"][1];
                        if(!seen.Add($"{header}:{request["params"][0]}")) repeated++;
                        expired = retired.Contains(header);
                    }
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                    var reply = await ForwardReply(expired);
                    Assert.Equal((int)request["id"], (int)reply["id"]);
                    if(expired)
                    {
                        stale++;
                        continue;
                    }
                    if(method == "eth_getWork" && !issued)
                    {
                        var header = (string)reply["result"][0];
                        Assert.Equal(current.PrepareWorkerJob(initial).Target, (string)reply["result"][2]);
                        // Publish in both directions on the very same header.
                        foreach(var diff in new[] { initial * 2, initial })
                        {
                            f.Connection.Context.EnqueueNewDifficulty(diff, DifficultyOrigin.Static);
                            await f.Broadcast();
                            var pushed = (await ForwardReply())["result"];
                            Assert.Equal(header, (string)pushed[0]);
                            Assert.Equal(current.PrepareWorkerJob(diff).Target, (string)pushed[2]);
                        }
                        issued = true;
                    }
                    if(method != "eth_submitWork")
                        continue;

                    Assert.True(issued);
                    Assert.Equal("OK", (string)reply["result"]["status"]);
                    var fields = request["params"];
                    var nonce = ulong.Parse(((string)fields[0]).StripHexPrefix(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    var work = current.PrepareWorkerJob(initial);
                    Assert.Equal(work.Id, (string)fields[1], ignoreCase: true);
                    Assert.True(proofs.Add($"{work.Id}:{nonce:x16}"));
                    // The private network accepts difficulty one. Independently
                    // require the GPU to have solved the much harder wire target.
                    Assert.True(cache.Compute(logger, (int)height, work.Id.StripHexPrefix().HexToByteArray(),
                        nonce, out var mix, out var hash));
                    Assert.Equal(mix.ToHexString(), ((string)fields[2]).StripHexPrefix(), ignoreCase: true);
                    Assert.True(hash.AsSpan().SequenceCompareTo(work.Target.StripHexPrefix().HexToByteArray()) <= 0);

                    // Replay before refreshing the tip, not against an expired job.
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                    var duplicate = JObject.Parse(await reader.ReadLineAsync(ct));
                    Assert.Equal((int)StratumError.MinusOne, (int)duplicate["error"]["code"]);
                    Assert.Equal("duplicate share", (string)duplicate["error"]["message"]);
                    var share = Assert.Single(f.ShareBus.ReceivedCalls()
                        .SelectMany(c => c.GetArguments().OfType<Share>()).Where(s => s.BlockHeight == height));
                    Assert.True(share.IsBlockCandidate && share.BlockRecordEmitted);
                    Assert.Equal(finder, share.Miner);
                    Assert.Equal(1d, share.Difficulty);
                    await recorder.PersistSharesCoreAsync([share]);
                    var canonical = await rpc.ExecuteAsync<JToken>(logger, ZanoCommands.GetBlockHeaderByHeight,
                        ct, new GetBlockHeaderByHeightRequest { Height = height });
                    Assert.Null(canonical.Error);
                    var row = Assert.Single((await blocks.GetPendingBlocksForPoolAsync(db.Admin, cfg.Id))
                        .Where(b => b.BlockHeight == height));
                    Assert.Equal(finder, row.Miner);
                    Assert.Equal(share.BlockHash, (string)canonical.Response["block_header"]["hash"]);
                    Assert.Equal(share.BlockHash, row.Hash);
                    Assert.True(ZanoPayoutHandler.ClassifyCandidate(cfg, row, canonical.Response));
                    if(++accepted < rounds)
                    {
                        retired.Add(work.Id);
                        current = await Next();
                        await f.Broadcast();
                        Assert.Equal(current.PrepareWorkerJob(initial).Id, (string)(await ForwardReply())["result"][0]);
                    }
                }
                output.WriteLine($"{key}: GPU submissions={accepted + stale}, repeated={repeated}, stale={stale}, canonical={accepted}, injected duplicates refused={accepted}");
                Assert.Equal(rounds, f.Candidates.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "ReserveZanoCandidateAsync"));
                f.ShareBus.Received(rounds).SendMessage(Arg.Any<Share>());
                Assert.Equal(rounds, await db.Admin.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM shares WHERE poolid=@id AND miner=@finder AND difficulty=1",
                    new { id = cfg.Id, finder }));
            }
            finally
            {
                gpu.StandardInput.Close();
                if(!gpu.HasExited)
                {
                    using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    try { await gpu.WaitForExitAsync(drain.Token); }
                    catch(OperationCanceledException) { gpu.Kill(entireProcessTree: true); }
                }
            }
        }
        Assert.Equal(2 * rounds, proofs.Count);
        Assert.Equal(proofs.Count, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks"));
        Assert.Equal(proofs.Count, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares"));
    }
}
