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
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        using var node = new TcpListener(IPAddress.Loopback, 0);
        node.Start();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        var calls = new ConcurrentQueue<string>();
        api.MapGet("/status", () => Results.Json(new { height = 1000, peers_count = 1, timestamp = 20000 }));
        api.MapPost("/api/wallet", async (HttpRequest request) =>
        {
            using var reader = new System.IO.StreamReader(request.Body);
            var msg = JObject.Parse(await reader.ReadToEndAsync(ct));
            var method = (string)msg["method"];
            calls.Enqueue(method);
            object result = method switch {
                "validate_address" => new { is_valid = true, is_mine = false, type = "regular" },
                "get_version" => new { beam_network_name = "mainnet" },
                "block_details" => new { height = 1000, timestamp = 10000, difficulty = 1 },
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
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = manager.Jobs.Subscribe(_ => work.TrySetResult());
        using var peer = await node.AcceptTcpClientAsync(ct);
        var frames = "{\"method\":\"result\",\"id\":\"login\",\"code\":0}\n" +
            JsonConvert.SerializeObject(new { method = "job", id = "first", height = 1001, difficulty = 0, input = new string('0',64) }) + "\n";
        await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes(frames), ct);
        await work.Task.WaitAsync(ct);
        Assert.Equal("first", manager.GetJobForStratum().BlockTemplate.JobId);
        Assert.Contains("validate_address", calls);
        Assert.Contains("get_version", calls);
        Assert.All(calls, method => Assert.Contains(method, new[] {"validate_address", "get_version", "block_details"}));
    }
}
