using System.Threading.Tasks;
using Autofac;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Stratum;
using Miningcore.Tests.Blockchain.BitcoinBlake2b;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin.MergedMining;

public partial class MergedMiningManagerReorgTests
{
    [Fact]
    public async Task AuxiliaryValidationUnavailableDuringRelogin_RevokesWorkUntilSuccessfulRetry()
    {
        static JObject Valid() => new() { ["result"] = new JObject { ["isvalid"] = true }, ["error"] = null };
        await using var parentRpc = new SequenceJsonRpcServer(Valid(), Valid(), Valid());
        await using var auxiliaryRpc = new SequenceJsonRpcServer(Valid(),
            SequenceJsonRpcServer.RpcError(-1, "unavailable"), Valid());
        var (parent, _, cluster) = CreateConfig(auxiliaryRpc.Port);
        parent.Daemons[0].Port = parentRpc.Port;
        parent.Template = new LoginTemplate { Symbol = "LTC", Name = "Litecoin", Family = CoinFamily.Bitcoin };
        var builder = new ContainerBuilder();
        builder.RegisterInstance(new JsonSerializerSettings());
        builder.RegisterInstance(new RecyclableMemoryStreamManager());
        using var container = builder.Build();
        var clock = new StandardClock();
        var bus = new MessageBus();
        var manager = new TestManager(container, clock, bus, new BitcoinExtraNonceProvider("login-test", null),
            Substitute.For<IBlockCandidateRecorder>());
        manager.Configure(parent, cluster);
        manager.Seed(CreateParentTemplate(), CreateAuxiliaryTemplate());
        await using var wire = new BitcoinBlake2bWireSession(container, clock, parent, manager, bus,
            merged: true, difficulty: 1, cluster: cluster);
        await wire.SendRequestAsync("mining.subscribe", "merged-worker");
        Assert.NotNull((await wire.ReadAsync())["result"]);
        Assert.Equal("mining.set_difficulty", (await wire.ReadAsync())["method"].Value<string>());
        var issued = await wire.ReadAsync();
        Assert.Equal("mining.notify", issued["method"].Value<string>());
        await wire.SendRequestAsync("mining.authorize", "parent.worker", "doge=old");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await Fence();
        var worker = wire.Connection.ContextAs<MergedMiningBitcoinWorkerContext>();
        Assert.True(worker.IsAuthorized);
        Assert.Equal("old", worker.AuxiliaryMiner);

        await wire.SendRequestAsync("mining.authorize", "parent.worker", "doge=new");
        var error = (await wire.ReadAsync())["error"];
        Assert.Equal((int) StratumError.Other, error["code"].Value<int>());
        Assert.Equal("auxiliary payout-address validation is temporarily unavailable", error["message"].Value<string>());
        Assert.False(worker.IsAuthorized);
        await wire.AnnounceJobAsync(manager.Current.GetJobParams(true));
        await Fence();
        Assert.Equal(1, wire.JobsCreated);
        await wire.SendRequestAsync("mining.submit", "parent.worker", issued["params"][0].Value<string>(), "00", "00000000", "00000000");
        Assert.Equal((int) StratumError.UnauthorizedWorker, (await wire.ReadAsync())["error"]["code"].Value<int>());

        await wire.SendRequestAsync("mining.authorize", "parent.worker", "doge=new");
        Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        await Fence();
        Assert.True(worker.IsAuthorized);
        Assert.Equal("new", worker.AuxiliaryMiner);

        async Task Fence()
        {
            await wire.SendRequestAsync("mining.extranonce.subscribe");
            Assert.True((await wire.ReadAsync())["result"].Value<bool>());
        }
    }

    // The manager fixture supplies prepared jobs; the subscribe lookup needs
    // only the algorithm name, not a native Litecoin hashing backend.
    private sealed class LoginTemplate : BitcoinTemplate
    {
        public override string GetAlgorithmName() => "Scrypt";
    }
}
