using System;
using System.Net.Http;
using System.Threading.Tasks;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Xelis;
using Miningcore.Blockchain.Xelis.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Rpc;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;
using static Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests;

namespace Miningcore.Tests.Blockchain;

public class XelisFirstLoginCandidateCeilingTests : FirstLoginCandidateCeilingScenario
{
    private readonly XelisWorkEpoch epoch = new();
    [Theory]
    [InlineData(1, false)]
    [InlineData(16, false)]
    [InlineData(1, true)]
    public async Task LoginBindsAnnouncedDifficultyToSelectedActiveJob(double floor, bool staticHint)
    {
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns(new string('0', 64));
        var manager = Substitute.For<XelisJobManager>(container, Clock, Bus, nonce);
        using var http = new HttpClient(new DaemonHandler(async request =>
        {
            var rpc = JObject.Parse(await request.Content.ReadAsStringAsync());
            var result = (string) rpc["method"] switch
            {
                XelisCommands.SplitAddress => new JObject { ["address"] = "miner" },
                XelisCommands.ValidateAddress => new JObject { ["is_valid"] = true },
                _ => throw new InvalidOperationException("Unexpected fixture RPC")
            };
            return new JObject { ["jsonrpc"] = "2.0", ["id"] = rpc["id"], ["result"] = result }.ToString();
        }));
        Set(manager, "rpc", new RpcClient(new DaemonEndpointConfig { Host = "xelis.invalid", Port = 1 },
            jsonSerializerSettings, Bus, "xelis", http));
        Set(manager, "logger", LogManager.GetCurrentClassLogger());
        await Check<XelisPool, XelisJob>("xelis", manager, Template,
            (connection, id) => connection.ContextAs<XelisWorkerContext>().GetJob(id), floor, staticHint,
            "miner", "rig", staticHint ? "d=64" : "x");
    }

    private XelisJob Template(string id, int difficulty)
    {
        // C -> D changes only difficulty; D -> E changes only algorithm.
        // Both would escape a comparison of height and work hash alone.
        var hash = new string(id is "D" or "E" ? 'c' : char.ToLowerInvariant(id[0]), 64);
        return Template(id, difficulty, hash, id == "E" ? "xel/v2" : "xel/v1", epoch);
    }

    [Fact]
    public void CleanIdentityUsesWorkHashExactDifficultyAlgorithmAndEpochButNotWorkerId()
    {
        var hash = new string('a', 64);
        var previous = Template("old", 4, hash, "xel/v1", epoch);
        Assert.True(Template("reissue", 4, hash, "xel/v1", epoch).HasSameWorkAs(previous));
        Assert.False(Template("reorg", 4, new string('b', 64), "xel/v1", epoch).HasSameWorkAs(previous));
        Assert.False(Template("difficulty", 8, hash, "xel/v1", epoch).HasSameWorkAs(previous));
        Assert.False(Template("algorithm", 4, hash, "xel/v2", epoch).HasSameWorkAs(previous));
        epoch.Retire();
        Assert.False(Template("recovered", 4, hash, "xel/v1", new XelisWorkEpoch()).HasSameWorkAs(previous));
    }

    private XelisJob Template(string id, int difficulty, string hash, string algorithm, XelisWorkEpoch workEpoch)
    {
        var job = new XelisJob();
        job.Init(new GetBlockHeaderResponse { Template = new string('0', 256), TopoHeight = 1,
            Difficulty = difficulty, Algorithm = algorithm },
            new GetBlockTemplateResponse { Template = hash + new string('0', 160), Difficulty = difficulty, Algorithm = algorithm },
            id, Clock, "stagenet", 1, hash);
        job.BindEpoch(workEpoch);
        return job;
    }
}
