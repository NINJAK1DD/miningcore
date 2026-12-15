using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Conceal;
using Miningcore.Blockchain.Cryptonote;
using Miningcore.Blockchain.Equihash;
using Miningcore.Blockchain.Xelis;
using Miningcore.Blockchain.Zano;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Persistence.Repositories;
using Miningcore.Rest;
using Miningcore.Tests.Rpc;
using Miningcore.Time;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

using Database = Miningcore.Tests.Util.Postgres.WalletControlTestDatabase;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    private sealed class WalletCompatibilityTheoryAttribute : TheoryAttribute
    {
        public WalletCompatibilityTheoryAttribute()
        {
            if(!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MININGCORE_TEST_WALLET_MANIFEST")))
                Skip = "Requires the isolated, funded wallet compatibility lab and MININGCORE_TEST_WALLET_MANIFEST";
        }
    }

    [WalletCompatibilityTheory]
    [InlineData("monero", typeof(CryptonotePayoutHandler), false)]
    [InlineData("monero", typeof(CryptonotePayoutHandler), true)]
    [InlineData("conceal", typeof(ConcealPayoutHandler), false)]
    [InlineData("conceal", typeof(ConcealPayoutHandler), true)]
    [InlineData("zano", typeof(ZanoPayoutHandler), false)]
    [InlineData("zano", typeof(ZanoPayoutHandler), true)]
    [InlineData("zcash", typeof(EquihashPayoutHandler), false)]
    [InlineData("zcash", typeof(EquihashPayoutHandler), true)]
    [InlineData("xelis", typeof(XelisPayoutHandler), false)]
    [InlineData("xelis", typeof(XelisPayoutHandler), true)]
    public async Task LiveWalletCompatibility_PauseSuccessAndLostSubmissionPreserveAccounting(string coin, Type handlerType, bool cancel)
    {
        var manifest = JObject.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("MININGCORE_TEST_WALLET_MANIFEST")));
        var fixture = (JObject)manifest[coin];
        Assert.NotNull(fixture);
        await using var db = await Database.Create();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        var methods = new ConcurrentQueue<string>();
        var responses = new ConcurrentQueue<string>();
        var loseResponse = false;
        var staleXelisHeight = false;
        var replaceWallet = false;
        var savedWallet = false;
        long unlockedCeiling = 0;
        var observedPending = false;
        var forwardedSubmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastSubmission = "";
        var sends = 0;
        async Task Forward(HttpContext context, bool wallet)
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            var request = string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
            var method = request.Value<string>("method") ?? context.Request.Path.Value;
            methods.Enqueue(method);
            var parameters = request["params"];
            var namedParameters = parameters as JObject;
            var submission = method switch
            {
                "transfer" or "transfer_split" => namedParameters?["destinations"] is JArray destinations && destinations.Count > 0,
                "sendTransaction" => namedParameters?["transfers"] is JArray transfers && transfers.Count > 0,
                "sendcurrency" => parameters is JArray send && send.Count > 1,
                "z_sendmany" => parameters is JArray args && args.Count > 1 && args.Last?.Value<string>() != "WrongPrivacyPolicy",
                "build_transaction" => namedParameters?["broadcast"]?.Value<bool>() == true,
                _ => false,
            };
            var portKey = wallet ? "walletPort" : "daemonPort";
            if(wallet && Volatile.Read(ref replaceWallet))
            {
                Assert.False(submission);
                if(method == "getaddress")
                    portKey = "replacementWalletPort";
            }
            using var outgoing = new HttpRequestMessage(new HttpMethod(context.Request.Method),
                $"http://127.0.0.1:{fixture.Value<int>(portKey)}{context.Request.Path}{context.Request.QueryString}");
            if(fixture.Value<string>("user") is { } user)
                outgoing.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + fixture.Value<string>("password"))));
            if(body.Length != 0) outgoing.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(outgoing);
            var returned = await response.Content.ReadAsStringAsync();
            var ceiling = Interlocked.Read(ref unlockedCeiling);
            if(coin == "zano" && ceiling != 0)
            {
                if(wallet && method == "getbalance")
                {
                    // Fault injection: enough to send the page and its fee,
                    // not enough to back the pending private-chain finder.
                    var limited = JObject.Parse(returned);
                    limited["result"]["unlocked_balance"] = Math.Min(ceiling, (long)limited["result"]["unlocked_balance"]);
                    returned = limited.ToString();
                }
                if(!wallet && method == "getblockheaderbyheight" &&
                    (int?)namedParameters?["height"] == fixture.Value<int>("height") - 12)
                    Volatile.Write(ref observedPending, true);
            }
            if(coin == "zano" && wallet && method == "store" && lastSubmission.Length > 0)
                Volatile.Write(ref savedWallet, JObject.Parse(returned)["result"]?["wallet_file_size"]?.Value<ulong>() > 0);
            if(method is "get_balance" or "get_topoheight" or "is_online" or "z_getbalance" or "getBalance" or "z_getoperationresult")
                responses.Enqueue(method + ": " + returned);
            if(coin == "xelis" && method == "get_topoheight" && staleXelisHeight)
            {
                var stale = JObject.Parse(returned);
                Assert.Equal(JTokenType.Integer, stale["result"].Type);
                stale["result"] = 0; // Inject stale scan metadata while retaining the real online wallet.
                returned = stale.ToString();
            }
            // Monero labels its isolated regression chain 'fakechain', while the
            // production handler accepts named networks. Only this lab metadata
            // is normalized; wallet spending requests/responses stay unmodified.
            if(!wallet && coin == "monero" && returned.Contains("fakechain", StringComparison.Ordinal))
                returned = returned.Replace("\"fakechain\"", "\"mainnet\"", StringComparison.Ordinal);
            if(submission)
            {
                Interlocked.Increment(ref sends);
                lastSubmission = returned;
                if(loseResponse)
                {
                    var envelope = JObject.Parse(returned);
                    if(envelope["error"] != null && envelope["error"].Type != JTokenType.Null)
                    {
                        context.Response.StatusCode = (int)response.StatusCode;
                        context.Response.ContentType = "application/json";
                        await context.Response.WriteAsync(returned);
                        return; // A conclusive rejection is not the response-loss injection point.
                    }
                    forwardedSubmission.TrySetResult();
                    if(cancel)
                    {
                        try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
                        catch(OperationCanceledException) { }
                    }
                    context.Abort();
                    return;
                }
            }
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(returned);
        }
        await using var daemon = await RpcDiagnosticTests.Server.Start(context => Forward(context, false));
        await using var wallet = await RpcDiagnosticTests.Server.Start(context => Forward(context, true));
        var services = new ServiceCollection(); services.AddDaemonRestClient();
        using var provider = services.BuildServiceProvider();
        var mapper = container.Resolve<IMapper>();
        var shares = new ShareRepository(mapper); var blocks = new BlockRepository(mapper);
        var balances = new BalanceRepository(mapper); var payments = new PaymentRepository(mapper);
        var bus = new MessageBus(); var clock = new StandardClock();
        var builder = new ContainerBuilder();
        builder.RegisterInstance(jsonSerializerSettings); builder.RegisterInstance(mapper);
        builder.RegisterInstance(db.Factory).As<IConnectionFactory>();
        builder.RegisterInstance(shares).As<IShareRepository>(); builder.RegisterInstance(blocks).As<IBlockRepository>();
        builder.RegisterInstance(balances).As<IBalanceRepository>(); builder.RegisterInstance(payments).As<IPaymentRepository>();
        builder.RegisterInstance(bus).As<IMessageBus>(); builder.RegisterInstance(clock).As<IMasterClock>();
        builder.RegisterInstance(provider.GetRequiredService<IHttpClientFactory>());
        builder.RegisterType<ActiveBlockGracePeriodTracker>().As<IActiveBlockGracePeriodTracker>();
        builder.RegisterType(handlerType).As<IPayoutHandler>();
        using var scope = builder.Build();
        static DaemonEndpointConfig Endpoint(RpcDiagnosticTests.Server server)
        {
            var endpoint = server.Endpoint();
            endpoint.HttpPath = null; endpoint.User = null; endpoint.Password = null;
            return endpoint;
        }
        var walletEndpoint = Endpoint(wallet); walletEndpoint.Category = "wallet";
        var daemonEndpoint = Endpoint(daemon);
        // Xelis activates its websocket connection using the configured daemon;
        // use the real endpoint so activation does not target the HTTP fault proxy.
        if(coin == "xelis") daemonEndpoint.Port = fixture.Value<int>("daemonPort");
        var config = new PoolConfig { Id = "live-" + coin, Coin = coin, Enabled = true,
            Address = fixture.Value<string>("address"), Template = ModuleInitializer.CoinTemplates[coin],
            Daemons = coin == "zcash" ? new[] { Endpoint(wallet) } : new[] { daemonEndpoint, walletEndpoint },
            Extra = new Dictionary<string, object> { ["z-address"] = fixture.Value<string>("zAddress") ?? fixture.Value<string>("address") },
            RewardRecipients = Array.Empty<RewardRecipient>(),
            PaymentProcessing = new() { Enabled = true, MinimumPayment = .01m, PayoutScheme = PayoutScheme.SOLO } };
        if(coin == "zano")
            config.Extra["zanoNetwork"] = "testnet";
        var cluster = new ClusterConfig { PaymentProcessing = new() { Enabled = true }, Pools = new[] { config } };
        if(coin == "zano")
        {
            OrdinaryRewardPolicy.Install(cluster);
            var blob = Convert.FromHexString(fixture.Value<string>("pendingBlob"));
            var nonce = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(blob.AsSpan(1));
            var header = new byte[32];
            var block = new byte[32];
            Miningcore.Native.ZanonoteBindings.GetBlobId(blob, header);
            Miningcore.Native.ZanonoteBindings.GetBlockId(blob, block);
            var hash = Convert.ToHexStringLower(block);
            var proof = $"zano-v1:{Convert.ToHexStringLower(header)}:{nonce:x16}:{hash}";
            await db.Admin.ExecuteAsync("""
                INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,transactionconfirmationdata,
                    miner,hash,created,ordinaryrewardpolicy)
                VALUES(@id,@height,1,'pending',@proof,@finder,@hash,now(),@policy)
                """, new { id = config.Id, height = fixture.Value<int>("height") - 12, proof,
                    finder = fixture.Value<string>("recipient"), hash, policy = config.OrdinaryRewardPolicy });
        }
        var handler = scope.Resolve<IPayoutHandler>();
        if(coin == "xelis")
        {
            using var offline = new HttpRequestMessage(HttpMethod.Post,
                $"http://127.0.0.1:{fixture.Value<int>("walletPort")}/json_rpc");
            offline.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(
                fixture.Value<string>("user") + ":" + fixture.Value<string>("password"))));
            offline.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":\"offline\",\"method\":\"set_offline_mode\"}", Encoding.UTF8, "application/json");
            using var result = await http.SendAsync(offline);
            var envelope = JObject.Parse(await result.Content.ReadAsStringAsync());
            Assert.True(envelope["error"] == null || envelope["error"].Type == JTokenType.Null);
        }
        await handler.ConfigureAsync(cluster, config, CancellationToken.None);
        Assert.DoesNotContain(methods, method => method is "transfer_split" or "z_shieldcoinbase" or "sendcurrency" or "z_sendmany" or "set_online_mode");
        var pool = Substitute.For<IMiningPool>(); pool.Config.Returns(config);
        // Exercise both supported formats against the pinned wallet, including
        // response loss after a real transfer. Never normalize the destination.
        var recipient = fixture.Value<string>(coin == "zano" && cancel ? "integrated" : "recipient");
        if(coin == "zano")
            Assert.Equal(cancel ? ZanoAddressKind.Integrated : ZanoAddressKind.Standard,
                ZanoAddress.Classify((ZanoCoinTemplate)config.Template, ZanoNetworkType.Test, recipient));
        var expectedPayments = coin == "zano" && !cancel ? 31 : 1;
        // This 30-block testnet predates HF4: it decomposes change by digit.
        // 30 * .1 + .09 + .01 fee leaves exactly .9 change from four coinbases.
        var firstAmount = expectedPayments > 1 ? .09m : .01m;
        await db.Factory.RunTx((connection, tx) => balances.AddAmountAsync(connection, tx, config.Id, recipient, firstAmount, "isolated wallet fixture"));
        // Exercise the real testnet wallet at the output limit with more
        // than one mined input, leaving room for its change output.
        for(var i = 1; i < expectedPayments; i++)
            await db.Factory.RunTx((connection, tx) => balances.AddAmountAsync(connection, tx, config.Id,
                TestZanoAddress(i), .1m, "isolated Zano wallet fixture"));
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
        var manager = new PayoutManager(scope, db.Factory, blocks, shares, balances, cluster, bus, lease, new ProcessStatus());
        await manager.PayoutPoolBalancesAsync(pool, config, handler, CancellationToken.None);
        Assert.Equal(0, await PaymentCount(db));
        Assert.Empty(lastSubmission);
        await db.SetPaused(false);
        if(coin == "zano")
        {
            Assert.True(fixture.Value<int>("replacementWalletPort") > 0);
            Volatile.Write(ref replaceWallet, true);
            await Assert.ThrowsAsync<TrustedPoolStartupException>(() => handler.ConfigureAsync(cluster, config, default));
            Assert.Empty(lastSubmission);
            Assert.Equal(0, await PaymentCount(db));
            Assert.Equal(firstAmount + (expectedPayments - 1) * .1m,
                await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances"));
            Volatile.Write(ref replaceWallet, false);
            await handler.ConfigureAsync(cluster, config, default);
            var deferred = ZanoPayoutHandler.ReserveDeferralCount(config.Id);
            Interlocked.Exchange(ref unlockedCeiling, expectedPayments == 1 ? 20_000_000_000 : 3_100_000_000_000);
            await manager.PayoutPoolBalancesAsync(pool, config, handler, default);
            Interlocked.Exchange(ref unlockedCeiling, 0);
            Assert.True(Volatile.Read(ref observedPending));
            Assert.Equal(deferred + 1, ZanoPayoutHandler.ReserveDeferralCount(config.Id));
            Assert.Empty(lastSubmission);
            Assert.Equal(0, await PaymentCount(db));
            Assert.Equal(0, (await db.State()).OutstandingBatches);
        }
        if(coin == "xelis")
        {
            await manager.PayoutPoolBalancesAsync(pool, config, handler, CancellationToken.None);
            Assert.Contains("set_online_mode", methods);
            Assert.Empty(lastSubmission);
            Assert.Equal(0, await PaymentCount(db));
            staleXelisHeight = true;
            await manager.PayoutPoolBalancesAsync(pool, config, handler, CancellationToken.None);
            Assert.Contains("get_topoheight", methods);
            Assert.Empty(lastSubmission);
            Assert.Equal(0, (await db.State()).OutstandingBatches);
            staleXelisHeight = false;
            output.WriteLine("Xelis: real offline-to-online activation defers spending; injected stale scan height also defers without stranding admission.");
        }
        for(var i = 0; i < 20 && await PaymentCount(db) == 0; i++)
        {
            await manager.PayoutPoolBalancesAsync(pool, config, handler, CancellationToken.None);
            if(await PaymentCount(db) == 0) await Task.Delay(1000);
        }
        Assert.True(await PaymentCount(db) == expectedPayments, $"No successful {coin} payment. Last wallet response: {lastSubmission}; reads: {string.Join("; ", responses.Distinct())}");
        Assert.Equal(0m, await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances"));
        if(coin == "zano")
            Assert.True(Volatile.Read(ref savedWallet));
        Assert.Equal(0, (await db.State()).OutstandingBatches);
        if(expectedPayments > 1)
        {
            var inputs = Assert.IsType<JArray>(JObject.Parse(lastSubmission)["result"]?["used_out_ids"]);
            Assert.True(inputs.Count > 1);
            output.WriteLine($"Zano wallet used {inputs.Count} inputs.");
        }
        output.WriteLine($"{coin}: successful live wallet submission, {expectedPayments} payment receipt(s), exact balance reset and completed admission.");
        var paidSubmission = lastSubmission;
        await db.Factory.RunTx((connection, tx) => balances.AddAmountAsync(connection, tx, config.Id, recipient, .01m, "response-loss fixture"));
        loseResponse = true;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        async Task SubmitWhenMature()
        {
            while(!forwardedSubmission.Task.IsCompleted)
            {
                await manager.PayoutPoolBalancesAsync(pool, config, handler, cancellation.Token);
                await Task.Delay(1000, cancellation.Token);
            }
        }
        var payout = SubmitWhenMature();
        try
        {
            await Task.WhenAny(forwardedSubmission.Task, payout).WaitAsync(TimeSpan.FromSeconds(85));
            if(!forwardedSubmission.Task.IsCompleted) await payout;
            Assert.True(forwardedSubmission.Task.IsCompletedSuccessfully, lastSubmission);
            if(cancel) cancellation.Cancel();
            await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() => payout);
        }
        finally
        {
            cancellation.Cancel();
            try { await payout.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch(Exception) { /* Assertions above retain the primary test outcome. */ }
        }
        Assert.False(lease.CanReleaseOwnership);
        Assert.Equal(1, (await db.State()).OutstandingBatches);
        Assert.Equal(expectedPayments, await PaymentCount(db));
        Assert.Equal(.01m, await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances"));
        await db.SetPaused(true);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.SetPaused(false));
        if(coin == "zano" && Environment.GetEnvironmentVariable("MININGCORE_ZANO_LAB_EXTENDED") == "1")
        {
            // Observe the private wallet directly, never through the fault proxy.
            // An acknowledged transaction is not evidence that the ambiguous
            // one was absent. Neither attempt may be replayed automatically.
            var hashes = new[] { paidSubmission, lastSubmission }
                .Select(x => (string)JObject.Parse(x)["result"]?["tx_hash"]).ToArray();
            Assert.True(hashes.All(x => Miningcore.Stratum.ProofHex.IsExact(x, 64) && x.Any(c => c != '0')));
            Assert.True(hashes.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2);
            await lease.DisposeAsync();
            await using var replacement = new PostgresPayoutManagerLease(db.Factory);
            Assert.False(await replacement.TryAcquireAsync(default));
            Assert.True(replacement.RequiresRecovery);
            Assert.Equal(2, Volatile.Read(ref sends));
            Assert.Equal(1, (await db.State()).OutstandingBatches);
            Assert.Equal(expectedPayments, await PaymentCount(db));
            Assert.Equal(.01m, await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances"));
            using var direct = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                { Timeout = TimeSpan.FromSeconds(15) };
            const string historyRequest = """
                {"jsonrpc":"2.0","id":"lab","method":"get_recent_txs_and_info3",
                 "params":{"offset":0,"count":100,"exclude_mining_txs":true,"exclude_unconfirmed":false,"order":"FROM_END_TO_BEGIN"}}
                """;
            using var content = new StringContent(historyRequest, Encoding.UTF8, "application/json");
            using var history = await direct.PostAsync($"http://127.0.0.1:{fixture.Value<int>("walletPort")}/json_rpc", content);
            history.EnsureSuccessStatusCode();
            var envelope = JObject.Parse(await history.Content.ReadAsStringAsync());
            Assert.True(envelope["error"]?.Type is null or JTokenType.Null);
            var transfers = Assert.IsType<JArray>(envelope["result"]?["transfers"]);
            foreach(var hash in hashes)
                Assert.True(transfers.Count(x => string.Equals((string)x["tx_hash"], hash, StringComparison.OrdinalIgnoreCase)) == 1,
                    "Expected exactly one wallet history entry per submitted Zano transaction");
            output.WriteLine($"extended: receipts={expectedPayments}, wallet matches=2, sends=2, outstanding=1, takeover refused");
        }
        output.WriteLine($"{coin}: live spending request accepted, response {(cancel ? "cancelled" : "dropped")}; no automatic retry/reset, outstanding admission and ownership retained, resume rejected.");
    }
}
