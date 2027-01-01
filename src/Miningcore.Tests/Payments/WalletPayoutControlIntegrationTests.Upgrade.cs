using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Miningcore.Configuration;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Tests.Persistence.Postgres;
using Miningcore.Tests.Util.Postgres;
using Xunit;

using Database = Miningcore.Tests.Util.Postgres.WalletControlTestDatabase;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    [PostgresIntegrationFact]
    public async Task CustodialPolicy_Upgrade_DirectSoloOutboxDoesNotReplaceCandidateIndexes()
    {
        await using var db = await Database.Create();
        var blocks = new BlockRepository(AutoMapperFactory.CreateMapper());
        var cluster = CapacityConfig();
        var pool = cluster.Pools.Single();
        pool.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;

        // Model a partially provisioned ledger: the outbox is intact, but a shared
        // index that looks unrelated to standalone direct mining is missing.
        await db.Admin.ExecuteAsync("DROP INDEX public.idx_blocks_auxpow_claim");
        Assert.True(await blocks.HasBitcoinDirectSoloSchemaAsync(db.Admin, default));
        async Task Check(bool repaired)
        {
            foreach(var coin in new[] { "bitcoin", "bitcoin-cash" })
            {
                pool.Coin = coin;
                pool.Template = ModuleInitializer.CoinTemplates[coin];
                pool.Extra = coin == "bitcoin" ? null : new Dictionary<string, object> { ["soloCoinbasePayout"] = true };
                Assert.True(Program.RequiresBitcoinDirectSoloPersistence(cluster));
                await Program.EnsureBitcoinDirectSoloSchemaAsync(cluster, db.Factory, blocks, default);
                Task Startup() => Program.EnsureMergedMiningSchemaAsync(cluster, db.Factory, blocks, default);
                if(repaired)
                    await Startup();
                else
                    Assert.Contains("add_auxpow_block_idempotency.sql",
                        (await Assert.ThrowsAsync<PoolStartupException>(Startup)).Message);
            }

            pool.Extra = null; // BCH without explicit opt-in stays custodial.
            Assert.False(Program.RequiresSynchronousBlockCandidatePersistence(cluster));
            await Program.EnsureMergedMiningSchemaAsync(cluster, db.Factory, blocks, default);
        }

        await Check(false);
        await db.Admin.ExecuteAsync(await File.ReadAllTextAsync(PostgresTestScripts.PathFor("add_auxpow_block_idempotency.sql")));
        await Check(true);
    }

    private static ClusterConfig UpgradePair(PayoutScheme auxiliaryScheme)
    {
        var config = CapacityConfig();
        config.Persistence = new() { Postgres = new() };
        var parent = config.Pools.Single();
        parent.Id = "upgrade-ltc";
        parent.Coin = "litecoin";
        parent.Template = ModuleInitializer.CoinTemplates[parent.Coin];
        parent.Address = "parent-address";
        parent.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
        var aux = new PoolConfig
        {
            Id = "upgrade-doge", Enabled = true, Coin = "dogecoin", Template = ModuleInitializer.CoinTemplates["dogecoin"],
            Address = "aux-address", RewardRecipients = [],
            PaymentProcessing = new() { Enabled = true, PayoutScheme = auxiliaryScheme },
        };
        parent.Extra = new Dictionary<string, object>
        {
            ["mergedMining"] = new { enabled = true, auxPoolId = aux.Id, routeRevision = 7, requireAuxAddress = true },
        };
        config.Pools = [parent, aux];
        return config;
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_Upgrade_StandaloneMergedLedgerDistinguishesLocalPauseFromWalletPause()
    {
        await using var db = await Database.Create();
        var config = UpgradePair(PayoutScheme.PROP);
        var blocks = new BlockRepository(AutoMapperFactory.CreateMapper());
        Task Startup()
        {
            var factory = new PgConnectionFactory(db.ConnectionString, pinRecoverySocket: false,
                localPayout: Program.ShouldRunPaymentProcessor(config));
            return Program.EnsureMergedMiningSchemaAsync(config, factory, blocks, default);
        }

        Assert.True(Program.IsPaymentProcessorPaused(config));
        Assert.Contains("No approved", (await Assert.ThrowsAsync<LedgerVerificationException>(Startup)).Message);
        var postgres = config.Persistence.Postgres;
        postgres.MergedMiningLedger = new string('0', 64);
        Assert.Contains("differs", (await Assert.ThrowsAsync<LedgerVerificationException>(Startup)).Message);
        postgres.MergedMiningLedger = await WalletLedger.InspectMergedApprovalAsync(db.Factory, default);
        await Startup();

        postgres.MergedMiningLedger = null;
        config.PaymentProcessing.Paused = false;
        Assert.True(Program.ShouldRunPaymentProcessor(config));
        Assert.True((await db.State()).Paused);
        await Startup();

        config = UpgradePair(PayoutScheme.SOLO);
        Assert.True(Program.IsPaymentProcessorPaused(config));
        Assert.Null(config.Persistence.Postgres.MergedMiningLedger);
        await Startup();
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_Upgrade_PayoutOnlyOwnerRequiresMatchingSoloRouteForBothWinners()
    {
        await using var db = await Database.Create();
        await db.SetPaused(false);
        var sender = UpgradePair(PayoutScheme.SOLO);
        sender.PaymentProcessing.Enabled = false;
        OrdinaryRewardPolicy.Install(sender);
        foreach(var side in sender.Pools)
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,type,status,miner,networkdifficulty,created,
                transactionconfirmationdata,reward,ordinaryrewardpolicy,mergedsoloentitlement)
                VALUES(@Id,101,@type,'pending','alice',1,now(),'proof',50,@stamp,true)",
                new { side.Id, type = side == sender.Pools[0] ? "merged-parent" : "auxpow", stamp = side.MergedRewardPolicies.Single() });

        await using var owner = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        var recorder = UpgradePair(PayoutScheme.SOLO);
        recorder.PaymentProcessing.Paused = false;
        var route = recorder.Pools[0].Extra;
        var original = route["mergedMining"];
        foreach(var mode in new[] { "matching", "missing", "revision", "address", "restored" })
        {
            if(mode == "missing")
                route.Remove("mergedMining");
            else
                route["mergedMining"] = mode is "matching" or "restored" ? original :
                    new { enabled = true, auxPoolId = recorder.Pools[1].Id, routeRevision = mode == "revision" ? 8 : 7,
                        requireAuxAddress = mode != "address" };
            OrdinaryRewardPolicy.Install(recorder);
            foreach(var side in recorder.Pools)
            {
                Task Verify() => OrdinaryRewardPolicy.VerifyAsync(db.Admin, side.Id, side.OrdinaryRewardPolicy,
                    default, side.MergedRewardPolicies);
                if(mode is "matching" or "restored")
                    await Verify();
                else
                {
                    await Assert.ThrowsAsync<PoolStartupException>(Verify);
                    var batch = WalletPayoutBatch.Create(side.Id, [new Balance { Address = "alice", Amount = 50 }]) with
                    {
                        OrdinaryRewardPolicy = side.OrdinaryRewardPolicy, MergedRewardPolicies = side.MergedRewardPolicies,
                        CheckMergedOutcomes = true,
                    };
                    Assert.False(await owner.TryBeginWalletPayoutAsync(default, batch));
                }
            }
        }
        Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
    }
}
