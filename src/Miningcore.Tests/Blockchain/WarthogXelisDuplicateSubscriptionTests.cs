using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IO;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Warthog;
using Miningcore.Blockchain.Warthog.DaemonResponses;
using Miningcore.Blockchain.Xelis;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Rest;
using Miningcore.Rpc;
using Miningcore.Stratum;
using Miningcore.Tests.Mining;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using NSubstitute;
using Xunit;
using static Miningcore.Tests.Mining.NonBitcoinCandidateCreditTests;

namespace Miningcore.Tests.Blockchain;

public class WarthogXelisDuplicateSubscriptionTests : FirstLoginCandidateCeilingScenario
{
    [Theory]
    [InlineData("warthog", false)]
    [InlineData("warthog", true)]
    [InlineData("xelis", false)]
    [InlineData("xelis", true)]
    public Task RepeatBeforeAndAfterLoginPreservesFirstSubscription(string family, bool nicehash) =>
        CheckWire(family, nicehash, closeDuringLookup: false);

    [Theory]
    [InlineData("warthog")]
    [InlineData("xelis")]
    public Task TeardownDuringFirstProviderCallDiscardsItsResult(string family) =>
        CheckWire(family, nicehash: true, closeDuringLookup: true);

    private async Task CheckWire(string family, bool nicehash, bool closeDuringLookup)
    {
        var warthog = family == "warthog";
        var timeout = TimeSpan.FromSeconds(10);
        var logger = LogManager.GetCurrentClassLogger();
        using var scope = container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(Substitute.For<IBlockRepository>());
            b.RegisterInstance(Substitute.For<IShareRepository>());
        });
        var streams = new RecyclableMemoryStreamManager();
        var connection = new StratumConnection(logger, streams, Clock, "session", false);
        var lookupCount = 0;
        var providerOutsideGate = false;
        long repliesAtLookup = -1;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var providerHttp = new HttpClient(new DaemonHandler(_ =>
        {
            lookupCount++;
            repliesAtLookup = connection.ResponseSequence;
            providerOutsideGate = connection.Context.AssignmentGate.Wait(0);
            if(providerOutsideGate)
                connection.Context.AssignmentGate.Release();
            if(closeDuringLookup)
                connection.TryBeginDisconnect();
            return Task.FromResult("""{"miningAlgorithms":[{"algorithm":"PoBW","minimalPoolDifficulty":64},{"algorithm":"XelisHash","minimalPoolDifficulty":64}]}""");
        }));
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(providerHttp);
        var type = warthog ? typeof(WarthogPool) : typeof(XelisPool);
        var pool = (PoolBase) Activator.CreateInstance(type, scope, jsonSerializerSettings,
            Substitute.For<IConnectionFactory>(), Substitute.For<IStatsRepository>(), Substitute.For<IMapper>(),
            Clock, Bus, streams, new NicehashService(factory, cache));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new StratumEndpoint((IPEndPoint) listener.LocalEndpoint, new PoolEndpoint
        {
            Difficulty = 32, VarDiff = new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 1 }
        });
        pool.Configure(new PoolConfig { Id = family, Template = ModuleInitializer.CoinTemplates[family],
            EnableInternalStratum = true, Ports = new() { [endpoint.IPEndPoint.Port] = endpoint.PoolEndpoint } },
            new ClusterConfig { Nicehash = new NicehashClusterConfig { EnableAutoDiff = true } });
        var nonce = Substitute.For<IExtraNonceProvider>();
        var prefix = new string('a', warthog ? 8 : 64);
        var publicKey = new string('c', 64);
        nonce.Next().Returns(prefix, new string('b', prefix.Length));
        using var daemon = new HttpClient(new DaemonHandler(async request =>
        {
            if(warthog)
            {
                Assert.Equal("/chain/mine/miner", request.RequestUri.AbsolutePath);
                return """{"code":0}""";
            }
            var rpc = JObject.Parse(await request.Content.ReadAsStringAsync());
            var result = (string) rpc["method"] switch
            {
                XelisCommands.SplitAddress => new JObject { ["address"] = "miner" },
                XelisCommands.ValidateAddress => new JObject { ["is_valid"] = true },
                _ => throw new InvalidOperationException("Unexpected fixture RPC")
            };
            return new JObject { ["jsonrpc"] = "2.0", ["id"] = rpc["id"], ["result"] = result }.ToString();
        }));
        object manager, job;
        if(warthog)
        {
            manager = new WarthogJobManager(scope, Clock, factory, Bus, nonce);
            Set(manager, "restClient", new SimpleRestClient(daemon, "http://warthog.invalid"));
            var template = new WarthogJob();
            template.Init(new WarthogBlockTemplate { Data = new WarthogBlockTemplateData {
                Difficulty = 128, Height = 1, Header = new string('0', 160), MerklePrefix = "00"
            } }, "first", Clock, WarthogNetworkType.Testnet, true, new string('0', 64));
            job = template;
        }
        else
        {
            manager = new XelisJobManager(scope, Clock, Bus, nonce);
            Set(manager, "rpc", new RpcClient(new DaemonEndpointConfig { Host = "xelis.invalid", Port = 1 },
                jsonSerializerSettings, Bus, family, daemon));
            Set(manager, "poolPublicKey", publicKey);
            job = XelisDifficultyTests.Init(128);
        }
        Set(manager, "logger", logger);
        Set(manager, "currentJob", job);
        Set(pool, "manager", manager);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        type.GetMethod("OnConnect", flags).Invoke(pool, new object[] { connection, endpoint.IPEndPoint });
        var worker = connection.Context;
        var initialVarDiff = worker.VarDiff;
        Assert.NotNull(initialVarDiff);
        var requestHandler = typeof(StratumServer).GetMethod("OnRequestAsync", flags, null,
            new[] { typeof(StratumConnection), typeof(JsonRpcRequest), typeof(CancellationToken) }, null)
            .CreateDelegate<Func<StratumConnection, JsonRpcRequest, CancellationToken, Task>>(pool);
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint.IPEndPoint).WaitAsync(timeout);
        using var socket = await listener.AcceptSocketAsync().WaitAsync(timeout);
        using var stop = new CancellationTokenSource();
        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, false, 1024, true);
        var dispatch = connection.DispatchAsync(socket, stop.Token, endpoint, (IPEndPoint) socket.RemoteEndPoint, null,
            async (c, req, ct) =>
            {
                await requestHandler(c, req, ct);
                firstDone.TrySetResult();
            }, _ => { }, (_, ex) => firstDone.TrySetException(ex));
        try
        {
            var agent = nicehash ? "NiceHash/first" : "ordinary";
            await Send(1, "mining.subscribe", agent);
            await firstDone.Task.WaitAsync(timeout);
            if(nicehash)
            {
                Assert.Equal(1, lookupCount);
                Assert.Equal(1L, repliesAtLookup);
                Assert.True(providerOutsideGate);
            }
            if(closeDuringLookup)
            {
                // Abortive close may beat delivery, even though the ACK was queued.
                Assert.True(connection.IsDisconnectRequested);
                Assert.Same(initialVarDiff, worker.VarDiff);
                Assert.Equal(32d, worker.Difficulty);
                Assert.Equal(1L, connection.ResponseSequence);
                nonce.Received(1).Next();
                return;
            }
            var first = await Reply(1);
            var data = Assert.IsType<JArray>(first["result"]);
            Assert.Equal(warthog ? 3 : 4, data.Count);
            if(warthog)
            {
                var subscription = Assert.Single(Assert.IsType<JArray>(data[0]));
                Assert.True(JToken.DeepEquals(new JArray("mining.notify", "session"), subscription));
            }
            else
            {
                Assert.Equal("session", (string) data[0]);
                Assert.Equal(publicKey, (string) data[3]);
            }
            Assert.Equal(prefix, (string) data[1]);
            Assert.Equal(warthog ? 6 : 32, (int) data[2]);
            if(nicehash)
                Assert.Equal(JTokenType.Null, first["error"].Type);
            else
                Assert.Null(first["error"]);
            var expected = nicehash ? 64d : 32d;
            await RejectRepeat(2, agent);
            var id = await AuthorizeAndReadJob(3, "x", expected);
            Assert.Same(job, Retained(id));

            await RejectRepeat(4, nicehash ? "ordinary/retry" : "NiceHash/another");
            Assert.False(connection.IsDisconnectRequested);
            Assert.True(worker.IsSubscribed && worker.IsAuthorized);
            Assert.Equal("miner", worker.Miner);
            Assert.Equal("rig", worker.Worker);
            Assert.Equal(agent, worker.UserAgent);
            Assert.Equal(nicehash, worker.IsNicehash);
            Assert.Same(nicehash ? null : initialVarDiff, worker.VarDiff);
            Assert.Equal(expected, worker.Difficulty);
            Assert.Same(job, Retained(id));
            Assert.Equal(prefix, warthog ? connection.ContextAs<WarthogWorkerContext>().ExtraNonce1 :
                connection.ContextAs<XelisWorkerContext>().ExtraNonce1);
            // Same identity, real password negotiation. This next reply fences any stray
            // retry frames and the higher target distinguishes retained credit from fallback.
            var receipt = worker.CaptureShareReceipt();
            var reissued = await AuthorizeAndReadJob(5, "d=96", 96);
            Assert.NotEqual(id, reissued);
            Assert.NotNull(Retained(reissued));
            Assert.Same(job, Retained(id));
            using(worker.UseShareReceipt(receipt))
                Assert.Equal(expected, worker.ValidateShareDifficulty(expected, false, Retained(id)));
            Assert.Equal(5L, connection.ResponseSequence);
            nonce.Received(1).Next();
            Assert.Equal(nicehash ? 1 : 0, lookupCount);
        }
        finally
        {
            stop.Cancel();
            await dispatch.WaitAsync(timeout);
        }

        object Retained(string id) => warthog ? connection.ContextAs<WarthogWorkerContext>().GetJob(id) :
            connection.ContextAs<XelisWorkerContext>().GetJob(id);

        async Task<string> AuthorizeAndReadJob(int id, string password, double expected)
        {
            await Send(id, "mining.authorize", warthog ? new[] { "miner.rig", password } : new[] { "miner", "rig", password });
            Assert.True((bool) (await Reply(id))["result"]);
            var diff = await Read();
            Assert.Equal("mining.set_difficulty", (string) diff["method"]);
            Assert.Equal(expected, (double) diff["params"][0]);
            var work = await Read();
            Assert.Equal("mining.notify", (string) work["method"]);
            return (string) work["params"][0];
        }

        async Task RejectRepeat(int id, string agent)
        {
            cache.Remove("nicehash_algos"); // A second lookup must not disappear behind the service cache.
            await Send(id, "mining.subscribe", agent);
            var reply = await Reply(id);
            Assert.False((bool) reply["result"]);
            Assert.Equal((int) StratumError.Other, (int) reply["error"]["code"]);
            Assert.Equal("Already subscribed", (string) reply["error"]["message"]);
        }

        Task Send(int id, string method, params string[] args) => client.GetStream().WriteAsync(
            Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id, method, @params = args }) + "\n")).AsTask().WaitAsync(timeout);

        async Task<JObject> Read() => JObject.Parse(await reader.ReadLineAsync().WaitAsync(timeout));

        async Task<JObject> Reply(int id)
        {
            var frame = await Read();
            Assert.Equal(id, (int) frame["id"]);
            return frame;
        }
    }
}
