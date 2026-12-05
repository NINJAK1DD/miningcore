using System.Net.Http;
using System.Threading.Tasks;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Warthog;
using Miningcore.Blockchain.Warthog.DaemonResponses;
using Miningcore.Rest;
using NLog;
using NSubstitute;
using Xunit;
using static Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests;

namespace Miningcore.Tests.Blockchain;

public class WarthogFirstLoginCandidateCeilingTests : FirstLoginCandidateCeilingScenario
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(16, false)]
    [InlineData(1, true)]
    public async Task LoginBindsAnnouncedDifficultyToSelectedJanusJob(double floor, bool staticHint)
    {
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns("00000001");
        var manager = Substitute.For<WarthogJobManager>(container, Clock, Substitute.For<IHttpClientFactory>(), Bus, nonce);
        using var http = new HttpClient(new DaemonHandler(request =>
        {
            Assert.Equal("/chain/mine/miner", request.RequestUri.AbsolutePath);
            return Task.FromResult("{\"code\":0}");
        }));
        Set(manager, "restClient", new SimpleRestClient(http, "http://warthog.invalid"));
        Set(manager, "logger", LogManager.GetCurrentClassLogger());
        await Check<WarthogPool, WarthogJob>("warthog", manager, Template,
            (connection, id) => connection.ContextAs<WarthogWorkerContext>().GetJob(id), floor, staticHint,
            "miner.rig", staticHint ? "d=64" : "x");
    }

    private WarthogJob Template(string id, int difficulty)
    {
        var job = new WarthogJob();
        var parent = new string(char.ToLowerInvariant(id[0]), 64);
        job.Init(new WarthogBlockTemplate { Data = new WarthogBlockTemplateData {
            Difficulty = difficulty, Height = 1, Header = parent + new string('0', 96), MerklePrefix = "00"
        } }, id, Clock, WarthogNetworkType.Testnet, true, parent);
        return job;
    }
}
