using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Beam;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Rest;
using Miningcore.Tests.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamMiningOnlyStartupTests
{
    [Fact]
    public async Task DisabledPaymentsStillValidateAddressAndReceiveWorkWithoutSending()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        using var node = new TcpListener(IPAddress.Loopback, 0);
        node.Start();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        var calls = new ConcurrentQueue<string>();
        var status = """{"height":1000,"peers_count":1,"timestamp":20000}""";
        var sampled = new ConcurrentQueue<ulong>();
        long failHeight = -1;
        var headerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHeader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var walletAvailable = true;
        api.MapGet("/status", () => Results.Text(Volatile.Read(ref status), "application/json"));
        api.MapPost("/api/wallet", async (HttpRequest request) =>
        {
            using var reader = new System.IO.StreamReader(request.Body);
            var msg = JObject.Parse(await reader.ReadToEndAsync(ct));
            var method = (string)msg["method"];
            calls.Enqueue(method);
            var h = method == "block_details" ? (long)msg["params"]["height"] : -1;
            if(method == "block_details")
            {
                sampled.Enqueue((ulong)h);
                if(h == 303)
                {
                    headerEntered.TrySetResult();
                    await releaseHeader.Task.WaitAsync(ct);
                }
                if(h == 0 || h == Volatile.Read(ref failHeight)) return Results.StatusCode(503);
            }
            if(method == "validate_address" && !Volatile.Read(ref walletAvailable)) return Results.StatusCode(503);
            object result = method switch {
                "validate_address" => new { is_valid = true, is_mine = false, type = "regular" },
                "get_version" => new { beam_network_name = "mainnet" },
                "block_details" => new { height = h, timestamp = 10000 + h * 2, difficulty = 12 },
                _ => throw new InvalidOperationException("Unexpected wallet operation")
            };
            return Results.Json(new { jsonrpc = "2.0", id = (string)msg["id"], result });
        });
        await api.StartAsync(ct);
        var port = new Uri(api.Urls.Single()).Port;
        var services = new ServiceCollection();
        services.AddDaemonRestClient();
        using var http = services.BuildServiceProvider();
        var registrations = new ContainerBuilder();
        registrations.RegisterInstance(new JsonSerializerSettings());
        using var container = registrations.Build();
        using var manager = new BeamJobManager(container, new MockMasterClock(), http.GetRequiredService<IHttpClientFactory>(),
            Substitute.For<IMessageBus>(), Substitute.For<IExtraNonceProvider>());
        var endpoint = new DaemonEndpointConfig { Host = "127.0.0.1", Port = ((IPEndPoint)node.LocalEndpoint).Port,
            Extra = new Dictionary<string,object> { ["apiKey"] = "fixture" } };
        var explorer = new DaemonEndpointConfig { Host = "127.0.0.1", Port = port, Category = "explorer" };
        var config = new PoolConfig { Id = "mining-only", Template = new BeamCoinTemplate(), Address = "fixture", Daemons = [endpoint, explorer] };
        var cluster = new ClusterConfig();
        Assert.Contains("wallet RPC", Assert.Throws<TrustedPoolStartupException>(() => manager.Configure(config, cluster)).Message);
        config.Daemons = [endpoint, explorer, new DaemonEndpointConfig { Host = "127.0.0.1", Port = port, Category = "wallet" }];
        manager.Configure(config, cluster);
        await manager.StartAsync(ct);
        var work = System.Threading.Channels.Channel.CreateUnbounded<object[]>();
        using var sub = manager.Jobs.Subscribe(job => work.Writer.TryWrite(job));
        using var peer = await node.AcceptTcpClientAsync(ct);
        var frames = "{\"method\":\"result\",\"id\":\"login\",\"code\":0}\n" +
            JsonConvert.SerializeObject(new { method = "job", id = "first", height = 1001, difficulty = 0, input = new string('0',64) }) + "\n";
        await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes(frames), ct);
        await work.Reader.ReadAsync(ct);
        Assert.Equal("first", manager.GetJobForStratum().BlockTemplate.JobId);
        Volatile.Write(ref walletAvailable, false);
        Assert.Null(await manager.CheckLoginAddressAsync("fixture", ct));
        Volatile.Write(ref walletAvailable, true);
        Assert.True(await manager.CheckLoginAddressAsync("fixture", ct));
        async Task Poll(string json)
        {
            Volatile.Write(ref status, json);
            await manager.UpdateNetworkStatsAsync(ct);
        }
        foreach(ulong h in new ulong[] { 0, 1, 2, 299, 300, 301, 302 })
        {
            sampled.Clear();
            await Poll(JsonConvert.SerializeObject(new { height = h, peers_count = 2, timestamp = 20000 }));
            Assert.Equal(h, manager.BlockchainStats.BlockHeight);
            Assert.Equal(2, manager.BlockchainStats.ConnectedPeers);
            Assert.Equal(h <= 1 ? Array.Empty<ulong>() : new[] { h, h - Math.Min(300UL, h - 1) }, sampled.ToArray());
            Assert.Equal(h <= 1 ? 0d : 6d, manager.BlockchainStats.NetworkHashrate);
        }
        var polling = Poll("""{"height":303}""");
        await headerEntered.Task.WaitAsync(ct);
        Assert.Equal(6d, manager.BlockchainStats.NetworkHashrate);
        releaseHeader.SetResult();
        await polling;
        foreach(var unavailable in new long[] {302, 2})
        {
            Volatile.Write(ref failHeight, unavailable);
            await Poll("""{"height":302}""");
            Assert.Equal(0d, manager.BlockchainStats.NetworkHashrate);
        }
        Volatile.Write(ref failHeight, -1);
        var retired = manager.GetJobForStratum();
        await Poll("""{"height":1001}""");
        foreach(var malformed in new[] { "{}", """{"height":null}""", """{"height":-1}""" })
        {
            await Poll(malformed);
            Assert.Equal(1001UL, manager.BlockchainStats.BlockHeight);
            Assert.Null(manager.GetJobForStratum());
            Assert.False(retired.Admission.Admits(null));
        }
        peer.Close();
        using var replacement = await node.AcceptTcpClientAsync(ct);
        // The channel is ordered: an obsolete assignment would appear before the fresh one.
        await replacement.GetStream().WriteAsync(Encoding.UTF8.GetBytes(frames + frames.Split('\n')[1]
            .Replace("1001", "1002").Replace("first", "fresh") + "\n"), ct);
        Assert.Equal(1002UL, (ulong)(await work.Reader.ReadAsync(ct))[1]);
        Assert.False(retired.Admission.Admits(null));
        var clock = new MockMasterClock();
        var miner = new Miningcore.Stratum.StratumConnection(NLog.LogManager.GetCurrentClassLogger(),
            new Microsoft.IO.RecyclableMemoryStreamManager(), clock, "retired-job", false);
        var context = new BeamWorkerContext();
        context.Init(1, null, clock);
        miner.SetContext(context);
        context.AddJob(retired.ForWorker(context), 1);
        var refusal = await manager.SubmitShareAsync(miner, retired.JobId, "00", "00", ct);
        Assert.Equal(BeamConstants.BeamRpcExpired, refusal.stratumError);
        Assert.Equal(0d, refusal.share.Difficulty);
        await Poll("""{"height":1000}""");
        await replacement.GetStream().WriteAsync(Encoding.UTF8.GetBytes(frames.Split('\n')[1] + "\n"), ct);
        Assert.Equal(1001UL, (ulong)(await work.Reader.ReadAsync(ct))[1]);
        var archive = retired.ProofHistory;
        var puzzle = BeamProofHistory.Input(2,"ab");
        Assert.Equal(BeamConstants.BeamRpcShareAccepted,archive.Check(archive.Observe(1001,puzzle),puzzle,"proof",true));
        archive.Observe(1009,BeamProofHistory.Input(2,"cd"));
        Volatile.Write(ref failHeight,10000);
        await Poll("""{"height":10000}""");
        await Poll("""{"height":1001}""");
        Assert.Throws<RetiredBeamPuzzleException>(() => archive.Observe(1001,puzzle));
        Assert.Contains("validate_address", calls);
        Assert.Contains("get_version", calls);
        Assert.All(calls, method => Assert.Contains(method, new[] {"validate_address", "get_version", "block_details"}));
    }
}
