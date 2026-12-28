using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Miningcore;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinDirectSoloConfigurationTests
{
    [Fact]
    public void PausedMixedCluster_PreservesDirectCoinbaseRewardsAndAccounting()
    {
        var config = Program.ReadConfig(Path.Combine(AppContext.BaseDirectory,
            "examples", "litecoin_dogecoin_merged_mining_pool.json"));
        ModuleInitializer.Initialize();
        Program.AssignPoolTemplates(config.Pools, ModuleInitializer.CoinTemplates);
        var btc = CreateConfig().Pools[0];
        config.Pools = [.. config.Pools, btc];
        config.PaymentProcessing.Paused = true;
        Program.ValidateMergedMiningDeployment(config, requireAssignedTemplates: true);
        Program.ValidateBitcoinDirectSoloDeployment(config, requireAssignedTemplates: true);
        Assert.False(Program.ShouldRunPaymentProcessor(config));
        Assert.True(Program.RequiresBitcoinDirectSoloPersistence(config));
        Assert.True(BitcoinPoolConfigPolicy.ResolveSoloCoinbasePayout(btc,
            btc.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>()));
        Assert.All(config.Pools, pool => Assert.True(pool.PaymentProcessing.Enabled));
    }

    [Fact]
    public void CanonicalBitcoinSolo_DefaultsOnAndRequiresSchema()
    {
        var config = CreateConfig();
        config.Pools[0].Extra = null;

        Program.ValidateBitcoinDirectSoloDeployment(config,
            requireAssignedTemplates: true);

        Assert.True(Program.RequiresBitcoinDirectSoloPersistence(config));
        var defaults = new BitcoinPoolConfigExtra();
        Assert.Null(defaults.SoloCoinbasePayout);
        Assert.Null(defaults.Bip54Coinbase);
        Assert.True(BitcoinPoolConfigPolicy.ResolveSoloCoinbasePayout(
            config.Pools[0], defaults));
        Assert.True(BitcoinPoolConfigPolicy.ResolveBip54Coinbase(
            config.Pools[0], defaults));
    }

    [Fact]
    public async Task ExplicitFalse_RetainsCustodialSettlementWithoutSchema()
    {
        var config = CreateConfig();
        config.Pools[0].Extra["soloCoinbasePayout"] = false;

        Program.ValidateBitcoinDirectSoloDeployment(config,
            requireAssignedTemplates: true);

        Assert.False(Program.RequiresBitcoinDirectSoloPersistence(config));
        await Program.EnsureBitcoinDirectSoloSchemaAsync(config, null, null,
            CancellationToken.None);
    }

    [Fact]
    public void DisabledPool_DoesNotBindOrResolveDirectSoloPolicy()
    {
        var config = CreateConfig();
        config.Pools[0].Enabled = false;
        config.Pools[0].Extra["soloCoinbasePayout"] = true;
        config.Pools[0].Extra["maxActiveJobs"] = "not-an-integer";

        Assert.False(Program.RequiresBitcoinDirectSoloPersistence(config));
    }

    [Fact]
    public void ImplicitDefaultFailure_ExplainsCustodialOptOut()
    {
        var config = CreateConfig();
        config.Pools[0].Extra = null;
        config.Pools[0].EnableInternalStratum = false;

        var error = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateBitcoinDirectSoloDeployment(config,
                requireAssignedTemplates: true));

        Assert.Contains("defaulted to direct settlement in v0.3.0",
            error.Message, StringComparison.Ordinal);
        Assert.Contains("set soloCoinbasePayout to false",
            error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitFailure_DoesNotMisreportImplicitDefault()
    {
        var config = CreateConfig();
        config.Pools[0].EnableInternalStratum = false;

        var error = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateBitcoinDirectSoloDeployment(config,
                requireAssignedTemplates: true));

        Assert.DoesNotContain("defaulted to direct settlement",
            error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CashDirect_OfflineImportRequiresOriginalChainRegardlessOfNewJobMode()
    {
        var pool = CashConfig().Pools[0];
        var finder = pool.Address;
        pool.RecoveryRewardTerms = new JObject { ["address"] = pool.Address };
        pool.Address = null;
        pool.Extra.Clear();
        BitcoinCashDirect.VerifyJournalBinding(pool, finder);
        Assert.Throws<InvalidDataException>(() => BitcoinCashDirect.VerifyJournalBinding(pool, finder.Split(':')[1]));
        pool.Coin = "bitcoin";
        Assert.Throws<InvalidDataException>(() => BitcoinCashDirect.VerifyJournalBinding(pool, finder));
    }

    [Theory]
    [InlineData("litecoin", PayoutScheme.SOLO)]
    [InlineData("bitcoin", PayoutScheme.PPS)]
    [InlineData("bitcoin", PayoutScheme.PROP)]
    [InlineData("bitcoin", PayoutScheme.PPLNS)]
    public void Default_DoesNotEscapeCanonicalBitcoinSolo(string coin,
        PayoutScheme scheme)
    {
        var config = CreateConfig();
        config.Pools[0].Coin = coin;
        config.Pools[0].PaymentProcessing.PayoutScheme = scheme;
        config.Pools[0].Extra = null;

        Program.ValidateBitcoinDirectSoloDeployment(config,
            requireAssignedTemplates: true);

        Assert.False(Program.RequiresBitcoinDirectSoloPersistence(config));
    }

    [Fact]
    public void CanonicalBitcoinSolo_RequiresDirectSettlementSchema()
    {
        var config = CreateConfig();

        Program.ValidateBitcoinDirectSoloDeployment(config,
            requireAssignedTemplates: true);

        Assert.True(Program.RequiresBitcoinDirectSoloPersistence(config));
        Assert.True(Program.RequiresSynchronousBlockCandidatePersistence(
            config));
    }

    [Theory]
    [InlineData(PayoutScheme.PPS)]
    [InlineData(PayoutScheme.PROP)]
    [InlineData(PayoutScheme.PPLNS)]
    public void NonSoloScheme_IsRejected(PayoutScheme scheme)
    {
        var config = CreateConfig();
        config.Pools[0].PaymentProcessing.PayoutScheme = scheme;

        Assert.Contains("payoutScheme 'SOLO'",
            Assert.Throws<PoolStartupException>(() =>
                Program.ValidateBitcoinDirectSoloDeployment(config,
                    true)).Message);
    }

    [Fact]
    public void NonCanonicalTemplate_IsRejectedAfterAssignment()
    {
        var config = CreateConfig();
        config.Pools[0].Coin = "litecoin";

        Assert.Contains("canonical 'bitcoin' template",
            Assert.Throws<PoolStartupException>(() =>
                Program.ValidateBitcoinDirectSoloDeployment(config,
                    true)).Message);
    }

    [Fact]
    public void MissingPostgresOrClusterPaymentProcessing_IsRejected()
    {
        var config = CreateConfig();
        config.Pools[0].Extra = null;
        config.Persistence = null;
        var postgresError = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateBitcoinDirectSoloDeployment(config));
        Assert.Contains("requires PostgreSQL", postgresError.Message);
        Assert.Contains("defaulted to direct settlement in v0.3.0",
            postgresError.Message);

        config = CreateConfig();
        config.Pools[0].Extra = null;
        config.PaymentProcessing.Enabled = false;
        var paymentError = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateBitcoinDirectSoloDeployment(config));
        Assert.Contains("cluster-level payment processing",
            paymentError.Message);
        Assert.Contains("set soloCoinbasePayout to false",
            paymentError.Message);
    }

    [Fact]
    public void ShareRelayAndMergedMiningTopologiesAreRejected()
    {
        var config = CreateConfig();
        config.ShareRelay = new ShareRelayConfig();
        Assert.Contains("does not support share-relay",
            Assert.Throws<PoolStartupException>(() =>
                Program.ValidateBitcoinDirectSoloDeployment(config)).Message);

        config = CreateConfig();
        config.Pools[0].Extra["mergedMining"] = new Dictionary<string,
            object>
        {
            ["enabled"] = true,
            ["auxPoolId"] = "doge",
        };
        Assert.Contains("does not support merged-mining",
            Assert.Throws<PoolStartupException>(() =>
                Program.ValidateBitcoinDirectSoloDeployment(config)).Message);
    }

    [Fact]
    public void InvalidRecipientContract_IsRejectedBeforeRuntime()
    {
        var config = CreateConfig();
        config.Pools[0].RewardRecipients = new[]
        {
            new RewardRecipient { Address = "fee", Percentage = 100 },
        };

        Assert.Contains("must total less than 100%",
            Assert.Throws<PoolStartupException>(() =>
                Program.ValidateBitcoinDirectSoloDeployment(config)).Message);
    }

    [Theory]
    [InlineData("SoloCoinbasePayout", "true", "canonical casing")]
    [InlineData("soloCoinbasePayout", "\"true\"", "JSON Boolean")]
    [InlineData("soloCoinbasePayout", "1", "JSON Boolean")]
    [InlineData("soloCoinbasePayout", "null", "JSON Boolean")]
    [InlineData("soloCoinbasePayout", "{}", "JSON Boolean")]
    [InlineData("soloCoinbasePayout", "[]", "JSON Boolean")]
    public void OptionSyntax_IsStrict(string property, string value,
        string expected)
    {
        var document = JObject.Parse(
            $"{{\"pools\":[{{\"{property}\":{value}}}]}}");

        Assert.Contains(expected, Assert.Throws<JsonSerializationException>(() =>
            Program.ValidateBitcoinDirectSoloSyntax(document)).Message);
    }

    [Fact]
    public void OptionSyntax_ValidatesAlternateContainerCasing()
    {
        Assert.Throws<JsonSerializationException>(() =>
            Program.ValidateBitcoinDirectSoloSyntax(JObject.Parse(
                """{"Pools":[{"soloCoinbasePayout":"true"}]}""")));
    }

    [Fact]
    public void OptionSyntax_AcceptsCanonicalBoolean()
    {
        Program.ValidateBitcoinDirectSoloSyntax(JObject.Parse(
            "{\"pools\":[{\"soloCoinbasePayout\":true}]}"));
    }

    [Fact]
    public void ReadConfig_MiscasedOption_UsesPublicDiagnostic()
    {
        var path = Path.GetTempFileName();

        try
        {
            File.WriteAllText(path,
                "{\"pools\":[{\"SoloCoinbasePayout\":false}]}");

            var error = Assert.Throws<PoolStartupException>(() =>
                Program.ReadConfig(path, false));

            Assert.StartsWith("Configuration file error:", error.Message,
                StringComparison.Ordinal);
            Assert.Contains("canonical casing 'soloCoinbasePayout'",
                error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void FailedExtensionBinding_CannotInvertExplicitChoice()
    {
        var config = CreateConfig();
        config.Pools[0].Extra["maxActiveJobs"] = "not-an-integer";
        var bound = config.Pools[0].Extra.TryExtensionDataAs(
            out BitcoinPoolConfigExtra extra, out var bindingError);

        Assert.False(bound);
        Assert.Null(extra);
        Assert.NotNull(bindingError);
        var error = Assert.Throws<PoolStartupException>(() =>
            BitcoinPoolConfigPolicy.ResolveSoloCoinbasePayout(
                config.Pools[0], extra, bindingError));

        Assert.Contains("could not safely bind Bitcoin pool extension data",
            error.Message, StringComparison.Ordinal);
        Assert.Contains("while soloCoinbasePayout is present",
            error.Message, StringComparison.Ordinal);
        Assert.Contains("Invalid extension path: 'maxActiveJobs'",
            error.Message, StringComparison.Ordinal);
        Assert.Same(bindingError, error.InnerException);
    }

    [Fact]
    public void FailedExtensionBinding_CannotInvertBip54CompatibilityChoice()
    {
        var config = CreateConfig();
        config.Pools[0].Extra.Remove("soloCoinbasePayout");
        config.Pools[0].Extra["bip54Coinbase"] = false;
        config.Pools[0].Extra["maxActiveJobs"] = "not-an-integer";
        var bound = config.Pools[0].Extra.TryExtensionDataAs(
            out BitcoinPoolConfigExtra extra, out var bindingError);

        Assert.False(bound);
        Assert.Null(extra);
        Assert.NotNull(bindingError);
        var error = Assert.Throws<PoolStartupException>(() =>
            BitcoinPoolConfigPolicy.ResolveBip54Coinbase(
                config.Pools[0], extra, bindingError));

        Assert.Contains("could not safely bind Bitcoin pool extension data",
            error.Message, StringComparison.Ordinal);
        Assert.Contains("while bip54Coinbase is present",
            error.Message, StringComparison.Ordinal);
        Assert.Contains("Invalid extension path: 'maxActiveJobs'",
            error.Message, StringComparison.Ordinal);
        Assert.Same(bindingError, error.InnerException);
    }

    [Theory]
    [InlineData("Bip54Coinbase", "true", "canonical casing")]
    [InlineData("bip54Coinbase", "\"true\"", "JSON Boolean")]
    [InlineData("bip54Coinbase", "1", "JSON Boolean")]
    [InlineData("bip54Coinbase", "null", "JSON Boolean")]
    [InlineData("bip54Coinbase", "{}", "JSON Boolean")]
    [InlineData("bip54Coinbase", "[]", "JSON Boolean")]
    public void Bip54OptionSyntax_IsStrict(string property, string value,
        string expected)
    {
        var document = JObject.Parse(
            $"{{\"pools\":[{{\"{property}\":{value}}}]}}");

        Assert.Contains(expected, Assert.Throws<JsonSerializationException>(() =>
            Program.ValidateBitcoinBip54CoinbaseSyntax(document)).Message);
    }

    [Fact]
    public void Bip54OptionSyntax_AcceptsCanonicalBoolean()
    {
        Program.ValidateBitcoinBip54CoinbaseSyntax(JObject.Parse(
            "{\"pools\":[{\"coin\":\"bitcoin\",\"bip54Coinbase\":false}]}"));
    }

    [Fact]
    public void Bip54OptionSyntax_RejectsNonCanonicalPool()
    {
        var error = Assert.Throws<JsonSerializationException>(() =>
            Program.ValidateBitcoinBip54CoinbaseSyntax(JObject.Parse(
                "{\"pools\":[{\"coin\":\"litecoin\",\"bip54Coinbase\":false}]}")));

        Assert.Contains("exact JSON string 'bitcoin'", error.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    public void ReadConfig_Bip54OptionWithStructuredCoin_UsesPublicDiagnostic(
        string coin)
    {
        var path = Path.GetTempFileName();

        try
        {
            File.WriteAllText(path,
                $"{{\"pools\":[{{\"coin\":{coin},\"bip54Coinbase\":false}}]}}");

            var error = Assert.Throws<PoolStartupException>(() =>
                Program.ReadConfig(path, false));

            Assert.StartsWith("Configuration file error:", error.Message,
                StringComparison.Ordinal);
            Assert.Contains("exact JSON string 'bitcoin'", error.Message,
                StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExplicitBip54Option_RequiresCanonicalRuntimeIdentity()
    {
        var config = CreateConfig();
        config.Pools[0].Extra["bip54Coinbase"] = false;
        config.Pools[0].Template.CanonicalName = "Custom Bitcoin";

        var error = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateBitcoinBip54CoinbaseDeployment(config,
                requireAssignedTemplates: true));

        Assert.Contains("canonical BTC runtime template", error.Message);
    }

    [Fact]
    public void ExplicitBip54Option_AcceptsAssignedCanonicalRuntimeIdentity()
    {
        var config = CreateConfig();
        config.Pools[0].Extra["bip54Coinbase"] = false;

        Program.ValidateBitcoinBip54CoinbaseDeployment(config,
            requireAssignedTemplates: true);
    }

    [Fact]
    public void ExplicitBip54Option_RequiresTemplateAssignmentAtRuntimeGate()
    {
        var config = CreateConfig();
        config.Pools[0].Extra["bip54Coinbase"] = false;
        config.Pools[0].Template = null;

        var error = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateBitcoinBip54CoinbaseDeployment(config,
                requireAssignedTemplates: true));

        Assert.Contains("template was not assigned", error.Message);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void CashDirect_RequiresExplicitOptIn(bool? option, bool enabled)
    {
        var config = CashConfig();
        var pool = config.Pools[0];
        if(option.HasValue)
            pool.Extra["soloCoinbasePayout"] = option.Value;
        else
            pool.Extra.Remove("soloCoinbasePayout");
        Program.ValidateBitcoinDirectSoloDeployment(config, true);
        Assert.Equal(enabled, Program.RequiresBitcoinDirectSoloPersistence(config));
    }

    [Theory]
    [InlineData("addressType", "Legacy")]
    [InlineData("btStream", "other")]
    [InlineData("hasLegacyDaemon", true)]
    [InlineData("coinbaseTxComment", "custom")]
    [InlineData("bip54Coinbase", true)]
    public void CashDirect_RefusesUnsupportedContracts(string key, object value)
    {
        var config = CashConfig();
        config.Pools[0].Extra[key] = value;
        Assert.Throws<PoolStartupException>(() => Program.ValidateBitcoinDirectSoloDeployment(config, true));
    }

    [Fact]
    public void CashDirect_RejectsWrongNetworkAndAlteredScripts()
    {
        const string address = "bitcoincash:qpxz0c6fvest6g7ka6fnl7zzyakw0zq86cdndq7wlh";
        const string script = "76a9144c27e3496660bd23d6ee933ff842276ce78807d688ac";
        Assert.Equal(script, BitcoinCashDirect.Destination(address, NBitcoin.Network.Main).ScriptPubKey.ToHex());
        foreach(var invalid in new[] { address[12..], address[..^1] + "a", address.ToUpperInvariant(),
            "bitcoincash:pppa3chlvc2yj3cru67mssaw6pvxm0h9cgh69wdlmh", "14BDgNEHdr6eo8wEQSfu8uAcV6HgG2GzxH" })
            Assert.Throws<InvalidDataException>(() => BitcoinCashDirect.Destination(invalid, NBitcoin.Network.Main));
        Assert.Throws<InvalidDataException>(() => BitcoinCashDirect.Destination(address, NBitcoin.Network.RegTest));
        Assert.True(BitcoinCashDirect.ValidLogin(address + ".asic"));
        Assert.False(BitcoinCashDirect.ValidLogin(address + "..asic"));
        Assert.False(BitcoinCashDirect.ValidLogin(address + " .asic"));
        BitcoinCashDirect.ValidateEvidence(address, script, 1, "[]", null, 1);
        Assert.Throws<InvalidDataException>(() => BitcoinCashDirect.ValidateEvidence(address, "00", 1, "[]", null, 1));
    }

    [Theory]
    [InlineData("soloCoinbasePayuot")]
    [InlineData("solo_coinbase_payout")]
    [InlineData("soloCoinBasePayout")]
    [InlineData("soloCoinbasePayouts")]
    [InlineData("soloCoinbsaePayout")]
    [InlineData("soloCoinasePayout")]
    [InlineData("soloCoinbasePayou")]
    public void CashDirect_RejectsMisspelledOptionEvenAlongsideCanonical(string option)
    {
        var pool = new JObject { ["coin"] = "bitcoin-cash", [option] = true };
        var config = new JObject { ["pools"] = new JArray(pool) };
        Assert.Throws<JsonSerializationException>(() => Program.ValidateBitcoinDirectSoloSyntax(config));
        pool["soloCoinbasePayout"] = false;
        Assert.Throws<JsonSerializationException>(() => Program.ValidateBitcoinDirectSoloSyntax(config));
    }

    [Fact]
    public void CashDirect_RejectsMisplacedOptIn()
    {
        var document = JObject.Parse("""{"pools":[{"id":"cash-lab","coin":"bitcoin-cash","paymentProcessing":{"soloCoinbasePayout":true}}]}""");
        Assert.Contains("cash-lab", Assert.Throws<JsonSerializationException>(() =>
            Program.ValidateBitcoinDirectSoloSyntax(document)).Message);
    }

    [Fact]
    public void CashDirect_RejectsEverySingleEditOfProtectedOptIn()
    {
        const string key = "soloCoinbasePayout";
        var alternatives = new System.Collections.Generic.HashSet<string>();
        for(var i = 0; i < key.Length; i++)
        {
            alternatives.Add(key.Remove(i, 1));
            alternatives.Add(key[..i] + 'x' + key[(i + 1)..]);
            alternatives.Add(key[..i] + 'x' + key[i..]);
            if(i + 1 < key.Length && key[i] != key[i + 1])
                alternatives.Add(key[..i] + key[i + 1] + key[i] + key[(i + 2)..]);
        }
        alternatives.Add(key + 'x');
        alternatives.Remove(key);
        foreach(var alternative in alternatives)
        {
            var pool = new JObject { ["id"] = "cash-lab", ["coin"] = "bitcoin-cash",
                [alternative] = true };
            Assert.Contains("cash-lab", Assert.Throws<JsonSerializationException>(() =>
                Program.ValidateBitcoinDirectSoloSyntax(new JObject
                    { ["pools"] = new JArray(pool) })).Message);
            pool["soloCoinbasePayout"] = false;
            Assert.Throws<JsonSerializationException>(() =>
                Program.ValidateBitcoinDirectSoloSyntax(new JObject
                    { ["pools"] = new JArray(pool) }));
        }
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(0, 0, 0)]
    [InlineData(1000, 0, -1)]
    [InlineData(1000, 0, 65)]
    [InlineData(60001, 0, 4)]
    public void CashDirect_RejectsUnusableRefreshOrJobWindow(int refresh, int rebroadcast, int? jobs)
    {
        var config = CashConfig();
        config.Pools[0].BlockRefreshInterval = refresh;
        config.Pools[0].JobRebroadcastTimeout = rebroadcast;
        if(jobs.HasValue)
            config.Pools[0].Extra["maxActiveJobs"] = jobs.Value;
        Assert.Throws<PoolStartupException>(() =>
            Program.ValidateBitcoinDirectSoloDeployment(config, true));
    }

    [Fact]
    public void CashDirect_RequiresLocalWriterAndOneCompleteEndpoint()
    {
        foreach(var mutate in new Action<ClusterConfig>[]
        {
            c => c.Persistence.Postgres.Database = "",
            c => c.Persistence.Postgres.Host = " ",
            c => c.Persistence.Postgres.Port = 0,
            c => c.Persistence.Postgres.User = null,
            c => c.PaymentProcessing.Enabled = false,
            c => c.Pools[0].Daemons[0].Port = 65536,
            c => c.Pools[0].Daemons = [null],
            c => c.Pools[0].Daemons = [c.Pools[0].Daemons[0], new DaemonEndpointConfig()],
            c => c.Pools[0].EnableInternalStratum = false,
            c => c.Pools[0].PaymentProcessing.PayoutScheme = PayoutScheme.PPLNS,
            c => c.Pools[0].Template.Source = "other.json",
            c => c.Pools[0].RewardRecipients = [new RewardRecipient
                { Address = c.Pools[0].Address, Percentage = 0.000000001m }],
        })
        {
            var config = CashConfig();
            mutate(config);
            var error = Assert.Throws<PoolStartupException>(() => Program.ValidateBitcoinDirectSoloDeployment(config, true));
            Assert.Contains(config.Pools[0].Id, error.Message);
        }
    }

    private static ClusterConfig CashConfig()
    {
        var config = CreateConfig();
        var pool = config.Pools[0];
        pool.Coin = "bitcoin-cash";
        pool.Address = "bitcoincash:qpxz0c6fvest6g7ka6fnl7zzyakw0zq86cdndq7wlh";
        config.Persistence.Postgres = new PostgresConfig { Host = "localhost", Port = 5432, Database = "lab", User = "pool" };
        pool.Daemons = [new DaemonEndpointConfig { Host = "localhost", Port = 8332 }];
        pool.BlockRefreshInterval = 1000;
        pool.Extra["addressType"] = "BCash";
        pool.Template = new BitcoinTemplate
        {
            Family = CoinFamily.Bitcoin,
            Symbol = "BCH",
            CanonicalName = "Bitcoin-Cash",
            Source = Path.Combine(AppContext.BaseDirectory, "coins.json"),
        };
        return config;
    }

    private static ClusterConfig CreateConfig() => new()
    {
        Persistence = new PersistenceConfig { Postgres = new PostgresConfig() },
        PaymentProcessing = new ClusterPaymentProcessingConfig
        {
            Enabled = true,
        },
        Pools = new[]
        {
            new PoolConfig
            {
                Id = "btc-direct",
                Coin = "bitcoin",
                Enabled = true,
                EnableInternalStratum = true,
                Template = new BitcoinTemplate
                {
                    Family = CoinFamily.Bitcoin,
                    Symbol = "BTC",
                    CanonicalName = "Bitcoin",
                },
                PaymentProcessing = new PoolPaymentProcessingConfig
                {
                    Enabled = true,
                    PayoutScheme = PayoutScheme.SOLO,
                },
                Extra = new Dictionary<string, object>
                {
                    ["soloCoinbasePayout"] = true,
                },
            },
        },
    };
}
