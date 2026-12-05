using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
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
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Ergo;
using Miningcore.Blockchain.Handshake;
using Miningcore.Blockchain.Nexa;
using Miningcore.Blockchain.Progpow;
using Miningcore.Blockchain.Satoshicash;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Nicehash.API;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;
using static Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests;

namespace Miningcore.Tests.Blockchain;

public class SubscribeReplyShapeTests : TestBase
{
    public static IEnumerable<object[]> Cases()
    {
        foreach(var family in new[] { "ergo", "handshake", "nexa", "ravencoin", "satoshicash" })
        {
            yield return new object[] { family, "proxy/NiCeHaSh/1.0", false, null, true };
            yield return new object[] { family, "ordinary-miner", false, null, false };
            yield return new object[] { family, "ordinary-miner", false, "NiceHash/old", false };
            yield return new object[] { family, "ordinary-miner", true, null, true };
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task FirstReplyIncludesNullErrorOnlyForIncomingNicehashOrAsicBoost(string family, string agent,
        bool asicBoost, string priorAgent, bool explicitError)
    {
        var (poolType, managerType) = family switch
        {
            "ergo" => (typeof(ErgoPool), typeof(ErgoJobManager)),
            "handshake" => (typeof(HandshakePool), typeof(HandshakeJobManager)),
            "nexa" => (typeof(NexaPool), typeof(NexaJobManager)),
            "ravencoin" => (typeof(ProgpowPool), typeof(ProgpowJobManager)),
            "satoshicash" => (typeof(SatoshicashPool), typeof(SatoshicashJobManager)),
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        };
        using var scope = container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(Substitute.For<IBlockRepository>());
            b.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var nonce = Substitute.For<IExtraNonceProvider>();
        nonce.Next().Returns("00000001");
        var manager = scope.Resolve(managerType, new TypedParameter(typeof(IExtraNonceProvider), nonce));
        object job = family switch
        {
            "handshake" => new HandshakeJob(),
            "nexa" => new NexaJob(),
            "ravencoin" => JobNotificationSnapshotTests.CreateProgpowJob("progpow"),
            "satoshicash" => JobNotificationSnapshotTests.CreateArrayJob(family).Job,
            _ => null // Ergo does not issue work on subscribe-first.
        };
        if(job != null)
        {
            Set(job, "JobId", "first");
            if(job is HandshakeJob or NexaJob) Set(job, "jobParams", new object[] { "first", true });
            ConfigurePolicy(job);
            Set(manager, "currentJob", job);
        }

        var clock = new MockMasterClock { CurrentTime = DateTime.UnixEpoch };
        var streams = new RecyclableMemoryStreamManager();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        // Autodiff is enabled but the provider has no entry: the reply depends on the agent, not a difficulty.
        cache.Set("nicehash_algos", new Dictionary<string, NicehashMiningAlgorithm>());
        var pool = (PoolBase) Activator.CreateInstance(poolType, scope, jsonSerializerSettings,
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            clock, Substitute.For<IMessageBus>(), streams, new NicehashService(Substitute.For<IHttpClientFactory>(), cache));
        var endpoint = new IPEndPoint(IPAddress.Loopback, 10101);
        pool.Configure(new PoolConfig { Id = family, Template = ModuleInitializer.CoinTemplates[family],
            EnableAsicBoost = asicBoost, Ports = new Dictionary<int, PoolEndpoint> { [endpoint.Port] = new() { Difficulty = 1 } } },
            new ClusterConfig { Nicehash = new NicehashClusterConfig { EnableAutoDiff = true } });
        Set(pool, "manager", manager);
        var connection = new StratumConnection(LogManager.GetCurrentClassLogger(), streams, clock, family, false) { IsAlive = true };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(PoolBase).GetMethod("OnConnect", flags).Invoke(pool, new object[] { connection, endpoint });
        connection.Context.UserAgent = priorAgent;
        var request = new JsonRpcRequest(BitcoinStratumMethods.Subscribe, new[] { agent }, 7);
        var dispatch = poolType.GetMethod("OnRequestAsync", flags, null,
            new[] { typeof(StratumConnection), typeof(Timestamped<JsonRpcRequest>), typeof(CancellationToken) }, null);
        await (Task) dispatch.Invoke(pool, new object[] { connection, new Timestamped<JsonRpcRequest>(request, clock.Now), CancellationToken.None });

        // Drain through the production JSON serializer and newline framing, not the response object's Extra dictionary.
        var pipe = new Pipe();
        using var output = pipe.Writer.AsStream();
        using var reader = new StreamReader(pipe.Reader.AsStream());
        connection.OutputStreamOverride = _ => output;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var send = connection.ProcessSendQueueAsync(stop.Token);
        try
        {
            var reply = JObject.Parse(await reader.ReadLineAsync(stop.Token));
            Assert.Equal(7, reply["id"].Value<int>());
            Assert.IsType<JArray>(reply["result"]);
            Assert.Equal(explicitError ? JTokenType.Null : (JTokenType?) null, reply["error"]?.Type);
        }
        finally
        {
            stop.Cancel();
            try { await send; }
            catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
        }
    }
}
