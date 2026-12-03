using System;
using System.Net;
using System.Net.Http;
using System.Reactive;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Blockchain.Alephium;
using Miningcore.Blockchain.Equihash;
using Miningcore.Blockchain.Ergo;
using Miningcore.Blockchain.Ethereum;
using Miningcore.Blockchain.Handshake;
using Miningcore.Blockchain.Kaspa;
using Miningcore.Blockchain.Nexa;
using Miningcore.Blockchain.Progpow;
using Miningcore.Blockchain.Satoshicash;
using Miningcore.Blockchain.Warthog;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Stratum;

public partial class StratumDiagnosticTests
{
    [Theory]
    [InlineData(typeof(AlephiumPool), typeof(AlephiumCoinTemplate))]
    [InlineData(typeof(EquihashPool), typeof(EquihashCoinTemplate))]
    [InlineData(typeof(ErgoPool), typeof(ErgoCoinTemplate))]
    [InlineData(typeof(EthereumPool), typeof(EthereumCoinTemplate))]
    [InlineData(typeof(HandshakePool), typeof(BitcoinTemplate))]
    [InlineData(typeof(KaspaPool), typeof(KaspaCoinTemplate))]
    [InlineData(typeof(NexaPool), typeof(BitcoinTemplate))]
    [InlineData(typeof(ProgpowPool), typeof(ProgpowCoinTemplate))]
    [InlineData(typeof(SatoshicashPool), typeof(BitcoinTemplate))]
    [InlineData(typeof(WarthogPool), typeof(WarthogCoinTemplate))]
    public Task Tcp_InvalidShareBan_ClosesWithoutDispatcherErrorOrSecondDenial(Type poolType, Type templateType) =>
        CheckInvalidShareBanAsync(poolType, templateType);

    [Fact]
    public Task Tcp_WarthogJanusMiner_AcknowledgesLiveRejectionButNotAutoBan() =>
        CheckInvalidShareBanAsync(typeof(WarthogPool), typeof(WarthogCoinTemplate), janusMiner: true);

    private static async Task CheckInvalidShareBanAsync(Type poolType, Type templateType, bool janusMiner = false)
    {
        using var logs = new Capture();
        var builder = new ContainerBuilder();
        builder.RegisterInstance(Substitute.For<IBlockRepository>());
        builder.RegisterInstance(Substitute.For<IShareRepository>());
        using var container = builder.Build();
        var clock = new StandardClock();
        var bus = Substitute.For<IMessageBus>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var pool = (PoolBase) Activator.CreateInstance(poolType, container, new JsonSerializerSettings(),
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            clock, bus, new RecyclableMemoryStreamManager(), new NicehashService(Substitute.For<IHttpClientFactory>(), cache));
        var template = (CoinTemplate) Activator.CreateInstance(templateType);
        if(template is EquihashCoinTemplate equihash)
            equihash.UsesZCashAddressFormat = false;
        pool.Configure(new PoolConfig
        {
            Id = poolType.Name, Template = template,
            Banning = new PoolShareBasedBanningConfig { Enabled = true, CheckThreshold = 1, InvalidPercent = 50, Time = 30 },
        }, new ClusterConfig { Banning = new ClusterBanningConfig { BanOnInvalidShares = true } });
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var bans = Substitute.For<IBanManager>();
        typeof(StratumServer).GetField("logger", flags).SetValue(pool, logs.Logger);
        typeof(StratumServer).GetField("banManager", flags).SetValue(pool, bans);
        var dispatch = poolType.GetMethod("OnRequestAsync", flags, null,
            new[] { typeof(StratumConnection), typeof(Timestamped<JsonRpcRequest>), typeof(CancellationToken) }, null)
            .CreateDelegate<Func<StratumConnection, Timestamped<JsonRpcRequest>, CancellationToken, Task>>(pool);
        var worker = (WorkerContextBase) poolType.GetMethod("CreateWorkerContext", flags).Invoke(pool, null);
        worker.Init(1, null, clock);
        if(janusMiner)
            worker.UserAgent = WarthogConstants.JanusMiner;
        if(worker is EthereumWorkerContext ethereum)
            ethereum.ProtocolVersion = 2;
        StratumConnection connection = null;
        var handled = 0;
        var server = new DiagnosticServer(container, bus, logs.Logger)
        {
            Initialize = c => { connection = c; c.SetContext(worker); },
            Handler = async (c, request, ct) =>
            {
                await dispatch(c, new Timestamped<JsonRpcRequest>(request, clock.Now), ct);
                handled++;
            },
        };
        await using var tcp = await TcpSession.Start(logs.Logger, server);
        // The first unauthorized submission gets its normal denial; the next crosses
        // the real share-based ban threshold. Neither reaches a job manager.
        await tcp.Send("{\"id\":1,\"method\":\"mining.submit\",\"params\":[]}\n");
        var reply = JObject.Parse(await tcp.Reader.ReadLineAsync().WaitAsync(Deadline));
        Assert.Equal(1, reply["id"].Value<int>());
        Assert.Equal(janusMiner, reply["result"].Value<bool>());
        if(janusMiner)
            Assert.Equal(JTokenType.Null, reply["error"].Type);
        else
            Assert.Equal(poolType == typeof(AlephiumPool) ? (int) AlephiumStratumError.InvalidWorker :
                (int) StratumError.UnauthorizedWorker, reply["error"]["code"].Value<int>());
        await tcp.Send("{\"id\":2,\"method\":\"mining.submit\",\"params\":[]}\n");
        await tcp.Dispatch.WaitAsync(Deadline);

        bans.Received(1).Ban(IPAddress.Loopback, TimeSpan.FromSeconds(30));
        Assert.Equal(2, worker.Stats.InvalidShares);
        Assert.Equal(2, handled);
        Assert.True(connection.IsDisconnectRequested);
        Assert.Equal(1, connection.ResponseSequence);
        logs.AssertNoErrors();
        logs.AssertSafe();
    }
}
