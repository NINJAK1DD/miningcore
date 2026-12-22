using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Http;
using Miningcore.Blockchain.Cryptonote;
using Miningcore.Tests.Rpc;
using Newtonsoft.Json.Linq;
using Dapper;
using Miningcore.Api.Controllers;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Blockchain.Pearl;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Tests.Blockchain.Pearl;
using Miningcore.Time;
using ShareAccountingRole = Miningcore.Blockchain.ShareAccountingRole;
using Miningcore.Tests.Blockchain.Bitcoin;
using Miningcore.Tests.Persistence.Postgres;
using Miningcore.Tests.Util.Postgres;
using Npgsql;
using NSubstitute;
using Xunit;

using Database = Miningcore.Tests.Util.Postgres.WalletControlTestDatabase;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    private async Task CheckLiabilityLedgerAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        await CheckPublicBlockPagesAsync(db);
        var factory=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString){SearchPath="overlay,public"}.ConnectionString,false,true);
        await using var lease=new PostgresPayoutManagerLease(factory);
        await db.Admin.ExecuteAsync("ALTER TABLE public.balances ENABLE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidDataException>(()=>lease.TryAcquireAsync(default));
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>("SELECT owner_id IS NULL FROM payout_manager_ownership"));
        await db.Admin.ExecuteAsync("ALTER TABLE public.balances DISABLE ROW LEVEL SECURITY");
        await db.Admin.ExecuteAsync($@"ALTER TABLE balances RENAME TO regular_balances;
            CREATE TABLE balances (LIKE regular_balances) PARTITION BY LIST(poolid);
            CREATE TABLE balance_leaf PARTITION OF balances FOR VALUES IN ('solo');
            GRANT SELECT ON balances TO {db.AppRole}");
        var parent=await db.Admin.ExecuteScalarAsync<long>("SELECT 'balances'::regclass::oid::bigint");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>lease.TryAcquireAsync(default));
        await db.Admin.ExecuteAsync("ALTER TABLE balances DETACH PARTITION balance_leaf; CREATE TABLE other_balance_leaf PARTITION OF balances FOR VALUES IN ('solo')");
        Assert.Equal(parent,await db.Admin.ExecuteScalarAsync<long>("SELECT 'balances'::regclass::oid::bigint"));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>lease.TryAcquireAsync(default));
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>("SELECT owner_id IS NULL FROM payout_manager_ownership"));
        await db.Admin.ExecuteAsync("DROP TABLE balances; DROP TABLE balance_leaf; ALTER TABLE regular_balances RENAME TO balances");
        await db.Admin.ExecuteAsync("CREATE TABLE obsolete_share_child () INHERITS (shares)");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>lease.TryAcquireAsync(default));
        await db.Admin.ExecuteAsync("DROP TABLE obsolete_share_child");
        var plain=new PgConnectionFactory(db.ConnectionString);
        await db.Admin.ExecuteAsync($"REVOKE UPDATE ON share_recovery_imports FROM {db.AppRole}");
        using(var con=await plain.OpenConnectionAsync())
        {
            var repo=new ShareRepository(AutoMapperFactory.CreateMapper());
            Assert.False(await repo.HasRecoveryImportSchemaAsync(con,default));
            await db.Admin.ExecuteAsync($"GRANT UPDATE(created) ON share_recovery_imports TO {db.AppRole}");
            Assert.True(await repo.HasRecoveryImportSchemaAsync(con,default));
        }
        await db.Admin.ExecuteAsync($"GRANT UPDATE ON share_recovery_imports TO {db.AppRole}");
        var recoveryConfig=new ClusterConfig {Persistence=new(){Postgres=new()}};
        var recoveryRepo=new ShareRepository(AutoMapperFactory.CreateMapper());
        await db.Admin.ExecuteAsync($"REVOKE UPDATE,DELETE ON shares FROM {db.AppRole}");
        Assert.Contains("SHARE UPDATE EXCLUSIVE",(await Assert.ThrowsAsync<PoolStartupException>(()=>
            Program.EnsureShareRecoverySchemaAsync(true,recoveryConfig,plain,recoveryRepo,default))).Message);
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM share_recovery_imports"));
        await db.Admin.ExecuteAsync($"GRANT UPDATE,DELETE ON shares TO {db.AppRole}");
        using(var shortMaintenance=db.Admin.BeginTransaction())
        {
            db.Admin.Execute("LOCK TABLE shares IN SHARE UPDATE EXCLUSIVE MODE",transaction:shortMaintenance);
            var preflight=Program.EnsureShareRecoverySchemaAsync(true,recoveryConfig,plain,recoveryRepo,default);
            await Task.Delay(250);
            shortMaintenance.Rollback();
            await preflight.WaitAsync(TimeSpan.FromSeconds(10));
        }
        using(var maintenance=db.Admin.BeginTransaction())
        {
            db.Admin.Execute("LOCK TABLE shares IN SHARE UPDATE EXCLUSIVE MODE",transaction:maintenance);
            Assert.Contains("shares tree is busy",(await Assert.ThrowsAsync<PoolStartupException>(()=>
                Program.EnsureShareRecoverySchemaAsync(true,recoveryConfig,plain,recoveryRepo,default))).Message);
            maintenance.Rollback();
        }
        await Program.EnsureShareRecoverySchemaAsync(true,recoveryConfig,plain,recoveryRepo,default);
        await db.Admin.ExecuteAsync($"REVOKE UPDATE ON beam_journal_receipts FROM {db.AppRole}; GRANT UPDATE(accepted,observed) ON beam_journal_receipts TO {db.AppRole}");
        await Miningcore.Tests.Blockchain.Beam.BeamLoginReadinessTests.CheckMissingPendingPrivilegeAsync(plain,
            ()=>db.Admin.ExecuteAsync($"GRANT UPDATE(outcomepending) ON beam_journal_receipts TO {db.AppRole}"));
        await db.Admin.ExecuteAsync($"GRANT UPDATE ON beam_journal_receipts TO {db.AppRole}");
        await db.Admin.ExecuteAsync("ALTER TABLE share_recovery_imports RENAME TO missing_manifest");
        Assert.Contains("share_recovery_imports",(await Assert.ThrowsAsync<InvalidDataException>(()=>lease.TryAcquireAsync(default))).Message);
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>("SELECT owner_id IS NULL FROM payout_manager_ownership"));
        await db.Admin.ExecuteAsync("ALTER TABLE missing_manifest RENAME TO share_recovery_imports");
        Assert.True(await lease.TryAcquireAsync(default));
        await db.Admin.ExecuteAsync($@"CREATE SCHEMA overlay; GRANT USAGE ON SCHEMA overlay TO {db.AppRole};
            CREATE TABLE overlay.dormant (LIKE public.balances INCLUDING ALL);
            GRANT ALL ON overlay.dormant TO {db.AppRole}");
        var mapper=AutoMapperFactory.CreateMapper();
        var shares=new ShareRepository(mapper);
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var bus=new MessageBus();
        var pool=new PoolConfig {Id="solo",Enabled=true,Template=new BitcoinTemplate {Family=CoinFamily.Bitcoin},
            PaymentProcessing=new PoolPaymentProcessingConfig {PayoutScheme=PayoutScheme.SOLO}};
        var pps=new PoolConfig {Id="pps",Enabled=true,Template=pool.Template,
            PaymentProcessing=new PoolPaymentProcessingConfig {Enabled=true,PayoutScheme=PayoutScheme.PPS}};
        var cluster=new ClusterConfig {Pools=[pool,pps],PaymentProcessing=new()};
        var b=new ContainerBuilder();
        b.RegisterModule(new AutofacModule());
        b.RegisterInstance(cluster); b.RegisterInstance(factory).As<IConnectionFactory>();
        b.RegisterInstance(mapper).As<AutoMapper.IMapper>();
        b.RegisterInstance(new ConcurrentDictionary<string,IMiningPool>());
        b.RegisterInstance(new Miningcore.Api.Responses.AdminGcStats());
        b.RegisterInstance(balances).AsImplementedInterfaces(); b.RegisterInstance(blocks).AsImplementedInterfaces();
        b.RegisterInstance(shares).AsImplementedInterfaces(); b.RegisterInstance(new MinerRepository(mapper)).AsImplementedInterfaces();
        b.RegisterInstance(new PaymentRepository(mapper)).AsImplementedInterfaces();
        b.RegisterInstance(new StandardClock()).As<IMasterClock>();
        b.RegisterInstance(new StatsRepository(mapper,new StandardClock())).AsImplementedInterfaces();
        using var services=b.Build();
        var manager=new PayoutManager(services,factory,blocks,shares,balances,cluster,bus,lease,new ProcessStatus());
        var mining=Substitute.For<IMiningPool>(); mining.Config.Returns(pool);
        var handler=Substitute.For<IPayoutHandler>();
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(4m);
        var scheme=new SOLOPaymentScheme(shares,balances);
        var id=await db.Admin.ExecuteScalarAsync<long>(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
            VALUES('solo',123,1,'pending','alice',4,'123',now()) RETURNING id");
        var block=await db.Admin.QuerySingleAsync<Block>("SELECT * FROM blocks WHERE id=@id",new{id});
        block.Status=BlockStatus.Confirmed;
        Task Confirm()=>manager.RunBlockUpdateTransactionAsync(pool,block,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,mining,block,handler,scheme,default));
        var share=new Miningcore.Blockchain.Share {PoolId=pps.Id, Miner="bob",IpAddress="127.0.0.1",SessionId="fixture",
            Created=DateTime.UtcNow,Difficulty=1,ActualDifficulty=1,ShareDifficulty=1,NetworkDifficulty=1,RewardBasisSatoshis=100_000_000,
            AccountingId=ShareAccounting.CreateId(),AccountingRole=Miningcore.Blockchain.ShareAccountingRole.Single};
        ShareAccounting.AttachPpsCreditEvidence(pps,share);
        using var recorder=new ShareRecorder(factory,mapper,services.Resolve<Newtonsoft.Json.JsonSerializerSettings>(),shares,blocks,cluster,bus);
        Task Record()=>recorder.PersistSharesCoreAsync([share]);
        var api=new AdminApiController(services);
        var dashboard=new PoolApiController(services,null) {ControllerContext=new Microsoft.AspNetCore.Mvc.ControllerContext
            {HttpContext=new Microsoft.AspNetCore.Http.DefaultHttpContext()}};
        async Task Unavailable(Func<Task> f)=>Assert.Equal(503,(await Assert.ThrowsAsync<Miningcore.Api.ApiException>(f)).ResponseStatusCode);
        await db.Admin.ExecuteAsync("ALTER TABLE overlay.dormant RENAME TO balances");
        Assert.Contains("accounting tables do not match",(await Assert.ThrowsAsync<LedgerVerificationException>(Confirm)).Message);
        Assert.Contains("accounting tables do not match",(await Assert.ThrowsAsync<LedgerVerificationException>(Record)).Message);
        await Unavailable(()=>dashboard.GetMinerInfoAsync(pool.Id,"alice"));
        await Unavailable(()=>dashboard.PageMinerPaymentsV2Async(pool.Id,"alice",0));
        var summary=await dashboard.Get(default);
        Assert.Equal(2,summary.Pools.Length);
        Assert.All(summary.Pools,p=>Assert.Null(p.TotalPaid));
        await db.Admin.ExecuteAsync($@"CREATE TABLE overlay.miner_settings (LIKE public.miner_settings INCLUDING ALL);
            GRANT ALL ON overlay.miner_settings TO {db.AppRole}; ALTER TABLE overlay.balances RENAME TO dormant");
        await Unavailable(()=>api.SetMinerSettingsAsync(pool.Id,"alice",new(){PaymentThreshold=99}));
        Assert.Equal(("pending",0L,0L,0L,0L,0L),await db.Admin.QuerySingleAsync<(string,long,long,long,long,long)>(@"SELECT
            (SELECT status FROM blocks),(SELECT count(*) FROM balances),(SELECT count(*) FROM overlay.dormant),
            (SELECT count(*) FROM share_accounting_groups),(SELECT count(*) FROM pps_share_credits),
            (SELECT count(*) FROM public.miner_settings)+(SELECT count(*) FROM overlay.miner_settings)"));
        await db.Admin.ExecuteAsync("DROP TABLE overlay.miner_settings");
        await Confirm(); await Confirm(); await Record(); await Record();
        Assert.Equal(("confirmed",4m,1m,1L,1L),await db.Admin.QuerySingleAsync<(string,decimal,decimal,long,long)>(@"SELECT
            (SELECT status FROM blocks),(SELECT amount FROM balances WHERE address='alice'),(SELECT amount FROM balances WHERE address='bob'),
            (SELECT count(*) FROM share_accounting_groups),(SELECT count(*) FROM pps_share_credits)"));
        Assert.Equal(4m,(await dashboard.GetMinerInfoAsync(pool.Id,"alice")).PendingBalance);
        await CheckDashboardSnapshotAndCancellationAsync(db, dashboard, pool.Id);
        using(var checkout = services.BeginLifetimeScope(builder =>
            builder.RegisterInstance(new DelayedDashboardCheckout(db.Factory)).AsSelf().As<IConnectionFactory>()))
        {
            var delayed = checkout.Resolve<DelayedDashboardCheckout>();
            using var cancel = new CancellationTokenSource();
            var reader = new PoolApiController(checkout, null) { ControllerContext = new()
                { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestAborted = cancel.Token } } };
            var response = reader.GetMinerInfoAsync(pool.Id, "alice");
            await delayed.FollowUp.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        await CheckQueuedLedgerRecoveryAsync(db, factory, manager);
        await CheckRecorderContinuationAsync(db, recorder, manager, mining, blocks, pool, bus);
        await CheckCommittedClassificationAsync(db, services, blocks, shares, balances, bus);

        await using var pearl=await PearlPayoutIntegrationTests.Lab.Create(true);
        var oyster=await pearl.Handler(factory);
        var recipients=await pearl.Seed();
        await db.Admin.ExecuteAsync(@"INSERT INTO pearl_payout_holds VALUES('pearl',@id,repeat('a',64));
            CREATE TABLE overlay.pearl_payout_holds (LIKE public.pearl_payout_holds INCLUDING ALL)",new{id});
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>oyster.PayoutAsync(null,recipients,default));
        Assert.Equal(0,pearl.Server.Sends);
        await db.Admin.ExecuteAsync($@"DROP TABLE overlay.pearl_payout_holds;
            CREATE TABLE overlay.pearl_payout_intents (LIKE public.pearl_payout_intents INCLUDING ALL);
            INSERT INTO overlay.pearl_payout_intents VALUES('pearl',repeat('x',64),'[]',NULL,now());
            GRANT ALL ON overlay.pearl_payout_intents TO {db.AppRole}");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>oyster.PendingRecipientsAsync(default));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>oyster.PayoutAsync(null,recipients,default));
        Assert.Equal(0,pearl.Server.Sends);
        Assert.Equal((1L,0L,1L),await db.Admin.QuerySingleAsync<(long,long,long)>(@"SELECT
            (SELECT count(*) FROM overlay.pearl_payout_intents),(SELECT count(*) FROM public.pearl_payout_intents),(SELECT count(*) FROM public.pearl_payout_holds)"));

        // Change the namespace version in begin_batch's own transaction. Verification
        // must roll everything back, not leave the operator with an uncertain send.
        await db.Admin.ExecuteAsync($@"CREATE FUNCTION public.test_admission_namespace() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
            SET search_path=pg_catalog AS $$ BEGIN GRANT CREATE ON SCHEMA public TO {db.AppRole}; RETURN NEW; END $$;
            CREATE TRIGGER regression_namespace AFTER INSERT ON miningcore_payout_control.batches
            FOR EACH ROW EXECUTE FUNCTION public.test_admission_namespace()");
        await Assert.ThrowsAsync<LedgerNamespaceChangedException>(()=>lease.TryBeginWalletPayoutAsync(default,
            new WalletPayoutBatch(pool.Id,new string('d',64)){CheckWalletTables=true}));
        Assert.True(lease.CanReleaseOwnership);
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
    }

    private async Task CheckQueuedLedgerRecoveryAsync(Database db, PgConnectionFactory factory, PayoutManager manager)
    {
        var config=CapacityConfig();
        var pps=config.Pools[0];
        var pool=new PoolConfig {Id="window", Enabled=true, Coin="bitcoin", Template=pps.Template,
            RewardRecipients=[], PaymentProcessing=new() {Enabled=true,PayoutScheme=PayoutScheme.PPLNS}};
        var auxiliary=new PoolConfig { Id="window-aux",Coin="dogecoin",Template=ModuleInitializer.CoinTemplates["dogecoin"],
            PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.SOLO} };
        pool.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=auxiliary.Id}};
        pool.MergedRewardPolicies=[OrdinaryRewardPolicy.Merged(pool,auxiliary).Parent];
        config.Pools=[pps,pool,auxiliary];
        await InstallTestRouteControlAsync(db);
        await db.Admin.ExecuteAsync("INSERT INTO miningcore_route_control.routes VALUES('shares'::regclass,'window','window-aux',1,true,'PPLNS','SOLO')");
        var created=DateTime.UtcNow.AddMinutes(-2);
        var winning=ShareAccounting.CreateId();
        Miningcore.Blockchain.Share Work(string miner)=>new() {PoolId=pool.Id, Miner=miner, Difficulty=1, ActualDifficulty=1,
            NetworkDifficulty=1, ShareDifficulty=1, IpAddress="127.0.0.1", BlockHeight=19, Created=created, PreserveCreated=true};
        foreach(var lane in new[]{"shares","blocks","pps","malformed","mixed","mixed-height","mixed-divisor","mixed-expired"})
        {
            await using var intake=new AccountingLab(db,config,recorderFactory:factory);
            await intake.Start();
            var mixed = lane.StartsWith("mixed", StringComparison.Ordinal);
            var relation=lane=="pps" || mixed ? "balances" : lane;
            var sameSchema=lane=="mixed";
            if(sameSchema)
                await db.Admin.ExecuteAsync($@"ALTER TABLE public.balances RENAME TO original_balances;
                    CREATE TABLE public.balances (LIKE public.original_balances INCLUDING ALL);
                    GRANT ALL ON public.balances TO {db.AppRole}");
            else if(lane!="malformed")
                await db.Admin.ExecuteAsync($@"CREATE TABLE overlay.{relation} (LIKE public.{relation} INCLUDING ALL);
                    GRANT ALL ON overlay.{relation} TO {db.AppRole}");
            var first=PpsShare(pps);
            var second=PpsShare(pps);
            if(lane=="pps" || mixed)
            {
                if(lane=="mixed") second.PpsCalculatedAmount /= 2; // below the offline cap, not the live entitlement
                if(lane=="mixed-height") second.BlockHeight = -1;
                if(lane=="mixed-divisor") second.NetworkDifficulty = double.Epsilon;
                if(lane=="mixed-expired") second.Created=first.Created.AddDays(-31);
                // Queue both receipts before checkout can discover the mismatch.
                await using var gate=await db.Admin.BeginTransactionAsync();
                await db.Admin.ExecuteAsync("LOCK TABLE payout_manager_ownership IN ACCESS EXCLUSIVE MODE",transaction:gate);
                var a=intake.Acknowledge(first);
                var b=intake.Acknowledge(second);
                await gate.CommitAsync();
                var refusal=await Record.ExceptionAsync(()=>Task.WhenAll(a,b).WaitAsync(TimeSpan.FromSeconds(15)));
                Assert.NotNull(refusal);
                Assert.IsNotType<TimeoutException>(refusal);
                Assert.All(new[]{a,b},response=>Assert.True(response.IsCompleted && !response.IsCompletedSuccessfully));
                Assert.Equal(0,intake.Acknowledgements);
            }
            else if(lane=="blocks")
            {
                var candidate=Work("a");
                candidate.IsBlockCandidate=true; candidate.BlockOnly=true; candidate.BlockType="merged-parent"; candidate.BlockReward=4m;
                candidate.BlockHash=new string('b',64); candidate.TransactionConfirmationData="19";
                candidate.OrdinaryRewardPolicy=pool.MergedRewardPolicies.Single();
                candidate.WinningAccountingId=Guid.ParseExact(winning,"N");
                intake.Bus.SendMessage(candidate);
            }
            else if(lane=="shares")
            {
                var a=Work("a"); a.AccountingId=winning; a.SessionId="round-winner"; a.RewardBasisSatoshis=400000000;
                a.AccountingRole=Miningcore.Blockchain.ShareAccountingRole.Single;
                intake.Bus.SendMessage(a); intake.Bus.SendMessage(Work("b"));
            }
            else
            {
                first.PpsCalculatedAmount *= 2;
                await Assert.ThrowsAsync<InvalidDataException>(()=>intake.Acknowledge(first).WaitAsync(TimeSpan.FromSeconds(15)));
            }
            await Until(()=>Task.FromResult(intake.Coordinator.IsFailStopRequested),15);
            if(lane=="malformed")
                await Assert.ThrowsAsync<InvalidDataException>(intake.Stop);
            else
                await Assert.ThrowsAsync<LedgerVerificationException>(intake.Stop);
            var quarantine=Directory.GetFiles(Path.GetDirectoryName(config.ShareRecoveryFile)!,"*.quarantine-*");
            if(lane=="malformed")
            {
                Assert.Single(quarantine);
                Assert.False(File.Exists(config.ShareRecoveryFile));
                continue;
            }
            if(mixed)
            {
                var invalid=await File.ReadAllTextAsync(Assert.Single(quarantine));
                Assert.Contains(second.AccountingId,invalid);
                Assert.DoesNotContain(first.AccountingId,invalid);
                var journal=await File.ReadAllTextAsync(config.ShareRecoveryFile);
                Assert.Contains(first.AccountingId,journal);
                Assert.DoesNotContain(second.AccountingId,journal);
                Assert.Contains(((PgConnectionFactory)PgConnectionFactory.ForPayout(factory)).JournalOrigin,journal);
            }
            else Assert.Empty(quarantine);
            Assert.True(File.Exists(config.ShareRecoveryFile));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>($"SELECT count(*) FROM {(sameSchema?"public":"overlay")}.{relation}"));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>(lane switch {
                "shares"=>"SELECT count(*) FROM public.shares WHERE poolid='window'",
                "blocks"=>"SELECT count(*) FROM public.blocks WHERE poolid='window'",
                _=>"SELECT count(*) FROM pps_share_credits WHERE accountingid=ANY(@ids)"},new {ids=new[]{Guid.Parse(first.AccountingId),Guid.Parse(second.AccountingId)}}));
            if(!sameSchema) await db.Admin.ExecuteAsync($"DROP TABLE overlay.{relation}");
            if(mixed)
            {
                if(sameSchema)
                {
                    var manifests=await db.Admin.ExecuteScalarAsync<long>("SELECT count(*) FROM share_recovery_imports");
                    await ImportWithRecoveryCli(db,config,pps,expectSuccess:false);
                    Assert.True(File.Exists(config.ShareRecoveryFile));
                    Assert.Equal((manifests,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long)>(@"SELECT
                        (SELECT count(*) FROM share_recovery_imports),(SELECT count(*) FROM public.balances),
                        (SELECT count(*) FROM pps_share_credits WHERE accountingid=@id)",new{id=Guid.Parse(first.AccountingId)}));
                    await db.Admin.ExecuteAsync("DROP TABLE public.balances; ALTER TABLE public.original_balances RENAME TO balances");
                }
                await ImportWithRecoveryCli(db,config,pps);
                await using var exact=new AccountingLab(db,config,reuseDirectory:true,recorderFactory:factory);
                await exact.Recorder.PersistSharesCoreAsync([first]);
                Assert.Equal(first.PpsCalculatedAmount,await db.Admin.QuerySingleAsync<decimal>(
                    "SELECT creditedamount FROM pps_share_credits WHERE accountingid=ANY(@ids)",
                    new { ids=new[]{Guid.Parse(first.AccountingId),Guid.Parse(second.AccountingId)} }));
                continue;
            }
            await using var replay=new AccountingLab(db,config,reuseDirectory:true,recorderFactory:factory);
            Assert.True(File.Exists(await replay.Recorder.RecoverSharesAsync(config.ShareRecoveryFile)));
            if(lane=="pps")
            {
                await replay.Recorder.PersistSharesCoreAsync([first,second]);
                Assert.Equal((2L,first.PpsCalculatedAmount.Value+second.PpsCalculatedAmount.Value),
                    await db.Admin.QuerySingleAsync<(long,decimal)>(@"SELECT count(*),(SELECT amount FROM balances
                        WHERE poolid=@id AND address=@miner) FROM pps_share_credits WHERE poolid=@id",new {id=pps.Id,miner=first.Miner}));
            }
        }
        await CheckRepeatedPpsRecordsAsync(db,pps);
        await CheckLegacyPpsRebindAndRetirementAsync(db,config,pps);
        await CheckLegacyNonPpsRetirementAsync(db,pool.Template);
        var mapper=AutoMapperFactory.CreateMapper();
        var block=await db.Admin.QuerySingleAsync<Block>("SELECT * FROM blocks WHERE poolid='window'");
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid='window'"));
        block.Status=BlockStatus.Confirmed;
        var mining=Substitute.For<IMiningPool>(); mining.Config.Returns(pool);
        var handler=Substitute.For<IPayoutHandler>();
        handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(4m);
        var scheme=new PPLNSPaymentScheme(factory,new ShareRepository(mapper),new BlockRepository(mapper),new BalanceRepository(mapper));
        Task Settle()=>manager.RunBlockUpdateTransactionAsync(pool,block,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,mining,block,handler,scheme,default));
        await Settle(); await Settle();
        Assert.Equal(new[]{("a",2m),("b",2m)},(await db.Admin.QueryAsync<(string,decimal)>(
            "SELECT address,amount FROM balances WHERE poolid='window' ORDER BY address")).ToArray());
        var one=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString)
            {Pooling=true,MaxPoolSize=1,Timeout=2,ApplicationName="pplns-prune"}.ConnectionString);
        using var services=new ContainerBuilder().Build();
        var shares=new ShareRepository(mapper);
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var notices=Substitute.For<IMessageBus>();
        var writer=new PayoutManager(services,one,blocks,shares,balances,config,notices,Substitute.For<IPayoutManagerLease>(),new ProcessStatus())
            { BeamHoldClock=new ManualTimeProvider() };
        await CheckExactSettlementAsync(db,one,writer,pool,shares,blocks,balances);
        await CheckRoundOrderAsync(db,one,writer,pool,shares,blocks,balances,notices);
        foreach(var (mode,n,network,factor,bonus,amount) in new[]{
            (PayoutScheme.PPLNSBF,60,20,3m,5,50m), (PayoutScheme.PPLNSBF,3,1,3m,0,50m),
            (PayoutScheme.PPLNS,1,1,1e-28m,0,0.1m), (PayoutScheme.PPLNSBF,1,1,1e-28m,0,0.1m)})
        {
            var id=$"precision-{mode}-{n}";
            var cfg=new PoolConfig {Id=id,Template=pool.Template,PaymentProcessing=new(){Enabled=true,PayoutScheme=mode,
                PayoutSchemeConfig=JObject.FromObject(new {factor,blockFinderPercentage=bonus})}};
            var live=Substitute.For<IMiningPool>(); live.Config.Returns(cfg);
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(amount);
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                SELECT @id,'miner-'||lpad(i::text,2,'0'),'',8,1,@network,now()-i*interval '1 second' FROM generate_series(1,@n) i;
                INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                VALUES(@id,8,1,'pending','finder',@amount,'8',now())",new{id,n,network,amount});
            var winner=await db.Admin.QuerySingleAsync<Block>("SELECT * FROM blocks WHERE poolid=@id",new{id});
            winner.Status=BlockStatus.Confirmed;
            IPayoutScheme payout=mode==PayoutScheme.PPLNS ? new PPLNSPaymentScheme(one,shares,blocks,balances) :
                new PPLNSBFPaymentScheme(one,shares,blocks,balances);
            for(var pass=0;pass<2;pass++)
                await writer.RunBlockUpdateTransactionAsync(cfg,winner,(c,t)=>writer.ApplyConfirmedBlockAsync(c,t,live,winner,handler,payout,default));
            var booked=(await db.Admin.QueryAsync<(string Address,decimal Amount)>(
                "SELECT address,amount FROM balances WHERE poolid=@id ORDER BY address",new{id})).ToArray();
            Assert.Equal(n+(bonus>0?1:0),booked.Length);
            Assert.Equal(amount,booked.Sum(x=>x.Amount));
            Assert.Equal(booked,(await db.Admin.QueryAsync<(string,decimal)>(
                "SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id})).ToArray());
            Assert.Equal("confirmed",await db.Admin.ExecuteScalarAsync<string>("SELECT status FROM blocks WHERE poolid=@id",new{id}));
            if(n==3) Assert.Equal(new[]{16.666666666667m,16.666666666667m,16.666666666666m},booked.Select(x=>x.Amount));
            if(bonus>0) Assert.Contains(("finder",2.5m),booked);
        }
        foreach(var mode in new[]{PayoutScheme.PPLNS,PayoutScheme.PPLNSBF})
        {
            var id="prune-"+mode;
            var cfg=new PoolConfig {Id=id,Template=pool.Template,PaymentProcessing=new(){Enabled=true,PayoutScheme=mode}};
            var live=Substitute.For<IMiningPool>(); live.Config.Returns(cfg);
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(4m);
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                SELECT @id,'a','',8,1,1,now()-i*interval '1 minute' FROM generate_series(1,3) i;
                INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                VALUES(@id,8,1,'pending','a',4,'8',now())",new{id});
            var winner=await db.Admin.QuerySingleAsync<Block>("SELECT * FROM blocks WHERE poolid=@id",new{id});
            winner.Status=BlockStatus.Confirmed;
            IPayoutScheme payout=mode==PayoutScheme.PPLNS ? new PPLNSPaymentScheme(one,shares,blocks,balances) :
                new PPLNSBFPaymentScheme(one,shares,blocks,balances);
            for(var pass=0;pass<2;pass++)
                await writer.RunBlockUpdateTransactionAsync(cfg,winner,(c,t)=>writer.ApplyConfirmedBlockAsync(c,t,live,winner,handler,payout,default));
            Assert.Equal((4m,2L,"confirmed"),await db.Admin.QuerySingleAsync<(decimal,long,string)>(@"SELECT
                (SELECT amount FROM balances WHERE poolid=@id),(SELECT count(*) FROM shares WHERE poolid=@id),
                (SELECT status FROM blocks WHERE poolid=@id)",new{id}));
        }
        await using(var buffered=await db.Admin.BeginTransactionAsync())
        {
            const string id="prune-PPLNS";
            var cutoff=DateTime.UtcNow;
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'a','',8,3,1,@cutoff)",new{id,cutoff},buffered);
            await one.RunTx(async (c,t)=>{
                var before=await shares.GetRoundEffortAsync(c,t,id,"a",DateTime.UnixEpoch,cutoff,default);
                Assert.Equal((2d,2d), (before.Pool.Value,before.Finder.Value));
                await buffered.CommitAsync();
                var after=await shares.GetRoundEffortAsync(c,t,id,"a",DateTime.UnixEpoch,cutoff,default);
                Assert.Equal((5d,5d), (after.Pool.Value,after.Finder.Value));
            });
        }
    }

    private static async Task CheckExactSettlementAsync(Database db,IConnectionFactory cf,PayoutManager manager,PoolConfig prototype,
        IShareRepository shares,IBlockRepository blocks,IBalanceRepository balances)
    {
        var third=new[]{16.666666666667m,16.666666666667m,16.666666666666m};
        foreach(var mode in new[]{PayoutScheme.PPLNS,PayoutScheme.PPLNSBF,PayoutScheme.PROP,PayoutScheme.SOLO})
        foreach(var test in mode switch {
            PayoutScheme.PROP => new[]{"third","uneven","split-first","split-last","below-half","half","above-half","delayed-work"}, PayoutScheme.SOLO => new[]{"solo"},
            _ => new[]{"third","tiny-two","tiny-four","fees","partial"}})
        {
            var id=$"exact-{mode}-{test}";
            var gross=test switch {"fees"=>50.00000001m,"third" or "uneven" or "delayed-work"=>50m,"split-first" or "split-last"=>10_000m,
                "below-half"=>1.0000000000004m,"half"=>1.0000000000005m,"above-half"=>1.0000000000006m,_=>1m};
            var expected=test switch {
                "third"=>third, "uneven"=>new[]{12.5m,37.5m}, "fees"=>new[]{49.99500001m}, "delayed-work"=>new[]{45m},
                "split-first" or "split-last"=>new[]{5000m,5000m},
                "tiny-two"=>new[]{0.504870979341m,0.495129020659m},
                "tiny-four"=>new[]{0.252435489671m,0.252435489671m,0.252435489670m,0.242693530988m},
                "partial"=>new[]{mode==PayoutScheme.PPLNSBF?0.375m:0.5m}, _=>new[]{1m}};
            var factor=test.StartsWith("tiny")?1e-28m:test=="partial"?2m:1m;
            var bonus=test=="partial" && mode==PayoutScheme.PPLNSBF?25:0;
            var cfg=new PoolConfig {Id=id,Template=prototype.Template,Address="pool",
                RewardRecipients=test=="fees"?[new(){Address="fee1",Percentage=0.005m},new(){Address="fee2",Percentage=0.005m}]:
                    test=="delayed-work"?[new(){Address="fee",Percentage=10m}]:[],
                PaymentProcessing=new(){Enabled=true,PayoutScheme=mode,PayoutSchemeConfig=JObject.FromObject(new {factor,blockFinderPercentage=bonus})}};
            var feeHandler=new PayoutHandlerBaseTests.TestPayoutHandler(cf,AutoMapperFactory.CreateMapper(),shares,blocks,balances,
                Substitute.For<IPaymentRepository>(),new StandardClock(),new MessageBus());
            feeHandler.Configure(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(c=>
                feeHandler.UpdateBlockRewardBalancesAsync(c.ArgAt<IDbConnection>(0),c.ArgAt<IDbTransaction>(1),c.ArgAt<IMiningPool>(2),c.ArgAt<Block>(3),default));
            var live=Substitute.For<IMiningPool>(); live.Config.Returns(cfg);
            var now=DateTime.UtcNow;
            var net=test=="tiny-two"?Math.ScaleB(1,94):test=="tiny-four"?Math.ScaleB(1,95):test=="third" || test.StartsWith("split-")?3d:1d;
            Task Share(string miner,int age,double diff=1)=>db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,@miner,'',8,@diff,@net,@created)",new{id,miner,diff,net,created=now.AddSeconds(-age)});
            if(test.StartsWith("split-"))
            {
                await Share("m0",test=="split-first"?1:5,3);
                for(var i=2;i<=4;i++) await Share("m1",i);
            }
            else if(test!="delayed-work")
                for(var i=0;i<expected.Length;i++) await Share("m"+i,i+1,test=="uneven" && i==1?3:1);
            if(mode is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF && test!="partial") await Share("outside",100);
            if(test=="solo")
            {
                await Share("m0",-1); await Share("m0",100);
                await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                    VALUES(@id,7,1,'pending','other',1,'7',@prior)",new{id,prior=now.AddSeconds(-50)});
            }
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                VALUES(@id,8,1,'pending',@miner,@gross,'8',@now)",new{id,miner=test=="solo"?"m0":"finder",gross,now});
            var winner=await db.Admin.QuerySingleAsync<Block>("SELECT * FROM blocks WHERE poolid=@id AND blockheight=8",new{id});
            winner.Status=BlockStatus.Confirmed;
            winner.Reward=gross; // Native precision from classification, not the already rounded SQL row.
            IPayoutScheme scheme=mode switch {PayoutScheme.PROP=>new PROPPaymentScheme(cf,shares,blocks,balances),
                PayoutScheme.SOLO=>new SOLOPaymentScheme(shares,balances), PayoutScheme.PPLNSBF=>new PPLNSBFPaymentScheme(cf,shares,blocks,balances),
                _=>new PPLNSPaymentScheme(cf,shares,blocks,balances)};
            if(test=="solo")
            {
                cfg.Enabled=true;
                Assert.False(RewardRecipient.WithinRewardBudget([new(){Percentage=1e-28m},new(){Percentage=100}]));
                Assert.True(RewardRecipient.WithinRewardBudget([new(){Percentage=40},new(){Percentage=60}]));
                cfg.RewardRecipients=[new(){Address="fee1",Percentage=60},new(){Address="fee2",Percentage=60}];
                Assert.Contains(new PoolConfigValidator().Validate(cfg).Errors,e=>e.PropertyName=="RewardRecipients");
                async Task Refused(IPayoutHandler h)
                {
                    await Assert.ThrowsAsync<InvalidDataException>(()=>manager.RunBlockUpdateTransactionAsync(cfg,winner,
                        (c,t)=>manager.ApplyConfirmedBlockAsync(c,t,live,winner,h,scheme,default)));
                    Assert.Equal(("pending",3L,0L,0L),await db.Admin.QuerySingleAsync<(string,long,long,long)>(@"SELECT status,
                        (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balances WHERE poolid=@id),
                        (SELECT count(*) FROM balance_changes WHERE poolid=@id) FROM blocks WHERE poolid=@id AND blockheight=8",new{id}));
                }
                await Refused(handler);
                cfg.RewardRecipients=[];
                foreach(var invalid in new[]{-1m,gross+1m})
                {
                    var bad=Substitute.For<IPayoutHandler>();
                    bad.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(invalid);
                    await Refused(bad);
                }
            }
            if(test=="delayed-work")
            {
                await manager.RunBlockUpdateTransactionAsync(cfg,winner,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,live,winner,handler,scheme,default));
                Assert.Equal(("pending",0L,0L),await db.Admin.QuerySingleAsync<(string,long,long)>(@"SELECT status,
                    (SELECT count(*) FROM balances WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id)
                    FROM blocks WHERE poolid=@id",new{id}));
                await Share("m0",1);
            }
            for(var pass=0;pass<2;pass++)
                await manager.RunBlockUpdateTransactionAsync(cfg,winner,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,live,winner,handler,scheme,default));
            var rows=(await db.Admin.QueryAsync<(string Address,decimal Amount)>("SELECT address,amount FROM balances WHERE poolid=@id ORDER BY address",new{id})).ToArray();
            Assert.Equal(rows,(await db.Admin.QueryAsync<(string,decimal)>("SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id})).ToArray());
            Assert.Equal(expected,rows.Where(r=>r.Address.StartsWith("m")).Select(r=>r.Amount));
            var booked=decimal.Round(gross,12,MidpointRounding.ToZero);
            Assert.Equal(booked,await db.Admin.ExecuteScalarAsync<decimal>("SELECT reward FROM blocks WHERE poolid=@id AND blockheight=8 AND status='confirmed'",new{id}));
            Assert.Equal(test=="partial"?expected.Sum()+bonus/100m:booked,rows.Sum(r=>r.Amount));
            if(test=="fees") Assert.Equal(new[]{0.0025m,0.0025m},rows.Where(r=>r.Address.StartsWith("fee")).Select(r=>r.Amount));
            if(bonus>0) Assert.Contains(("finder",0.25m),rows);
            if(mode is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF)
                Assert.Equal(expected.Length,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND miner<>'outside'",new{id}));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND miner='outside'",new{id}));
            if(test=="solo") Assert.Equal(new[]{-100,1}.Select(i=>now.AddSeconds(i).Ticks/10),
                (await db.Admin.QueryAsync<DateTime>("SELECT created FROM shares WHERE poolid=@id ORDER BY created",new{id})).Select(d=>d.Ticks/10));
        }
    }

    private async Task CheckRoundOrderAsync(Database db,IConnectionFactory cf,PayoutManager manager,PoolConfig prototype,
        IShareRepository shares,IBlockRepository blocks,IBalanceRepository balances,IMessageBus notices)
    {
        // Exercise the shipped migration against a legacy-shaped table without
        // changing the real ledger or manufacturing winner IDs for old rows.
        using(var con=await cf.OpenConnectionAsync())
        {
            await con.ExecuteAsync("CREATE TEMP TABLE blocks(id int); INSERT INTO blocks VALUES(1)");
            Assert.False(await blocks.HasWinningShareColumnAsync(con,default));
            var migration=(await File.ReadAllTextAsync(Miningcore.Tests.Util.Postgres.PostgresTestScripts.PathFor(
                "add_merged_winning_share.sql"))).Replace("\\set ON_ERROR_STOP on","");
            await con.ExecuteAsync(migration);
            await con.ExecuteAsync(migration);
            Assert.True(await blocks.HasWinningShareColumnAsync(con,default));
            Assert.Null(await con.QuerySingleAsync<Guid?>("SELECT winningaccountingid FROM pg_temp.blocks"));
            await con.ExecuteAsync("DROP TABLE pg_temp.blocks");
        }
        foreach(var mode in new[]{PayoutScheme.PROP,PayoutScheme.PPLNS,PayoutScheme.PPLNSBF})
        {
            var id="ordered-"+mode;
            var cfg=new PoolConfig {Id=id,Template=prototype.Template,RewardRecipients=[],
                PaymentProcessing=new(){Enabled=true,PayoutScheme=mode,PayoutSchemeConfig=JObject.FromObject(new {factor=1,blockFinderPercentage=0})}};
            var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            var cycle=0;
            handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(args=>{
                var candidates=args.Arg<Block[]>();
                foreach(var b in candidates.Where(b=>cycle>1 || b.BlockHeight!=1)) b.Status=BlockStatus.Confirmed;
                return Task.FromResult(candidates);
            });
            handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(c=>c.Arg<Block>().Reward);
            IPayoutScheme scheme=mode switch {PayoutScheme.PROP=>new PROPPaymentScheme(cf,shares,blocks,balances),
                PayoutScheme.PPLNSBF=>new PPLNSBFPaymentScheme(cf,shares,blocks,balances), _=>new PPLNSPaymentScheme(cf,shares,blocks,balances)};
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'alice','',1,1,1,now()-interval '4 minutes'),(@id,'bob','',2,1,1,now()-interval '2 minutes');
                INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                VALUES(@id,1,1,'pending','alice',50,'1',now()-interval '3 minutes'),(@id,2,1,'pending','bob',50,'2',now()-interval '1 minute')",new{id});
            for(cycle=1;cycle<=3;cycle++)
            {
                await manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
                var states=(await db.Admin.QueryAsync<string>("SELECT status FROM blocks WHERE poolid=@id ORDER BY blockheight",new{id})).ToArray();
                var rows=(await db.Admin.QueryAsync<(string,decimal)>("SELECT address,amount FROM balances WHERE poolid=@id ORDER BY address",new{id})).ToArray();
                Assert.Equal(rows,(await db.Admin.QueryAsync<(string,decimal)>("SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id})).ToArray());
                if(cycle==1)
                {
                    Assert.Equal(new[]{"pending","pending"},states); Assert.Empty(rows);
                    Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
                }
                else
                {
                    Assert.Equal(new[]{"confirmed","confirmed"},states);
                    Assert.Equal(new[]{("alice",50m),("bob",50m)},rows);
                }
            }
            // An older row imported after settlement cannot use the remaining history.
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                VALUES(@id,0,1,'pending','late',50,'0',now()-interval '8 minutes')",new{id});
            await manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
            Assert.Equal("quarantined",await db.Admin.ExecuteScalarAsync<string>("SELECT status FROM blocks WHERE poolid=@id AND blockheight=0",new{id}));
            Assert.Equal(100m,await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balance_changes WHERE poolid=@id",new{id}));
            if(mode==PayoutScheme.PROP)
            {
                await CheckMergedOrderAsync(db,cf,manager,cfg,pool,handler,scheme,blocks);
                await CheckRemoteMergedJournalAsync(db,cf,manager,cfg,pool,handler,scheme,blocks);
                await CheckKnownSoloOutcomeJournalAsync(db,manager,blocks,shares,balances,handler);
                foreach(var parentPps in new[]{true,false})
                {
                    await CheckLostMergedAdmissionAsync(db,manager,cfg.Template,scheme,blocks,parentPps);
                    await CheckLostMergedAdmissionAsync(db,manager,cfg.Template,scheme,blocks,parentPps,ambiguous:true);
                    await CheckLostMergedAdmissionAsync(db,manager,cfg.Template,scheme,blocks,parentPps,ambiguous:true,replaced:true);
                    await CheckLostMergedAdmissionAsync(db,manager,cfg.Template,scheme,blocks,parentPps,ambiguous:true,replaced:true,stranded:true);
                }
                await CheckConcurrentRoundAsync(db,cf,manager,cfg,pool,handler,scheme,blocks,notices);
            }
            await CheckAuxiliaryCutoffAsync(db,cf,manager,cfg,pool,scheme,blocks,shares,balances);
            await CheckOrdinaryCutoffAsync(db,cf,cfg,scheme,blocks,shares,balances);
            foreach(var coin in new[]{"litecoin","dogecoin"})
                await CheckOrdinaryOrderAsync(db,cf,cfg,coin,scheme,blocks,shares,balances);
            if(mode!=PayoutScheme.PPLNS) continue;

            // A long, partial window; independently compute earned units in SQL at
            // higher precision than the ledger. Isolate it from the historical
            // quarantine above. Time includes the writer COMMIT.
            var loadId=id+"-load";
            cfg.Id=loadId;
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                SELECT @loadId,'load-'||(i%40),'',3,1+i%50,1000000000000+(i/40)*1.0625,now()-i*interval '1 microsecond' FROM generate_series(0,163839) i;
                INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                VALUES(@loadId,3,1,'pending','load',10000,'load',now()+interval '1 second')",new{loadId});
            var expected=await db.Admin.ExecuteScalarAsync<decimal>(@"SELECT trunc(10000*sum((1+i%50)::numeric(40,24)/(1000000000000+(i/40)*1.0625)),12)
                FROM generate_series(0,163839) i");
            using var process=Process.GetCurrentProcess();
            var allocated=GC.GetTotalAllocatedBytes(true);
            var watch=Stopwatch.StartNew();
            await manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
            watch.Stop(); process.Refresh();
            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1),"Retarget settlement exceeded the lab transaction budget");
            output.WriteLine($"Retarget settlement (163840 shares, 4096 fractional difficulties, all 40 miners at every retarget): {watch.ElapsedMilliseconds} ms; " +
                $"{GC.GetTotalAllocatedBytes(true)-allocated} process allocated bytes; {process.PeakWorkingSet64} bytes process lifetime peak RSS");
            Assert.Equal(expected,await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balance_changes WHERE poolid=@loadId",new{loadId}));
        }
    }

    private static async Task CheckRemoteMergedJournalAsync(Database db,IConnectionFactory cf,PayoutManager manager,PoolConfig cfg,
        IMiningPool pool,IPayoutHandler handler,IPayoutScheme scheme,IBlockRepository blocks)
    {
        var id=cfg.Id="remote-prop-reservation";
        var time=DateTime.UtcNow.AddMinutes(-5);
        var config=CapacityConfig();
        cfg.Enabled=true;
        var ltc=new PoolConfig { Id="ltc-solo", Enabled=true, Template=ModuleInitializer.CoinTemplates["litecoin"], PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.SOLO},
            Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=id}} };
        config.Pools=[cfg,ltc];
        var originalTemplate=cfg.Template;
        cfg.Template=ModuleInitializer.CoinTemplates["dogecoin"];
        OrdinaryRewardPolicy.Install(config);
        await ApproveMergedSenderAsync(db,config);
        await using var sender=new AccountingLab(db,config);
        Miningcore.Blockchain.Share winning=null;
        var accepted=await Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.RecordDelayedAuxiliaryAsync(
            time,false,async ()=>{
                Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM blocks WHERE poolid=@id AND status='pending' AND transactionconfirmationdata LIKE 'merged-intake:%'",new{id}));
            },async (rows,envelope)=>{
                Assert.Single(rows).PoolId=id;
                rows[0].OrdinaryRewardPolicy=cfg.MergedRewardPolicies.Single();
                envelope.PairedShare.PoolId=id;
                envelope.IpAddress=envelope.PairedShare.IpAddress="127.0.0.1";
                winning=envelope;
                await sender.Recorder.ReserveMergedCandidatesAsync(rows,envelope,default);
            });
        accepted.PoolId=id;
        accepted.OrdinaryRewardPolicy=cfg.MergedRewardPolicies.Single();
        accepted.BlockReward=50;
        var journal=Newtonsoft.Json.JsonConvert.SerializeObject(accepted);
        await File.WriteAllLinesAsync(config.ShareRecoveryFile,[journal]);
        var later=new Block {PoolId=id,Miner="bob",Type="auxpow",BlockHeight=101,Hash=new string('c',64),
            OrdinaryRewardPolicy=cfg.MergedRewardPolicies.Single(),
            Created=time.AddSeconds(1),Reward=50,Status=BlockStatus.Pending,NetworkDifficulty=1,
            TransactionConfirmationData="coinbase",WinningAccountingId=Guid.NewGuid()};
        // No relay frame for Alice. Only the envelope in the admission transaction exists.
        foreach(var (miner,height,created,win) in new[]{("bob",101,later.Created,later.WinningAccountingId)})
            await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@win,2,repeat('A',64),@created);
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
                VALUES(@id,@miner,'',@height,1,1,@created,@win,3,5000000000)",new{id,miner,height,created,win});
        Assert.True(await blocks.InsertAsync(db.Admin,null,later));
        Task Cycle()=>manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
        // A remote classifier with only the reservation sees a truncated parent
        // header. It must not release Bob's later round before real proof arrives.
        var reservation=Assert.Single((await blocks.GetPendingBlocksForPoolAsync(db.Admin,id)).Where(b=>b.BlockHeight==100));
        var classifyBad=await new BitcoinPayoutHandlerTests().MatureAuxClassifierAsync(reservation.Hash,new string('d',158));
        await classifyBad([reservation]);
        Assert.Equal(BlockStatus.Pending,reservation.Status);
        Assert.StartsWith(AuxPowBlockConfirmation.ReservationPrefix,reservation.TransactionConfirmationData);
        await manager.RunBlockUpdateTransactionAsync(cfg,reservation,(c,t)=>blocks.UpdateBlockAsync(c,t,reservation));
        await Cycle(); await Cycle();
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>($"SELECT count(*) FROM {table} WHERE poolid=@id",new{id}));
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
        var classifyGood=await new BitcoinPayoutHandlerTests().MatureAuxClassifierAsync(reservation.Hash,new string('b',160));
        await classifyGood([reservation]);
        Assert.Equal("auxpow",reservation.Type);
        Assert.Equal("coinbase-txid",reservation.TransactionConfirmationData);
        await manager.RunBlockUpdateTransactionAsync(cfg,reservation,(c,t)=>blocks.UpdateBlockAsync(c,t,reservation));
        Assert.True(File.Exists(await sender.Recorder.RecoverSharesAsync(config.ShareRecoveryFile)));
        // The first pass resolves the reservation; only the second pass verifies
        // the wallet reward. Do not substitute the journal amount for maturity.
        await classifyGood([reservation]);
        Assert.Equal(BlockStatus.Confirmed,reservation.Status);
        Assert.Equal(50m,reservation.Reward);
        await manager.RunBlockUpdateTransactionAsync(cfg,reservation,
            (c,t)=>manager.ApplyConfirmedBlockAsync(c,t,pool,reservation,handler,scheme,default));
        await Cycle(); await Cycle();
        var retry=Path.Combine(Path.GetDirectoryName(config.ShareRecoveryFile)!,"retry.json");
        // A later journal contains repeated deliveries of the same block-only outcome.
        await File.WriteAllLinesAsync(retry,[journal,journal]);
        await sender.Recorder.RecoverSharesAsync(retry);
        await Cycle();
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(new[]{("alice",50m),("bob",50m)},(await db.Admin.QueryAsync<(string,decimal)>(
                $"SELECT address,amount FROM {table} WHERE poolid=@id ORDER BY address",new{id})).ToArray());
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status='confirmed'",new{id}));

        var rejected=new Miningcore.Blockchain.Share {PoolId=ltc.Id,BlockHeight=102,Created=time.AddMinutes(2),
            OrdinaryRewardPolicy=ltc.MergedRewardPolicies.Single(),
            Miner="alice",IsBlockCandidate=true,BlockOnly=true,BlockHash=new string('d',64),BlockType="merged-parent-uncertain",
            NetworkDifficulty=1,WinningAccountingId=Guid.NewGuid()};
        rejected.TransactionConfirmationData=AuxPowBlockConfirmation.ReservationPrefix +
            AuxPowBlockConfirmation.CreateParentUncertain(rejected.BlockHash);
        // A failure on the second insert must not expose a partial pair.
        var retryShare=winning.SnapshotForBeamReceipt();
        retryShare.PoolId=ltc.Id; retryShare.Miner=rejected.Miner; retryShare.BlockHeight=rejected.BlockHeight;
        retryShare.Created=rejected.Created; retryShare.PairedShare=winning.PairedShare.SnapshotForBeamReceipt();
        retryShare.AccountingId=rejected.WinningAccountingId.Value.ToString("N");
        retryShare.PairedShare.AccountingId=retryShare.AccountingId; retryShare.PairedShare.Created=retryShare.Created;
        await Assert.ThrowsAsync<InvalidDataException>(()=>sender.Recorder.ReserveMergedCandidatesAsync([rejected,rejected],retryShare,default));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND blockheight=102",new{id=ltc.Id}));
        await sender.Recorder.ReserveMergedCandidatesAsync([rejected],retryShare,default);
        rejected.TransactionConfirmationData=AuxPowBlockConfirmation.RejectionPrefix+rejected.TransactionConfirmationData;
        await sender.Recorder.PersistBlockCandidateAsync(rejected);
        await sender.Recorder.PersistBlockCandidateAsync(rejected);
        Assert.Equal(("orphaned",0m),await db.Admin.QuerySingleAsync<(string,decimal)>(
            "SELECT status,reward FROM blocks WHERE poolid=@id AND blockheight=102",new{id=ltc.Id}));

        // The rejected round above legitimately leaves a losing projection for
        // its next PROP winner. Use a fresh route for the isolated 25/75 round.
        var oldId=cfg.Id;
        id=cfg.Id="split-prop-25-75";
        ltc.Id="split-ltc-25-75";
        ltc.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=id}};
        OrdinaryRewardPolicy.Install(config);
        await CommissionTestRoutesAsync(db,config);
        var ending=time.AddMinutes(3);
        var proof=Guid.NewGuid();
        await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@proof,2,repeat('A',64),@ending);
            INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@id,'quarter','',103,1,1,@ending-interval '8 days');
            INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
            VALUES(@id,'finder','',103,3,1,@ending,@proof,3,5000000000)",new{id,ending,proof});
        var next=new Block {PoolId=id,Type="auxpow",BlockHeight=103,Hash=new string('e',64),Miner="finder",
            OrdinaryRewardPolicy=cfg.MergedRewardPolicies.Single(),
            Created=ending,Reward=100,Status=BlockStatus.Pending,NetworkDifficulty=1,WinningAccountingId=proof,TransactionConfirmationData="coinbase-103"};
        Assert.True(await blocks.InsertAsync(db.Admin,null,next));
        next=Assert.Single((await blocks.GetPendingBlocksForPoolAsync(db.Admin,id)).Where(x=>x.BlockHeight==103));
        next.Status=BlockStatus.Confirmed;
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        await Assert.ThrowsAsync<Miningcore.Blockchain.MergedEntitlementException>(()=>manager.RunBlockUpdateTransactionAsync(cfg,next,(_,_)=>throw new InvalidOperationException("stale allocator entered")));
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.PPS;
        var staleManager=new PayoutManager(Substitute.For<ILifetimeScope>(),cf,blocks,
            new ShareRepository(AutoMapperFactory.CreateMapper()),Substitute.For<IBalanceRepository>(),config,
            Substitute.For<IMessageBus>(),Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>staleManager.RunBlockUpdateTransactionAsync(cfg,next,(_,_)=>throw new InvalidOperationException("stale PPS allocator entered")));
        await staleManager.ProcessPoolsAsync(default); // includes the independent PPS retention transaction
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        await db.Admin.ExecuteAsync("UPDATE miningcore_route_control.routes SET revision=revision+1 WHERE auxiliary=@id",new{id});
        await Assert.ThrowsAsync<Miningcore.Blockchain.MergedEntitlementException>(()=>manager.RunBlockUpdateTransactionAsync(cfg,next,(_,_)=>throw new InvalidOperationException("old round repriced")));
        Assert.Equal(("pending",2L,0L),await db.Admin.QuerySingleAsync<(string,long,long)>(@"SELECT status,
            (SELECT count(*) FROM shares WHERE poolid=@id AND blockheight=103),
            (SELECT count(*) FROM balance_changes WHERE poolid=@id AND address IN ('quarter','finder'))
            FROM blocks WHERE id=@IdValue",new{id,IdValue=next.Id}));
        await db.Admin.ExecuteAsync("UPDATE miningcore_route_control.routes SET revision=revision-1 WHERE auxiliary=@id",new{id});
        for(var pass=0;pass<2;pass++)
            await manager.RunBlockUpdateTransactionAsync(cfg,next,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,pool,next,handler,scheme,default));
        Assert.Equal(new[]{("finder",75m),("quarter",25m)},await db.Admin.QueryAsync<(string,decimal)>(
            "SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
        cfg.Id=oldId;
        cfg.Template=originalTemplate;
        cfg.OrdinaryRewardPolicy=null;
        cfg.MergedRewardPolicies=[];
    }

    private static async Task CheckLostMergedAdmissionAsync(Database db,PayoutManager manager,CoinTemplate template,
        IPayoutScheme scheme,IBlockRepository blocks,bool parentPps,bool ambiguous=false,bool replaced=false,bool stranded=false)
    {
        var config=CapacityConfig();
        PoolConfig Side(string side,bool pps)=>new(){Id=$"crash-{parentPps}-{ambiguous}-{replaced}-{stranded}-{side}",Enabled=true,Template=template,
            PaymentProcessing=new(){Enabled=true,PayoutScheme=pps?PayoutScheme.PPS:PayoutScheme.PROP},RewardRecipients=[]};
        var parent=Side("parent",parentPps);
        var aux=Side("aux",!parentPps);
        parent.Extra=new Dictionary<string,object> { ["mergedMining"]=new Dictionary<string,object> { ["enabled"]=true, ["auxPoolId"]=aux.Id } };
        config.Pools=[parent,aux];
        await ApproveMergedSenderAsync(db,config);
        var pooled=parentPps?aux:parent;
        parent.Template=ModuleInitializer.CoinTemplates["litecoin"];
        aux.Template=ModuleInitializer.CoinTemplates["dogecoin"];
        OrdinaryRewardPolicy.Install(config);
        var pps=parentPps?parent:aux;
        var finder=parentPps?"alice":"parent-miner";
        var time=DateTime.UtcNow.AddHours(-2);
        var header=string.Concat(Enumerable.Repeat(Guid.NewGuid().ToString("N"),5));
        var alerts=new List<AdminNotification>();
        Guid win=default;
        Miningcore.Blockchain.Share row=null;
        Miningcore.Blockchain.Share ordinary=null;
        var daemonCalls=0;
        // The sender configuration was commissioned on db. Both schemas are
        // writable, but an identical deployed schema is not the approved ledger.
        await using(var copy=await Database.Create())
        await using(var redirected=new AccountingLab(copy,config))
        {
            await Assert.ThrowsAsync<LedgerVerificationException>(()=>
                Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.RecordDelayedAuxiliaryAsync(time,false,
                    ()=>{daemonCalls++;return Task.CompletedTask;},async (rows,envelope)=>{
                        row=Assert.Single(rows); row.PoolId=pooled.Id;
                        row.OrdinaryRewardPolicy=pooled.MergedRewardPolicies.Single();
                        envelope.PoolId=parent.Id; envelope.PairedShare.PoolId=aux.Id;
                        envelope.AccountingId=envelope.PairedShare.AccountingId=Guid.NewGuid().ToString("N");
                        envelope.IpAddress=envelope.PairedShare.IpAddress="127.0.0.1";
                        ordinary=envelope.CreateRelaySnapshot(envelope.Source);
                        await Assert.ThrowsAsync<LedgerVerificationException>(()=>redirected.Recorder.PersistSharesCoreAsync([ordinary]));
                        envelope.AccountingId=envelope.PairedShare.AccountingId=row.WinningAccountingId.Value.ToString("N");
                        await redirected.Recorder.ReserveMergedCandidatesAsync(rows,envelope,default);
                    },header,parent.PaymentProcessing.PayoutScheme,alerts.Add));
            Assert.Single(alerts.Where(n=>n.Subject=="Merged mining intake paused"));
            alerts.Clear();
            row.TransactionConfirmationData=AuxPowBlockConfirmation.RejectionPrefix+row.TransactionConfirmationData;
            await Assert.ThrowsAsync<LedgerVerificationException>(()=>redirected.Recorder.PersistSharesCoreAsync([row]));
            Assert.Equal(0,daemonCalls);
            Assert.Equal((0L,0L,0L,0L,0L),await copy.Admin.QuerySingleAsync<(long,long,long,long,long)>(@"SELECT
                (SELECT count(*) FROM blocks),(SELECT count(*) FROM share_accounting_groups),(SELECT count(*) FROM balances),
                (SELECT count(*) FROM shares),(SELECT count(*) FROM pps_share_credits)"));
        }
        using(var cancel=new CancellationTokenSource())
        {
            await using var sender=new AccountingLab(db,config);
            async Task Attempt(bool rollback)
            {
                await Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.RecordDelayedAuxiliaryAsync(time,false,
                    ()=>{daemonCalls++;return Task.CompletedTask;},async (rows,envelope)=>{
                        row=Assert.Single(rows);
                        row.PoolId=pooled.Id;
                        row.OrdinaryRewardPolicy=pooled.MergedRewardPolicies.Single();
                        envelope.PoolId=parent.Id; envelope.PairedShare.PoolId=aux.Id;
                        envelope.IpAddress=envelope.PairedShare.IpAddress="127.0.0.1";
                        win=row.WinningAccountingId.Value;
                        await sender.Recorder.ReserveMergedCandidatesAsync(rollback?[row,row]:rows,envelope,cancel.Token);
                        throw new IOException("sender lost commit acknowledgement"); // No dispatch or outcome journal.
                    },header,parent.PaymentProcessing.PayoutScheme,alerts.Add);
            }
            await Assert.ThrowsAsync<InvalidDataException>(()=>Attempt(true));
            foreach(var table in new[]{"share_accounting_groups","pps_share_credits"})
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>($"SELECT count(*) FROM {table} WHERE accountingid=@win",new{win}));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@id",new{id=pps.Id}));
            await Assert.ThrowsAsync<IOException>(()=>Attempt(false));
            // Same proof submitted again cannot create another share, liability, or reservation.
            await Assert.ThrowsAnyAsync<InvalidDataException>(()=>Attempt(false));
            Assert.Equal(0,daemonCalls);
            Assert.Equal(6,alerts.Count(n=>n.Importance==AdminNotificationImportance.FinancialOrSecurity &&
                n.Subject=="Merged candidate not submitted" && n.Message.Contains("height 100")));
        }
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM share_accounting_groups WHERE accountingid=@win",new{win}));
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE accountingid=@win",new{win}));
        Assert.Equal(50m,await db.Admin.QuerySingleAsync<decimal>("SELECT creditedamount FROM pps_share_credits WHERE accountingid=@win",new{win}));
        var id=pooled.Id;
        var later=new Block {PoolId=id,Type=parentPps?"auxpow":"merged-parent",BlockHeight=101,Hash=new string('e',64),
            OrdinaryRewardPolicy=pooled.MergedRewardPolicies.Single(),
            Miner="bob",Reward=50,Created=time.AddMinutes(1),NetworkDifficulty=1,Status=BlockStatus.Pending,
            TransactionConfirmationData="coinbase",WinningAccountingId=Guid.NewGuid()};
        await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@w,2,repeat('A',64),@t);
            INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
            VALUES(@id,'bob','',101,1,1,@t,@w,@role,5000000000)",new{id,t=later.Created,w=later.WinningAccountingId,role=parentPps?3:2});
        Assert.True(await blocks.InsertAsync(db.Admin,null,later));
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(pooled);
        var handler=Substitute.For<IPayoutHandler>();
        handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(c=>c.Arg<Block>().Reward);
        var mature=false;
        var classify=await new BitcoinPayoutHandlerTests().ReplacementClassifierAsync(new string('f',64));
        if(ambiguous)
        {
            await using var outcome=new AccountingLab(db,config);
            row.TransactionConfirmationData=row.TransactionConfirmationData[AuxPowBlockConfirmation.ReservationPrefix.Length..];
            await outcome.Recorder.PersistBlockCandidateAsync(row);
            if(stranded)
                Assert.Equal(1,await db.Admin.ExecuteAsync(@"UPDATE blocks SET transactionconfirmationdata=transactionconfirmationdata||':replaced-by:'||repeat('f',64)
                    WHERE poolid=@id AND blockheight=100 AND status='pending' AND winningaccountingid IS NOT NULL",new{id}));
            // A lagging daemon knows neither the winner nor a mature replacement.
            classify=await new BitcoinPayoutHandlerTests().ReplacementClassifierAsync(new string('f',64),depth:1);
            mature=true;
        }
        handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(async c=>{
            var rows=c.Arg<Block[]>();
            foreach(var b in rows)
                if(b.BlockHeight is 101 or 103) b.Status=BlockStatus.Confirmed;
                else if(mature) await classify([b]);
            return rows;
        });
        Task Cycle()=>manager.UpdatePoolBalancesAsync(pool,pooled,handler,scheme,default);
        await Cycle();
        if(ambiguous)
        {
            await Cycle(); await Cycle(); await Cycle();
            Assert.Equal(2,await db.Admin.QuerySingleAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status='pending'",new{id}));
            Assert.Equal(2,await db.Admin.QuerySingleAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
            Assert.Equal(0,await db.Admin.QuerySingleAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));
            if(replaced)
            {
                if(stranded)
                {
                    classify=await new BitcoinPayoutHandlerTests().ReplacementClassifierAsync(new string('e',64));
                    await Cycle();
                    Assert.Equal(2,await db.Admin.QuerySingleAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status='pending'",new{id}));
                }
                var canonical=new string('f',64);
                classify=await new BitcoinPayoutHandlerTests().ReplacementClassifierAsync(canonical,original:stranded && parentPps ?
                    new Miningcore.Blockchain.Bitcoin.DaemonResponses.Block { Hash=row.BlockHash,Height=100,Confirmations=-1 } : null);
                await Cycle(); await Cycle(); await Cycle();
                // Fresh database read, not the classifier's mutated in-memory row.
                using var reloaded=await db.AdminFactory.OpenConnectionAsync();
                Assert.Equal(("orphaned",row.TransactionConfirmationData+":replaced-by:"+canonical),
                    await reloaded.QuerySingleAsync<(string,string)>("SELECT status,transactionconfirmationdata FROM blocks WHERE poolid=@id AND blockheight=100",new{id}));
                Assert.Empty(await blocks.GetPendingBlocksForPoolAsync(reloaded,id));
                Assert.Equal(new[]{("bob",25m),(finder,25m)}.OrderBy(x=>x.Item1),
                    await reloaded.QueryAsync<(string,decimal)>("SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
                return;
            }
            classify=await new BitcoinPayoutHandlerTests().MatureAuxClassifierAsync(row.BlockHash,header);
            await Cycle(); await Cycle(); await Cycle();
            Assert.Equal(new[]{("bob",50m),(finder,50m)}.OrderBy(x=>x.Item1),
                await db.Admin.QueryAsync<(string,decimal)>("SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
            // Same ordinary work rejected on the copy: two projections and one
            // PPS liability on the approved ledger, including after redelivery.
            await using var healthy=new AccountingLab(db,config);
            await healthy.Recorder.WriteRecoveryJournalAsync([ordinary]);
            var splitFile=Path.Combine(Path.GetDirectoryName(config.ShareRecoveryFile)!,"split-sender-copy.txt");
            File.Copy(config.ShareRecoveryFile,splitFile);
            var bytes=await File.ReadAllBytesAsync(splitFile);
            Assert.Contains("merged:"+config.Persistence.Postgres.MergedMiningLedger,await File.ReadAllTextAsync(splitFile));
            await using(var other=await Database.Create())
            {
                var otherApproval=await WalletLedger.InspectMergedApprovalAsync(other.Factory,default);
                var remote=CapacityConfig();
                remote.Pools=[parent,aux];
                await ApproveMergedSenderAsync(other,remote);
                using var publisher=new ShareRelay(config,new MessageBus());
                var (envelope,format)=publisher.PrepareEnvelope(ordinary);
                Assert.Equal(ShareRelay.WireFormat.LedgerBound,format);
                using var payload=new MemoryStream();
                ProtoBuf.Serializer.Serialize(payload,envelope);
                payload.Position=0;
                var delivered=ProtoBuf.Serializer.Deserialize<Miningcore.Blockchain.Share>(payload);
                Assert.Equal(config.Persistence.Postgres.MergedMiningLedger,delivered.RelayLedger);
                Assert.False(ShareReceiver.BindRelayOrigin(delivered,parent.Id,format,true,otherApproval));
                Assert.Null(delivered.RecoveryOriginLedger);
                Assert.False(ShareReceiver.BindRelayOrigin(delivered,parent.Id,ShareRelay.WireFormat.ProtocolBuffersAccounting,true,
                    config.Persistence.Postgres.MergedMiningLedger));
                Assert.True(ShareReceiver.BindRelayOrigin(delivered,parent.Id,format,true,config.Persistence.Postgres.MergedMiningLedger));
                ShareReceiver.NormalizeCreatedTimestamp(delivered,ordinary.Created);
                ShareReceiver.NormalizeCreatedTimestamp(delivered.PairedShare,ordinary.Created);
                await using(var wrong=new AccountingLab(other,remote))
                    await Assert.ThrowsAsync<LedgerVerificationException>(()=>wrong.Recorder.PersistSharesCoreAsync([delivered]));
                await ImportWithRecoveryCli(other,config,parent,false,splitFile,otherApproval,"different merged payout ledger");
                Assert.Equal(bytes,await File.ReadAllBytesAsync(splitFile));
                Assert.Equal(0L,await other.Admin.QuerySingleAsync<long>(@"SELECT
                    (SELECT count(*) FROM shares)+(SELECT count(*) FROM share_accounting_groups)+(SELECT count(*) FROM balances)+
                    (SELECT count(*) FROM balance_changes)+(SELECT count(*) FROM pps_share_credits)+(SELECT count(*) FROM pps_credit_remainders)+
                    (SELECT count(*) FROM share_recovery_imports)"));
            }
            await ImportWithRecoveryCli(db,config,parent,true,splitFile,config.Persistence.Postgres.MergedMiningLedger);
            Assert.False(File.Exists(splitFile));
            await healthy.Recorder.PersistSharesCoreAsync([ordinary]);
            Assert.Equal((1L,2L,1L),await db.Admin.QuerySingleAsync<(long,long,long)>(@"SELECT
                (SELECT count(*) FROM share_accounting_groups WHERE accountingid=@a),
                (SELECT count(*) FROM shares WHERE accountingid=@a),
                (SELECT count(*) FROM pps_share_credits WHERE accountingid=@a)",new{a=Guid.Parse(ordinary.AccountingId)}));
            return;
        }
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@id",new{id}));
        mature=true;
        await Cycle(); await Cycle();
        foreach(var table in new[]{"balances","balance_changes"})
        {
            Assert.Equal(new[]{("bob",25m),(finder,25m)}.OrderBy(x=>x.Item1),
                await db.Admin.QueryAsync<(string,decimal)>($"SELECT address,amount FROM {table} WHERE poolid=@id ORDER BY address",new{id}));
            Assert.Equal(50m,await db.Admin.QuerySingleAsync<decimal>($"SELECT amount FROM {table} WHERE poolid=@id",new{id=pps.Id}));
        }
        // After the later payout, contrary sender evidence must not revive the orphan.
        await using var restarted=new AccountingLab(db,config);
        row.BlockType=later.Type;
        row.TransactionConfirmationData=parentPps?AuxPowBlockConfirmation.CreatePending(row.BlockHash):"coinbase";
        var journal=Newtonsoft.Json.JsonConvert.SerializeObject(row);
        await File.WriteAllLinesAsync(config.ShareRecoveryFile,[journal,journal]);
        await restarted.Recorder.RecoverSharesAsync(config.ShareRecoveryFile);
        await Cycle();
        var held=await db.Admin.QuerySingleAsync<string>("SELECT transactionconfirmationdata FROM blocks WHERE poolid=@id AND blockheight=100 AND status='quarantined'",new{id});
        Assert.Contains("replaced-by:",held); Assert.Contains(row.TransactionConfirmationData,held);
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));

        // A pre-maturity chain reorg after acceptance is normal. Replaying the
        // old accepted receipt must not revive it or prevent the next payout.
        id=pooled.Id=row.PoolId=id+"-reorg";
        await CommissionFixtureRoundAsync(db,pooled);
        config.Pools=[pooled];
        row.BlockHeight=103; row.Created=later.Created.AddSeconds(1); row.BlockHash=new string('9',64);
        row.WinningAccountingId=Guid.NewGuid();
        row.TransactionConfirmationData=parentPps?AuxPowBlockConfirmation.CreatePending(row.BlockHash):"another-coinbase";
        await restarted.Recorder.PersistBlockCandidateAsync(row);
        var classified=await db.Admin.QuerySingleAsync<Block>("SELECT * FROM blocks WHERE poolid=@id AND blockheight=103",new{id});
        classified.Status=BlockStatus.Orphaned;
        classified.Reward=0;
        await manager.RunBlockUpdateTransactionAsync(pooled,classified,(c,t)=>blocks.UpdateBlockAsync(c,t,classified));
        await restarted.Recorder.PersistBlockCandidateAsync(row);
        Assert.Equal("orphaned",await db.Admin.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid=@id AND blockheight=103",new{id}));
        later.PoolId=id; later.BlockHeight=103; later.Created=row.Created.AddSeconds(1); later.Status=BlockStatus.Pending;
        later.WinningAccountingId=Guid.NewGuid();
        await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@w,2,repeat('A',64),@t);
            INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
            VALUES(@id,'bob','',103,1,1,@t,@w,@role,5000000000)",new{id,t=later.Created,w=later.WinningAccountingId,role=parentPps?3:2});
        Assert.True(await blocks.InsertAsync(db.Admin,null,later));
        await Cycle(); await Cycle();
        Assert.Equal(50m,await db.Admin.QuerySingleAsync<decimal>("SELECT amount FROM balance_changes WHERE poolid=@id",new{id}));
    }

    private static async Task ApproveMergedSenderAsync(Database db,ClusterConfig config)
    {
        config.Persistence ??= new();
        config.Persistence.Postgres ??= new();
        config.Persistence.Postgres.MergedMiningLedger=await WalletLedger.InspectMergedApprovalAsync(db.Factory,default);
        await CommissionTestRoutesAsync(db,config);
    }

    internal static async Task CommissionTestRoutesAsync(Database db,ClusterConfig config)
    {
        var routes=new ShareRelay.MergedRoutes(config).Contracts.ToArray();
        if(routes.Length==0) return;
        await InstallTestRouteControlAsync(db);
        foreach(var route in routes)
            await db.Admin.ExecuteAsync(@"DELETE FROM miningcore_route_control.routes WHERE parent=@Parent OR auxiliary=@Auxiliary;
                INSERT INTO miningcore_route_control.routes VALUES ('shares'::regclass,@Parent,@Auxiliary,@Revision,@RequireAuxAddress,@ParentScheme,@AuxiliaryScheme)",route);
    }

    private static async Task InstallTestRouteControlAsync(Database db)
    {
        if(!await db.Admin.ExecuteScalarAsync<bool>("SELECT to_regnamespace('miningcore_route_control') IS NOT NULL"))
        {
            await db.Admin.ExecuteAsync("SELECT set_config('miningcore.route_runtime_roles',json_build_array(@role::text)::text,false)",new {role=db.AppRole});
            await db.Admin.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Ops","create-merged-route-control.sql")));
            await db.Admin.ExecuteAsync($"GRANT USAGE ON SCHEMA miningcore_route_control TO {db.AppRole}; GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA miningcore_route_control TO {db.AppRole}");
        }
    }

    [PostgresIntegrationFact]
    public async Task MergedEntitlement_UsesRecordedPolicy()
    {
        await CheckPartitionedRelayWinnerAsync();
        await using var db=await Database.Create();
        await using var offline=new AccountingLab(db,CapacityConfig(),recorderFactory:new PgConnectionFactory(db.ConnectionString,false,true));
        var noLease=await Assert.ThrowsAsync<PostgresConnectionException>(()=>offline.Recorder.VerifyMergedIntakeAsync("ltc","doge",false,true,default));
        Assert.Equal(PostgresConnectFailure.PayoutEndpointMismatch,noLease.Category);
        await Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.AssertSoloReadyWithoutLeaseAsync(offline.Recorder);
        var repo=new BlockRepository(AutoMapperFactory.CreateMapper());
        var solo=new Block {PoolId="solo",BlockHeight=1,Type="auxpow",Hash=new string('a',64),Miner="finder",
            Created=DateTime.UtcNow,Status=BlockStatus.Pending,NetworkDifficulty=1,TransactionConfirmationData="coinbase",MergedSoloEntitlement=true};
        Assert.True(await repo.InsertAsync(db.Admin,null,solo));
        var recorded=Assert.Single(await repo.GetPendingBlocksForPoolAsync(db.Admin,solo.PoolId));
        await db.Factory.RunTx(async(c,t)=>{
            await Miningcore.Blockchain.MergedRouteContract.VerifySettlementAsync(c,t,recorded,"SOLO");
            await Assert.ThrowsAsync<Miningcore.Blockchain.MergedEntitlementException>(()=>Miningcore.Blockchain.MergedRouteContract.VerifySettlementAsync(c,t,recorded,"PPS"));
            recorded.MergedSoloEntitlement=false;
            await Assert.ThrowsAsync<Miningcore.Blockchain.MergedEntitlementException>(()=>Miningcore.Blockchain.MergedRouteContract.VerifySettlementAsync(c,t,recorded,"SOLO"));
        });
        await CheckLegacySoloProgressAsync(db);
        await CheckSharedSoloFindersAsync(db);
        await CheckInvertedSoloEvidenceAsync(db);
        await InstallTestRouteControlAsync(db);
        await db.Admin.ExecuteAsync(@"CREATE SCHEMA side; CREATE TABLE side.blocks (LIKE public.blocks);
            CREATE TABLE side.shares(poolid text,created timestamptz); INSERT INTO side.shares VALUES('pps',now()-interval '1 month')");
        using(var t=db.Admin.BeginTransaction())
        {
            await db.Admin.ExecuteAsync("SET LOCAL search_path=side,public",transaction:t);
            await Miningcore.Blockchain.MergedRouteContract.VerifySoloAsync(db.Admin,t,"side-ltc","side-doge",default);
            var pruned=await new ShareRepository(AutoMapperFactory.CreateMapper()).PruneSharesBeforeInclusiveAsync(db.Admin,t,"pps",DateTime.UtcNow,10,default);
            Assert.Equal(1,pruned.PrunedRows);
            t.Commit();
        }
        await db.Admin.ExecuteAsync(@"INSERT INTO miningcore_route_control.routes VALUES('shares'::regclass,'parent','aux',1,true,'SOLO','PROP');
            CREATE FUNCTION pg_temp.omit_capture() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN DELETE FROM miningcore_route_control.rounds WHERE block_id=NEW.id AND blocks_root=TG_RELID; RETURN NULL; END $$;
            CREATE TRIGGER z_fixture AFTER INSERT ON blocks FOR EACH ROW EXECUTE FUNCTION pg_temp.omit_capture()");
        var unbound=new Block {PoolId="aux",BlockHeight=2,Type="auxpow",Hash=new string('b',64),Miner="finder",
            Created=DateTime.UtcNow,Status=BlockStatus.Pending,NetworkDifficulty=1,TransactionConfirmationData="coinbase"};
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>repo.InsertAsync(db.Admin,null,unbound));
        Assert.Empty(await repo.GetPendingBlocksForPoolAsync(db.Admin,"aux"));

        var restored=Environment.GetEnvironmentVariable("MININGCORE_TEST_RESTORED_DATABASE");
        if(restored==null) return; // Real combined-host lease test above also runs without an external restore fixture.
        Assert.Matches("^route_[0-9a-f]{32}$",restored);
        var settings=new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES")){Database=restored};
        var cf=new PgConnectionFactory(settings.ConnectionString);
        using var con=await cf.OpenConnectionAsync();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper); var shares=new ShareRepository(mapper); var balances=new BalanceRepository(mapper);
        var cluster=CapacityConfig(); var cfg=cluster.Pools.Single(); cfg.Id="doge"; cfg.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        using var services=new ContainerBuilder().Build();
        var manager=new PayoutManager(services,cf,blocks,shares,balances,cluster,new MessageBus(),Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(cfg);
        var handler=Substitute.For<IPayoutHandler>();
        handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(100m);
        var winner=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(con,"doge"));
        winner.Status=BlockStatus.Confirmed;
        var scheme=new PROPPaymentScheme(cf,shares,blocks,balances);
        for(var pass=0;pass<2;pass++)
            await manager.RunBlockUpdateTransactionAsync(cfg,winner,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,pool,winner,handler,scheme,default));
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(new[]{("finder",75m),("quarter",25m)},await con.QueryAsync<(string,decimal)>($"SELECT address,amount FROM {table} WHERE poolid='doge' ORDER BY address"));
        Assert.Equal("confirmed",await con.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid='doge'"));
    }

    private static async Task CommissionFixtureRoundAsync(Database db,PoolConfig pool)
    {
        await InstallTestRouteControlAsync(db);
        await db.Admin.ExecuteAsync(@"INSERT INTO miningcore_route_control.routes VALUES('shares'::regclass,
            'parent-'||@Id,@Id,1,true,'SOLO',@scheme)",new {pool.Id,scheme=pool.PaymentProcessing.PayoutScheme.ToString()});
    }

    private static async Task CheckPartitionedRelayWinnerAsync()
    {
        await using var db=await Database.Create();
        var cluster=CapacityConfig();
        var parent=cluster.Pools.Single();
        parent.Id="ltc-solo"; parent.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        var aux=new PoolConfig {Id="doge-solo",Enabled=true,Template=parent.Template,PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.PPLNS}};
        parent.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=aux.Id}};
        cluster.Pools=[parent,aux];
        cluster.ShareRelay=new ShareRelayConfig();
        cluster.Persistence=new(){Postgres=new()};
        var appendix=await File.ReadAllTextAsync(PostgresTestScripts.PathFor("createdb_postgresql_11_appendix.sql"));
        await db.Admin.ExecuteAsync(appendix.Replace(@"\set ON_ERROR_STOP on","").Replace("SET ROLE miningcore;", $"SET ROLE {db.OwnerRole};"));
        await db.Admin.ExecuteAsync($@"CREATE TABLE ltc_leaf PARTITION OF shares FOR VALUES IN ('ltc-solo');
            CREATE TABLE doge_leaf PARTITION OF shares FOR VALUES IN ('doge-solo');
            GRANT SELECT,INSERT,UPDATE,DELETE ON shares,ltc_leaf,doge_leaf TO {db.AppRole}");
        var shares=new ShareRepository(AutoMapperFactory.CreateMapper());
        Assert.True(Program.RequiresShareAccountingPersistence(cluster));
        foreach(var (leaf,id) in new[]{("ltc_leaf",parent.Id),("doge_leaf",aux.Id)})
        {
            await db.Admin.ExecuteAsync($"ALTER TABLE shares DETACH PARTITION {leaf}");
            var stopped=await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureSharePartitionsAsync(false,cluster,db.Factory,shares,default));
            Assert.Contains(id,stopped.Message);
            await db.Admin.ExecuteAsync($"ALTER TABLE shares ATTACH PARTITION {leaf} FOR VALUES IN ('{id}')");
        }
        await Program.EnsureSharePartitionsAsync(false,cluster,db.Factory,shares,default);
        await Program.EnsureShareAccountingSchemaAsync(cluster,db.Factory,shares,default);
        await ApproveMergedSenderAsync(db,cluster);
        await using var lab=new AccountingLab(db,cluster);
        var submissions=0;
        await Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.RecordDelayedAuxiliaryAsync(DateTime.UtcNow,false,async ()=>{
            Assert.Equal((1L,1L,1L),await db.Admin.QuerySingleAsync<(long,long,long)>("SELECT (SELECT count(*) FROM ltc_leaf),(SELECT count(*) FROM doge_leaf),(SELECT count(*) FROM blocks)"));
            submissions++;
        },async (rows,envelope)=>{
            envelope.IpAddress=envelope.PairedShare.IpAddress="127.0.0.1";
            await lab.Recorder.ReserveMergedCandidatesAsync(rows,envelope,default);
        });
        Assert.Equal(1,submissions);
    }

    private static async Task CheckInvertedSoloEvidenceAsync(Database db)
    {
        var mapper = AutoMapperFactory.CreateMapper();
        var shares = new ShareRepository(mapper);
        var blocks = new BlockRepository(mapper);
        foreach(var beam in new[]{false,true})
        foreach(var status in new[]{"pending","quarantined"})
        {
            var id=$"solo-evidence-{beam}-{status}";
            var other=id+"-other-parent";
            var time=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata)
                VALUES(@id,99,@time-interval '1 minute','confirmed','alice',1,'old'),
                      (@id,101,@time+interval '300 milliseconds',@status,'alice',1,'lower'),
                      (@id,102,@time,'confirmed','alice',1,'higher');
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'alice','',99,1,1,@time-interval '2 minutes'),
                      (@id,'alice','',100,1,1,@time-interval '3 seconds'),
                      (@id,'alice','',101,2,1,@time-interval '2 seconds'),
                      (@id,'dan','',101,3,1,@time-interval '1 second'),
                      (@other,'alice','',101,1,1,@time)",new{id,other,time,status});
            Task Clean(string pool,string miner) => db.Factory.RunTx((c,t)=>beam ?
                shares.DeleteSettledBeamSoloSharesAsync(c,t,pool,miner,102,time,default) :
                shares.DeleteSettledSoloSharesAsync(c,t,pool,miner,102,time,default));
            async Task CheckEffort()
            {
                var end=time.AddMilliseconds(300);
                var previous=await blocks.GetBlockBeforeAsync(db.Admin,id,[BlockStatus.Confirmed],end,maxHeight:101);
                Assert.Equal(99UL,previous.BlockHeight);
                Assert.Equal((6d,3d),await shares.GetRoundEffortAsync(db.Admin,null,id,"alice",previous.Created,end,default,101,99));
            }
            await CheckEffort();
            await Clean(id,"alice");
            await CheckEffort();
            await Clean(id,"dan");
            await CheckEffort();
            await Clean(other,"alice");
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@other",new{other}));
            Assert.Equal(new long[]{100,101,101},await db.Admin.QueryAsync<long>(
                "SELECT blockheight FROM shares WHERE poolid=@id ORDER BY blockheight",new{id}));
            await db.Admin.ExecuteAsync("UPDATE blocks SET status='orphaned' WHERE poolid=@id AND blockheight=101",new{id});
            await Clean(id,"alice");
            Assert.Equal("dan",await db.Admin.QuerySingleAsync<string>("SELECT miner FROM shares WHERE poolid=@id",new{id}));
        }
    }

    private static async Task CheckSharedSoloFindersAsync(Database db)
    {
        var cluster=CapacityConfig();
        PoolConfig Solo(string id)
        {
            var cfg=CapacityConfig().Pools.Single(); cfg.Id=id; cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            return cfg;
        }
        var aux=Solo("shared-solo-doge"); var left=Solo("left-ltc"); var right=Solo("right-ltc");
        foreach(var parent in new[]{left,right})
            parent.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=aux.Id}};
        cluster.Pools=[left,right,aux];
        var time=DateTime.UtcNow;
        Miningcore.Blockchain.Share Win(int n,string finder) => new() {PoolId=aux.Id,BlockHeight=n,Miner=finder,Created=time.AddSeconds(n),
            NetworkDifficulty=1,BlockOnly=true,IsBlockCandidate=true,BlockType="auxpow",BlockHash=new string((char)('a'+n),64),
            TransactionConfirmationData=AuxPowBlockConfirmation.CreatePending(new string((char)('a'+n),64)),BlockReward=50};
        var wins=new[]{Win(1,"finder-left"),Win(2,"finder-right")};
        await using(var first=new AccountingLab(db,cluster))
            await Task.WhenAll(wins.Select(first.Recorder.PersistBlockCandidateAsync));
        cluster.Pools=[aux,right,left]; // Configuration order must not affect replay or attribution.
        await using(var restart=new AccountingLab(db,cluster))
            await Task.WhenAll(wins.Select(restart.Recorder.PersistBlockCandidateAsync));
        var mapper=AutoMapperFactory.CreateMapper(); var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper); var balances=new BalanceRepository(mapper);
        var pending=await blocks.GetPendingBlocksForPoolAsync(db.Admin,aux.Id);
        Assert.Equal(2,pending.Length); Assert.All(pending,b=>Assert.True(b.MergedSoloEntitlement));
        var cutoff = pending.Single(b => b.BlockHeight == 1).Created;
        await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@Id,'finder-left','',1,1,1,@cutoff),
                  (@Id,'finder-left','',2,1,1,@cutoff-interval '300 milliseconds'),
                  (@Id,'finder-left','',2,1,1,@cutoff)",new {aux.Id,cutoff});
        using var services=new ContainerBuilder().Build();
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(aux);
        var handler=Substitute.For<IPayoutHandler>();
        handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(call=>{
            var rows=call.Arg<Block[]>(); foreach(var b in rows) b.Status=BlockStatus.Confirmed;
            return rows;
        });
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(50m);
        for(var pass=0;pass<2;pass++)
        {
            var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
            await manager.UpdatePoolBalancesAsync(pool,aux,handler,new SOLOPaymentScheme(shares,balances),default);
        }
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(new[]{(aux.Id,"finder-left",50m),(aux.Id,"finder-right",50m)},
                await db.Admin.QueryAsync<(string,string,decimal)>($"SELECT poolid,address,amount FROM {table} WHERE poolid=ANY(@ids) ORDER BY address",
                    new {ids=cluster.Pools.Select(p=>p.Id).ToArray()}));

        Assert.Equal(new long[]{2,2},await db.Admin.QueryAsync<long>("SELECT blockheight FROM shares WHERE poolid=@Id",new {aux.Id}));
        Assert.Equal((2d,2d),await shares.GetRoundEffortAsync(db.Admin,null,aux.Id,"finder-left",cutoff,cutoff.AddSeconds(1),default,2,1));

        // A stale sender must check both parents, not just the last one in its config.
        await InstallTestRouteControlAsync(db);
        await db.Admin.ExecuteAsync(@"INSERT INTO miningcore_route_control.routes VALUES
            ('shares'::regclass,@Id,'separate-doge',1,true,'PROP','PROP')",new {right.Id});
        await using var stale=new AccountingLab(db,cluster);
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>stale.Recorder.PersistSharesCoreAsync([Win(3,"held")]));
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id",new {aux.Id}));
    }

    private static async Task CheckLegacySoloProgressAsync(Database db)
    {
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single(); cfg.Id="legacy-finder"; cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        var parent=CapacityConfig().Pools.Single(); parent.Id="legacy-ltc"; parent.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        parent.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=cfg.Id}};
        cluster.Pools=[parent,cfg]; cluster.Persistence=new(){Postgres=new()};
        var mapper=AutoMapperFactory.CreateMapper(); var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper); var balances=new BalanceRepository(mapper);
        using var services=new ContainerBuilder().Build();
        var bus=new MessageBus(); var alerts=new List<AdminNotification>();
        using var subscription=bus.Listen<AdminNotification>().Subscribe(alerts.Add);
        var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,bus,Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
        await using var import=new AccountingLab(db,cluster);
        var unmarked=new Miningcore.Blockchain.Share {PoolId=cfg.Id,Miner="old",BlockHeight=1,BlockHash=new string('b',64),
            IsBlockCandidate=true,BlockOnly=true,BlockType="auxpow",Created=DateTime.UtcNow,TransactionConfirmationData="old-proof"};
        var line=Newtonsoft.Json.JsonConvert.SerializeObject(unmarked);
        await File.WriteAllLinesAsync(cluster.ShareRecoveryFile,[line]);
        if(!OperatingSystem.IsWindows()) File.SetUnixFileMode(cluster.ShareRecoveryFile,UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await ImportWithRecoveryCli(db,cluster,cfg,false,cluster.ShareRecoveryFile,error:"previous release");
        Assert.Equal(new[]{line},await File.ReadAllLinesAsync(cluster.ShareRecoveryFile));
        Assert.False(File.Exists(import.Recorder.RecoveryImportStateFilename));
        Assert.Empty(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id));
        await Program.EnsureMergedMiningSchemaAsync(cluster,db.Factory,blocks,default);
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,type,status,miner,networkdifficulty,created,transactionconfirmationdata,reward,mergedsoloentitlement)
            VALUES(@Id,1,'auxpow','pending','old',1,now()-interval '2 hours','old-proof',50,NULL),
                  (@Id,2,'auxpow','pending','new',1,now()-interval '1 hour','new-proof',50,true),
                  (@Id,3,'auxpow','pending','also-old',1,now(),'old-proof-2',50,NULL)",cfg);
        Assert.True(await blocks.HasUnentitledSoloRoundsAsync(db.Admin,[cfg.Id],default));
        Assert.Contains("Drain or reconcile",(await Assert.ThrowsAsync<PoolStartupException>(()=>
            Program.EnsureMergedMiningSchemaAsync(cluster,db.Factory,blocks,default))).Message);
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(cfg);
        var handler=Substitute.For<IPayoutHandler>();
        var oldStatus=BlockStatus.Confirmed;
        handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(call=>{
            var rows=call.Arg<Block[]>(); foreach(var b in rows) b.Status=b.BlockHeight==2?BlockStatus.Confirmed:oldStatus;
            return rows;
        });
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(50m);
        Task Cycle()=>manager.UpdatePoolBalancesAsync(pool,cfg,handler,new SOLOPaymentScheme(shares,balances),default);
        await Cycle(); await Cycle();
        Assert.Equal(2,alerts.Where(x=>x.Message.Contains("unverified merged reward entitlement")).Select(x=>x.Message).Distinct().Count());
        Assert.Equal(2,alerts.Count(x=>x.Message.Contains("unverified merged reward entitlement")));
        Assert.Equal(new[]{"pending","confirmed","pending"},await db.Admin.QueryAsync<string>("SELECT status FROM blocks WHERE poolid=@Id ORDER BY id",cfg));
        oldStatus=BlockStatus.Orphaned; await Cycle();
        Assert.False(await blocks.HasUnentitledSoloRoundsAsync(db.Admin,[cfg.Id],default));
        Assert.Equal("orphaned",await db.Admin.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid=@Id AND blockheight=1",cfg));
        Assert.Equal(new[]{("new",50m)},await db.Admin.QueryAsync<(string,decimal)>("SELECT address,amount FROM balance_changes WHERE poolid=@Id",cfg));
    }

    private static async Task CheckOwnerRelayLedgerAsync()
    {
        await using var a=await Database.Create();
        await using var b=await Database.Create();
        var owner=new PgConnectionFactory(a.ConnectionString,false,true);
        await using var lease=new PostgresPayoutManagerLease(owner);
        Assert.True(await lease.TryAcquireAsync(default));
        ClusterConfig Config()
        {
            var cfg=CapacityConfig();
            var p=cfg.Pools[0];
            p.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId="optional-doge",requireAuxAddress=false}};
            cfg.Pools=[p,new PoolConfig {Id="optional-doge",Enabled=true,PaymentProcessing=new(){PayoutScheme=PayoutScheme.SOLO}}];
            return cfg;
        }
        var src=Config(); var dst=Config();
        var url=RelayUrl();
        src.ShareRelay=new(){PublishUrl=url,SharedEncryptionKey=RelayTestKey};
        dst.ShareRelays=[new(){Url=url,SharedEncryptionKey=RelayTestKey}];
        await ApproveMergedSenderAsync(b,dst);
        var bOrigin=dst.Persistence.Postgres.MergedMiningLedger;
        await ApproveMergedSenderAsync(b,src);
        await using var sender=new AccountingLab(a,src,recorderFactory:owner);
        using var relay=new ShareRelay(src,sender.Bus,sender.Coordinator,owner);
        var proof=PpsShare(src.Pools[0]); proof.PreserveCreated=true;
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>relay.StartAsync(default));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>sender.Recorder.VerifyMergedIntakeAsync(src.Pools[0].Id,"optional-doge",true,false,default));
        Assert.Throws<LedgerVerificationException>(()=>relay.PrepareEnvelope(proof));
        Assert.Equal(0,relay.AcceptedCount);
        await ApproveMergedSenderAsync(a,src);
        var aOrigin=src.Persistence.Postgres.MergedMiningLedger;
        await using var remote=new AccountingLab(b,dst);
        long ticks=0;
        using var receiver=new ShareReceiver(dst,new StandardClock(),remote.Bus,TimeSpan.FromMilliseconds(50),
            TimeSpan.FromSeconds(15),remote.Recorder,b.Factory){RefusalTimestamp=()=>Interlocked.Read(ref ticks)};
        dst.Persistence.Postgres.MergedMiningLedger=null;
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>receiver.StartAsync(default));
        dst.Persistence.Postgres.MergedMiningLedger=aOrigin;
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>receiver.StartAsync(default));
        dst.Persistence.Postgres.MergedMiningLedger=bOrigin;
        var notices=new ConcurrentQueue<AdminNotification>();
        using var sub=remote.Bus.Listen<AdminNotification>().Subscribe(notices.Enqueue);
        await receiver.StartAsync(default);
        Assert.Equal(0,receiver.AttachedPoolCount); // A frame may precede the pool-online event.
        await relay.StartAsync(default);
        try
        {
            await sender.Recorder.PersistSharesCoreAsync([proof]);
            await Until(async ()=>{
                sender.Bus.SendMessage(proof);
                await Task.Delay(100);
                return notices.Any();
            },15);
            sender.Bus.SendMessage(proof);
        }
        finally { await relay.StopAsync(default); await receiver.StopAsync(default); }
        Assert.Equal(AdminNotificationImportance.FinancialOrSecurity,Assert.Single(notices.Where(n=>n.Subject=="Merged relay accounting held")).Importance);
        var local=dst.ShareRecoveryFile;
        var shardA=ShareRecorder.RefusedRelayJournalPath(local,url,aOrigin);
        Assert.False(File.Exists(local));
        Assert.Contains("merged:"+aOrigin,await File.ReadAllTextAsync(shardA));
        Assert.Equal(0L,await b.Admin.ExecuteScalarAsync<long>(@"SELECT (SELECT count(*) FROM shares)+(SELECT count(*) FROM balances)+
            (SELECT count(*) FROM pps_share_credits)+(SELECT count(*) FROM share_recovery_imports)"));
        var frameRoutes=new ShareRelay.MergedRoutes(src).Contracts.ToDictionary(r=>r.Parent);
        ZeroMQ.ZMessage Frame(Miningcore.Blockchain.Share item,string origin,ShareRelay.WireFormat format=ShareRelay.WireFormat.LedgerBound)
        {
            var snapshot=item.CreateRelaySnapshot(null);
            snapshot.RelayLedger=origin;
            snapshot.RouteContract??=frameRoutes.GetValueOrDefault(item.PoolId);
            using var bytes=new MemoryStream();
            ProtoBuf.Serializer.Serialize(bytes,snapshot);
            using var msg=new ZeroMQ.ZMessage {new ZeroMQ.ZFrame(item.PoolId),new ZeroMQ.ZFrame((uint)format),
                new ZeroMQ.ZFrame(bytes.ToArray())};
            // Constructed outgoing frames are positioned for sending, not reading.
            // Exercise the same received multipart representation as the live subscriber.
            using var rx=new ZeroMQ.ZSocket(ZeroMQ.ZSocketType.PAIR){ReceiveTimeout=TimeSpan.FromSeconds(5)};
            using var tx=new ZeroMQ.ZSocket(ZeroMQ.ZSocketType.PAIR){SendTimeout=TimeSpan.FromSeconds(5)};
            var endpoint="inproc://ledger-fixture-"+Guid.NewGuid().ToString("N");
            rx.Bind(endpoint); tx.Connect(endpoint); tx.SendMessage(msg);
            var incoming=rx.ReceiveMessage();
            Assert.NotNull(incoming);
            return incoming;
        }
        async Task Deliver(Miningcore.Blockchain.Share item,string origin,ShareReceiver consumer=null,string source=null)
        {
            using var incoming=Frame(item,origin);
            await (consumer??receiver).ProcessMessageAsync(source??url,incoming);
        }
        await using var c=await Database.Create();
        var third=Config();
        await ApproveMergedSenderAsync(c,third);
        var cOrigin=third.Persistence.Postgres.MergedMiningLedger;
        var localReceipt=PpsShare(dst.Pools[0]); localReceipt.Miner="local-b";
        var thirdReceipt=PpsShare(dst.Pools[0]); thirdReceipt.Miner="remote-c";
        await remote.Recorder.WriteRecoveryJournalAsync([localReceipt]);
        var shardC=ShareRecorder.RefusedRelayJournalPath(local,url,cOrigin);
        await Deliver(thirdReceipt,cOrigin);
        Assert.True(File.Exists(shardC));
        var files=new[]{local,shardA,shardC}.SelectMany(p=>new[]{p,
            new ShareRecoveryTerminalState(p,dst.ShareRecoveryStateDirectory).Filename}).ToArray();
        var before=files.ToDictionary(p=>p,File.ReadAllBytes);
        var interval=(long)TimeSpan.FromMinutes(5).TotalMilliseconds;
        Interlocked.Exchange(ref ticks,interval-1);
        await Deliver(proof,aOrigin);
        Assert.Single(notices.Where(n=>n.Subject=="Merged relay accounting held"));
        Interlocked.Exchange(ref ticks,interval);
        var buffered=new System.Threading.Tasks.Dataflow.BufferBlock<(string Url,ZeroMQ.ZMessage Message)>();
        Assert.True(await System.Threading.Tasks.Dataflow.DataflowBlock.SendAsync(buffered,(url,Frame(thirdReceipt,cOrigin))));
        await receiver.ProcessReadyFramesAsync((url,Frame(thirdReceipt,cOrigin)),buffered);
        Assert.Equal(2,File.ReadLines(shardC).Count(line=>line.StartsWith("# miningcore-recovery-batch-v2 end ")));
        Assert.Equal(2,notices.Count(n=>n.Subject=="Merged relay accounting held"));
        var delivered=new List<Miningcore.Blockchain.Share>();
        using var observe=remote.Bus.Listen<Miningcore.Blockchain.Share>().Subscribe(delivered.Add);
        var invalid=new Miningcore.Blockchain.Share {PoolId=proof.PoolId,Miner="anonymous-weight",Created=DateTime.UtcNow,Difficulty=1000};
        Assert.Throws<InvalidDataException>(()=>relay.PrepareEnvelope(invalid));
        await Deliver(invalid,bOrigin); await Deliver(invalid,bOrigin);
        Assert.Empty(delivered);
        await Deliver(localReceipt,bOrigin); await Deliver(localReceipt,bOrigin);
        Assert.Equal(2,delivered.Count);
        foreach(var receipt in delivered) await remote.Recorder.PersistSharesCoreAsync([receipt]);
        var limited=RelayUrl();
        var byteLimited=limited+"/bytes";
        dst.ShareRelays=[..dst.ShareRelays,new(){Url=limited,RecoveryMaxOrigins=1,RecoveryMaxMiB=1},
            new(){Url=byteLimited,RecoveryMaxOrigins=16,RecoveryMaxMiB=1}];
        using(var quotaRx=new ShareReceiver(dst,new StandardClock(),remote.Bus,TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),remote.Recorder,b.Factory))
        {
            await Deliver(proof,aOrigin,quotaRx,limited);
            var retained=ShareRecorder.RefusedRelayJournalPath(local,limited,aOrigin);
            var retainedBytes=File.ReadAllBytes(retained);
            await Deliver(thirdReceipt,cOrigin,quotaRx,limited);
            Assert.False(File.Exists(ShareRecorder.RefusedRelayJournalPath(local,limited,cOrigin)));
            Assert.Equal(retainedBytes,File.ReadAllBytes(retained));
            Assert.True(remote.Recorder.RelayPaused(limited));
            await Deliver(proof,aOrigin,quotaRx,byteLimited);
            var capped=ShareRecorder.RefusedRelayJournalPath(local,byteLimited,aOrigin);
            var original=File.ReadAllBytes(capped);
            // Archived evidence in this endpoint's inbox still consumes the disk budget.
            using(var archive=File.Create(Path.Combine(Path.GetDirectoryName(capped)!,"retained.archive")))
                archive.SetLength(1024*1024-original.Length);
            await Deliver(proof,aOrigin,quotaRx,byteLimited);
            Assert.True(remote.Recorder.RelayPaused(byteLimited));
            Assert.Equal(original,File.ReadAllBytes(capped));
            Assert.Equal(2,notices.Count(n=>n.Subject=="Merged relay admission paused"));
            using var restarted=new ShareReceiver(dst,new StandardClock(),remote.Bus,TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(2),remote.Recorder,b.Factory);
            await Deliver(localReceipt,bOrigin,restarted,limited);
            Assert.Equal(3,delivered.Count);
            await remote.Recorder.PersistSharesCoreAsync([delivered[^1]]);
            await Deliver(localReceipt,bOrigin,restarted,url);
            Assert.Equal(4,delivered.Count);
            await remote.Recorder.PersistSharesCoreAsync([delivered[^1]]);
        }
        // A second process touching the file changes its physical identity witness even
        // when an interrupted append restores all bytes. Do not reuse the old hot writer.
        var fail=Substitute.For<IShareRecoveryFailureHandler>();
        var map=AutoMapperFactory.CreateMapper();
        ShareRecorder FreshRecorder()=>new(b.Factory,map,new(),new ShareRepository(map),new BlockRepository(map),dst,remote.Bus,fail,remote.Coordinator);
        var beforeFailure=files.ToDictionary(p=>p,File.ReadAllBytes);
        using(var interrupted=FreshRecorder())
        using(var stopRx=new ShareReceiver(dst,new StandardClock(),remote.Bus,TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),interrupted,b.Factory))
        {
            var flush=interrupted.RecoveryJournalFlush;
            var calls=0;
            interrupted.RecoveryJournalFlush=stream=>++calls==1 ? Task.FromException(new IOException("interrupted flush")) : flush(stream);
            await Assert.ThrowsAsync<IOException>(()=>Deliver(proof,aOrigin,stopRx));
            await fail.Received(1).StopClusterAsync(Arg.Any<IReadOnlyCollection<Miningcore.Blockchain.Share>>(),shardA,
                Arg.Any<Exception>(),Arg.Any<Exception>());
        }
        foreach(var path in files) Assert.Equal(beforeFailure[path],File.ReadAllBytes(path));
        using(var cold=FreshRecorder())
        using(var restarted=new ShareReceiver(dst,new StandardClock(),remote.Bus,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(2),cold,b.Factory))
            await Deliver(proof,aOrigin,restarted);
        var full=File.ReadAllBytes(shardC);
        var cAnchor=new ShareRecoveryTerminalState(shardC,dst.ShareRecoveryStateDirectory).Filename;
        var savedAnchor=File.ReadAllBytes(cAnchor);
        File.WriteAllBytes(shardC,before[shardC]); // Still a complete, self-consistent first frame.
        try
        {
            foreach(var selected in new[]{Path.Combine(Path.GetDirectoryName(local)!,"different-journal"),shardC})
            {
                var profile=Config(); profile.ShareRecoveryFile=selected; profile.ShareRecoveryStateDirectory=dst.ShareRecoveryStateDirectory;
                await ImportWithRecoveryCli(c,profile,profile.Pools[0],false,shardC,cOrigin,null);
                Assert.Equal(before[shardC],File.ReadAllBytes(shardC));
                Assert.Equal(savedAnchor,File.ReadAllBytes(cAnchor));
                Assert.False(File.Exists(new ShareRecoveryImportState(shardC,profile.ShareRecoveryStateDirectory).Filename));
                Assert.Equal(0L,await c.Admin.ExecuteScalarAsync<long>(@"SELECT (SELECT count(*) FROM shares)+(SELECT count(*) FROM balances)+
                    (SELECT count(*) FROM pps_share_credits)+(SELECT count(*) FROM balance_changes)+(SELECT count(*) FROM share_recovery_imports)"));
            }
        }
        finally { File.WriteAllBytes(shardC,full); }
        // Use the source path and its independent anchor, not an edited or detached mixed file.
        foreach(var (db,path,origin,item) in new[]{(a,shardA,aOrigin,proof),(b,local,bOrigin,localReceipt),(c,shardC,cOrigin,thirdReceipt)})
        {
            var profile=Config(); profile.ShareRecoveryFile=path; profile.ShareRecoveryStateDirectory=dst.ShareRecoveryStateDirectory;
            var raw=await File.ReadAllBytesAsync(path);
            var terminal=new ShareRecoveryTerminalState(path,profile.ShareRecoveryStateDirectory).Filename;
            var anchor=await File.ReadAllBytesAsync(terminal);
            for(var i=0;i<2;i++)
            {
                if(i==1){await File.WriteAllBytesAsync(path,raw); await File.WriteAllBytesAsync(terminal,anchor);}
                await ImportWithRecoveryCli(db,profile,profile.Pools[0],true,path,origin);
                Assert.False(File.Exists(path)); Assert.False(File.Exists(terminal));
                Assert.Equal((item.Miner,item.PpsCalculatedAmount.Value),await db.Admin.QuerySingleAsync<(string,decimal)>("SELECT address,amount FROM balances"));
                Assert.Equal((1L,1L,1L,1L),await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
                    (SELECT count(*) FROM shares),(SELECT count(*) FROM pps_share_credits),(SELECT count(*) FROM balance_changes),
                    (SELECT count(*) FROM share_recovery_imports)"));
            }
        }
        var limitedShard=ShareRecorder.RefusedRelayJournalPath(local,limited,aOrigin);
        var limitedProfile=Config(); limitedProfile.ShareRecoveryFile=limitedShard; limitedProfile.ShareRecoveryStateDirectory=dst.ShareRecoveryStateDirectory;
        await ImportWithRecoveryCli(a,limitedProfile,limitedProfile.Pools[0],true,limitedShard,aOrigin);
        Assert.False(File.Exists(limitedShard));
        await sender.Recorder.PersistSharesCoreAsync([proof]);
        Assert.Equal((1L,1L,proof.PpsCalculatedAmount.Value),await a.Admin.QuerySingleAsync<(long,long,decimal)>(@"SELECT
            (SELECT count(*) FROM pps_share_credits),(SELECT count(*) FROM balance_changes),(SELECT sum(amount) FROM balances)"));

        var prop=Config();
        var parent=prop.Pools[0];
        parent.Coin="litecoin"; parent.Template=ModuleInitializer.CoinTemplates["litecoin"];
        parent.PaymentProcessing.PayoutScheme=PayoutScheme.PROP; parent.Id="relay-prop";
        var disabled=CapacityConfig().Pools[0]; disabled.Enabled=false;
        var unrelated=CapacityConfig().Pools[0]; unrelated.Id="unrelated-pps";
        prop.Pools=[..prop.Pools,disabled,unrelated];
        disabled.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=unrelated.Id}};
        Assert.Equal(new[]{parent.Id,"optional-doge"}.Order(),ShareRelay.GetPooledMergedTopics(prop).Order());
        Assert.Equal(WalletLedger.Scope.AccountedIntake,ShareRelay.RequiredScope(prop));
        var historic=Config(); historic.Pools[0].Enabled=false;
        Assert.Empty(ShareRelay.GetPooledMergedTopics(historic));
        historic.ShareRelay=new(){PublishUrl=RelayUrl(),SharedEncryptionKey=RelayTestKey};
        using(var ordinaryRelay=new ShareRelay(historic,new MessageBus()))
        {
            await ordinaryRelay.StartAsync(default); // An enabled ordinary route beside a disabled historical parent needs no database.
            await ordinaryRelay.StopAsync(default);
        }
        await ApproveMergedSenderAsync(b,prop);
        frameRoutes[parent.Id]=Assert.Single(new ShareRelay.MergedRoutes(prop).Contracts);
        await using var propLab=new AccountingLab(b,prop);
        using var propRx=new ShareReceiver(prop,new StandardClock(),propLab.Bus,TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),propLab.Recorder,b.Factory);
        var work=new List<Miningcore.Blockchain.Share>();
        using var observeProp=propLab.Bus.Listen<Miningcore.Blockchain.Share>().Subscribe(work.Add);
        invalid.PoolId=parent.Id;
        await Deliver(invalid,bOrigin,propRx); await Deliver(invalid,bOrigin,propRx);
        Assert.Empty(work);
        var one=PpsShare(parent); one.Miner="one";
        var three=PpsShare(parent); three.Miner="three"; three.Difficulty=3;
        await Deliver(one,bOrigin,propRx); await Deliver(one,bOrigin,propRx); await Deliver(three,bOrigin,propRx);
        Assert.Equal(3,work.Count);
        foreach(var receipt in work) await propLab.Recorder.PersistSharesCoreAsync([receipt]);
        var mapper=AutoMapperFactory.CreateMapper();
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(parent);
        var propHandler=Substitute.For<IPayoutHandler>();
        propHandler.AdjustShareDifficulty(Arg.Any<double>()).Returns(call=>call.Arg<double>());
        using(var tx=b.Admin.BeginTransaction())
        {
            var scheme=new PROPPaymentScheme(b.Factory,new ShareRepository(mapper),new BlockRepository(mapper),new BalanceRepository(mapper));
            await scheme.UpdateBalancesAsync(b.Admin,tx,pool,propHandler,
                new Block {PoolId=parent.Id,Type="merged-parent",BlockHeight=100,Created=DateTime.UtcNow.AddSeconds(1)},100m,default);
            tx.Commit();
        }
        Assert.Equal(new[]{("one",25m),("three",75m)},await b.Admin.QueryAsync<(string,decimal)>(
            "SELECT address,amount FROM balances WHERE poolid=@Id ORDER BY address",parent));

        var route=Config(); route.ShareRelays=[new(){Url=url,SharedEncryptionKey=RelayTestKey}];
        var ltc=route.Pools[0]; ltc.Id="ltc-route"; ltc.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        var doge=route.Pools[1]; doge.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        var other=new PoolConfig {Id="doge-other",Enabled=true,PaymentProcessing=new(){PayoutScheme=PayoutScheme.PROP}};
        ltc.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=doge.Id,requireAuxAddress=true}};
        route.Pools=[ltc,doge]; // The previous DOGE pool is no longer configured here.
        await ApproveMergedSenderAsync(b,route);
        frameRoutes[ltc.Id]=Assert.Single(new ShareRelay.MergedRoutes(route).Contracts);
        await using var routing=new AccountingLab(b,route);
        using var routeRx=new ShareReceiver(route,new StandardClock(),routing.Bus,TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),routing.Recorder,b.Factory);
        using var routeTx=new ShareRelay(route,routing.Bus);
        var received=new List<Miningcore.Blockchain.Share>();
        using var observes=routing.Bus.Listen<Miningcore.Blockchain.Share>().Subscribe(received.Add);
        var pair=PpsShare(ltc); pair.AccountingRole=ShareAccountingRole.Parent; pair.Miner="ltc-finder";
        pair.PairedShare=PpsShare(other); pair.PairedShare.AccountingRole=ShareAccountingRole.Auxiliary;
        pair.PairedShare.AccountingId=pair.AccountingId; pair.PairedShare.Created=pair.Created; pair.PairedShare.Miner="doge-finder";
        Assert.Throws<InvalidDataException>(()=>routeTx.PrepareEnvelope(pair));
        await Deliver(pair,bOrigin,routeRx);
        Assert.Empty(received);
        await Assert.ThrowsAsync<InvalidDataException>(()=>routing.Recorder.PersistSharesCoreAsync([pair]));
        var held=ShareRecorder.RefusedRelayJournalPath(route.ShareRecoveryFile,url,bOrigin,true);
        Assert.True(File.Exists(held));
        Assert.Contains(other.Id,await File.ReadAllTextAsync(held));
        var holdProfile=Config(); holdProfile.Pools=route.Pools; holdProfile.ShareRecoveryFile=held;
        holdProfile.ShareRecoveryStateDirectory=route.ShareRecoveryStateDirectory;
        await ImportWithRecoveryCli(b,holdProfile,ltc,false,held,bOrigin,null);
        Assert.True(File.Exists(held));
        Assert.False(File.Exists(new ShareRecoveryImportState(held,holdProfile.ShareRecoveryStateDirectory).Filename));
        var ids=new {ids=new[]{ltc.Id,doge.Id,other.Id}};
        Assert.Equal(0L,await b.Admin.ExecuteScalarAsync<long>(@"SELECT (SELECT count(*) FROM shares WHERE poolid=ANY(@ids))+
            (SELECT count(*) FROM balances WHERE poolid=ANY(@ids))",ids));
        pair.PairedShare.PoolId=doge.Id;
        Assert.Equal(ShareRelay.WireFormat.LedgerBound,routeTx.PrepareEnvelope(pair).Format);
        await Deliver(pair,bOrigin,routeRx); await Deliver(pair,bOrigin,routeRx);
        Assert.Equal(2,received.Count);
        foreach(var receipt in received) await routing.Recorder.PersistSharesCoreAsync([receipt]);
        Assert.Equal(new[]{(doge.Id,"doge-finder"),(ltc.Id,"ltc-finder")},await b.Admin.QueryAsync<(string,string)>(
            "SELECT poolid,miner FROM shares WHERE poolid=ANY(@ids) ORDER BY miner",ids));
        foreach(var side in new[]{ltc,doge})
        {
            var mining=Substitute.For<IMiningPool>(); mining.Config.Returns(side);
            using var tx=b.Admin.BeginTransaction();
            var scheme=new PROPPaymentScheme(b.Factory,new ShareRepository(mapper),new BlockRepository(mapper),new BalanceRepository(mapper));
            await scheme.UpdateBalancesAsync(b.Admin,tx,mining,propHandler,new Block {PoolId=side.Id,Type=side==ltc?"merged-parent":"auxpow",
                BlockHeight=100,Created=DateTime.UtcNow.AddSeconds(1)},100m,default);
            tx.Commit();
        }
        Assert.Equal(new[]{("doge-finder",100m),("ltc-finder",100m)},await b.Admin.QueryAsync<(string,decimal)>(
            "SELECT address,amount FROM balances WHERE poolid=ANY(@ids) ORDER BY address",ids));
        Assert.Equal(0L,await b.Admin.ExecuteScalarAsync<long>("SELECT count(*) FROM shares WHERE poolid=ANY(@ids)",ids));
        // Fresh inboxes and independent real fatal sidecars, not cached state from prior assertions.
        foreach(var failAt in new[]{1,2})
        {
            var cfg=Config(); cfg.Persistence=dst.Persistence;
            string[] endpoints=[url,url+"/other",url+"/third"];
            cfg.ShareRelays=endpoints.Select(s=>new ShareRelayEndpointConfig{Url=s}).ToArray();
            await using var mix=new AccountingLab(b,cfg);
            using var consume=new ShareReceiver(cfg,new StandardClock(),mix.Bus,TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(2),mix.Recorder,b.Factory);
            var writes=0; var flush=mix.Recorder.RecoveryJournalFlush;
            mix.Recorder.RecoveryJournalFlush=stream=>++writes==failAt ? Task.FromException(new IOException("injected group flush failure")) : flush(stream);
            var batch=new System.Threading.Tasks.Dataflow.BufferBlock<(string Url,ZeroMQ.ZMessage Message)>();
            var items=endpoints.Select(_=>PpsShare(cfg.Pools[0])).ToArray();
            string[] origins=[aOrigin,cOrigin,aOrigin];
            for(var i=1;i<items.Length;i++)
                Assert.True(await System.Threading.Tasks.Dataflow.DataflowBlock.SendAsync(batch,(endpoints[i],Frame(items[i],origins[i]))));
            await Assert.ThrowsAsync<IOException>(()=>consume.ProcessReadyFramesAsync((url,Frame(items[0],origins[0])),batch));
            var detail=Assert.Single(Directory.GetFiles(Path.GetDirectoryName(mix.Fatal.FatalStateFilename)!,"*.shares"));
            var incident=File.ReadLines(detail).Where(l=>l.StartsWith("shareJsonBase64="))
                .Select(l=>JObject.Parse(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(l.Split('=',2)[1])))).ToArray();
            Assert.Equal(items.Skip(failAt-1).Select(s=>s.AccountingId),incident.Select(j=>(string)j["AccountingId"]));
            Assert.Equal(origins.Skip(failAt-1).Select(s=>"merged:"+s),incident.Select(j=>(string)j["RecoveryOriginLedger"]));
            Assert.Equal(endpoints.Skip(failAt-1).Select(ShareRecorder.RelayEndpointId),
                incident.Select(j=>(string)j["RecoveryRelayEndpoint"]));
            for(var i=0;i<items.Length;i++)
            {
                var journal=ShareRecorder.RefusedRelayJournalPath(cfg.ShareRecoveryFile,endpoints[i],origins[i]);
                Assert.Equal(i<failAt-1,File.Exists(journal));
                Assert.Equal(i<failAt-1,File.Exists(new ShareRecoveryTerminalState(journal,cfg.ShareRecoveryStateDirectory).Filename));
            }
        }
        // A single drain can include an ordinary winner and a refused bound
        // envelope. Their holds and distinct journals precede either alert.
        var mixed = Config();
        mixed.Persistence = dst.Persistence;
        var ordinary = RelayReviewConfig(1).Pools.Single();
        mixed.Pools = [..mixed.Pools, ordinary];
        mixed.ShareRelays = [new(){ Url=url, SharedEncryptionKey=RelayTestKey }];
        await using(var both = new AccountingLab(b,mixed))
        using(var consume = new ShareReceiver(mixed,new StandardClock(),both.Bus,both.Recorder,b.Factory))
        {
            var queue = new System.Threading.Tasks.Dataflow.BufferBlock<(string Url,ZeroMQ.ZMessage Message)>();
            Assert.True(await System.Threading.Tasks.Dataflow.DataflowBlock.SendAsync(queue,(url,DisputeFrame(ordinary,201))));
            var bound = ShareRecorder.RefusedRelayJournalPath(mixed.ShareRecoveryFile,url,aOrigin);
            var plain = ShareRecorder.RewardConflictPath(mixed.ShareRecoveryFile,url);
            var completeAtNotification = new List<bool>();
            using var observer = both.Bus.Listen<AdminNotification>().Subscribe(_ =>
                completeAtNotification.Add(File.Exists(bound) && File.Exists(plain)));
            await consume.ProcessReadyFramesAsync((url,Frame(PpsShare(mixed.Pools[0]),aOrigin)),queue);
            Assert.Equal(new[]{true,true},completeAtNotification);
            Assert.True(await BlockRepository.HasMergedWalletHoldAsync(b.Admin,null,ordinary.Id,default));
        }
        var hotConfig=Config(); hotConfig.Persistence=dst.Persistence;
        hotConfig.ShareRelays=[new(){Url=url},new(){Url=url+"/healthy"}];
        await using(var first=new AccountingLab(b,hotConfig))
        {
            async Task Alternate(AccountingLab lab,bool cold)
            {
                using var rx=new ShareReceiver(hotConfig,new StandardClock(),lab.Bus,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(2),lab.Recorder,b.Factory);
                var seen=0; using var obs=lab.Bus.Listen<Miningcore.Blockchain.Share>().Subscribe(_=>seen++);
                await Deliver(proof,aOrigin,rx); await Deliver(thirdReceipt,cOrigin,rx);
                var validated=lab.Recorder.RecoveryValidationBytesRead;
                Assert.True(validated>0);
                var maxLatency=TimeSpan.Zero;
                for(int i=0;i<4;i++)
                {
                    await Deliver(proof,aOrigin,rx); await Deliver(thirdReceipt,cOrigin,rx);
                    var timer=Stopwatch.StartNew();
                    await Deliver(localReceipt,bOrigin,rx,url+"/healthy").WaitAsync(TimeSpan.FromSeconds(5));
                    if(timer.Elapsed>maxLatency) maxLatency=timer.Elapsed;
                }
                Assert.Equal(validated,lab.Recorder.RecoveryValidationBytesRead);
                Assert.Equal(4,seen);
                Console.WriteLine($"Relay alternating origin run (restart={cold}): {validated} cold validation bytes, 0 reread bytes, max healthy delivery latency {maxLatency.TotalMilliseconds:F2} ms");
            }
            await Alternate(first,false);
            await using var again=new AccountingLab(b,hotConfig,reuseDirectory:true);
            await Alternate(again,true);
        }
        await CheckSplitRouteAuthorityAsync();

        var legacy=pair.SnapshotForBeamReceipt();
        legacy.PairedShare=pair.PairedShare.SnapshotForBeamReceipt();
        legacy.PairedShare.PoolId=other.Id;
        legacy.AccountingId=legacy.PairedShare.AccountingId=ShareAccounting.CreateId();
        legacy.RouteContract=null; legacy.IsRelayed=true; legacy.RelayLedger=bOrigin; legacy.RecoveryOriginLedger="merged:"+bOrigin;
        var historical=Config();
        historical.Pools=[new PoolConfig{Id=ltc.Id,Enabled=true,PaymentProcessing=ltc.PaymentProcessing,
            Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=other.Id,requireAuxAddress=true}}},other];
        await using var oldWriter=new AccountingLab(b,historical);
        // Frozen first-generation framing and filename (4b9730dd). The private
        // terminal anchor binds the path, and the receipt binds the live fixture
        // ledger, so generate those two deployment-dependent values in the lab.
        var oldPath=historical.ShareRecoveryFile+".relay-"+bOrigin.ToLowerInvariant();
        var record=Newtonsoft.Json.JsonConvert.SerializeObject(legacy);
        static string Hash(string value)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
        var previous=new string('0',64);
        var hash=Hash(record+"\n");
        var frame=Hash($"Miningcore recovery frame v2\nsequence=1\nprevious={previous}\ncount=1\nsha256={hash}\n");
        var metadata=$"sequence=1 previous={previous} count=1 sha256={hash} frame={frame}";
        await File.WriteAllTextAsync(oldPath,"# miningcore-recovery-journal-v2\n"+
            "# The existence of this file means shares could not be committed to the database.\n"+
            "# You should stop the pool cluster and run the following command:\n"+
            "# miningcore -c <path-to-config> -rs <path-to-this-file>\n\n"+
            $"# miningcore-recovery-batch-v2 start {metadata}\n{record}\n# miningcore-recovery-batch-v2 end {metadata}\n");
        new ShareRecoveryTerminalState(oldPath,historical.ShareRecoveryStateDirectory).Write(1,frame);
        Assert.DoesNotContain("RefusedRelayReceipt",record,StringComparison.OrdinalIgnoreCase);
        holdProfile.ShareRecoveryFile=oldPath;
        holdProfile.ShareRecoveryStateDirectory=historical.ShareRecoveryStateDirectory;
        holdProfile.Pools=[ltc,doge,other];
        var oldBytes=File.ReadAllBytes(oldPath);
        Assert.DoesNotContain("RelayRouteDisputed",System.Text.Encoding.UTF8.GetString(oldBytes),StringComparison.OrdinalIgnoreCase);
        async Task<(long,long,long,long)> HistoricalCounts()=>await b.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
            (SELECT count(*) FROM shares),(SELECT count(*) FROM balances),(SELECT count(*) FROM pps_share_credits),(SELECT count(*) FROM share_recovery_imports)");
        var counts=await HistoricalCounts();
        await ImportWithRecoveryCli(b,holdProfile,ltc,false,oldPath,bOrigin,null);
        Assert.Equal(counts,await HistoricalCounts());
        Assert.Equal(oldBytes,File.ReadAllBytes(oldPath));
        var oldRecord=Assert.Single(File.ReadLines(oldPath).Where(line=>line.StartsWith('{')));
        var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldRecord)));
        await b.Admin.ExecuteAsync(@"INSERT INTO miningcore_route_control.historical_receipts
            SELECT shares_root,@origin,@digest,ROW(shares_root,parent,@oldAux,revision,require_aux_address,parent_scheme,auxiliary_scheme)::miningcore_route_control.routes
            FROM miningcore_route_control.routes WHERE parent=@parent",new{origin="merged:"+bOrigin,digest,oldAux=other.Id,parent=ltc.Id});
        await ImportWithRecoveryCli(b,holdProfile,ltc,false,oldPath,bOrigin,null);
        Assert.Equal(counts,await HistoricalCounts());
        await b.Admin.ExecuteAsync("UPDATE miningcore_route_control.routes SET auxiliary=@oldAux WHERE parent=@parent",new{oldAux=other.Id,parent=ltc.Id});
        await ImportWithRecoveryCli(b,holdProfile,ltc,true,oldPath,bOrigin);
        Assert.Equal((counts.Item1+2,counts.Item2,counts.Item3,counts.Item4+1),await HistoricalCounts());
        await b.Admin.ExecuteAsync("UPDATE miningcore_route_control.routes SET auxiliary=@aux WHERE parent=@parent",new{aux=doge.Id,parent=ltc.Id});

        var localPool=Substitute.For<IMiningPool>(); localPool.Config.Returns(ltc);
        var malformedAlerts=new List<AdminNotification>();
        using(var probeRx=new ShareReceiver(route,new StandardClock(),routing.Bus,TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),routing.Recorder,b.Factory))
        {
            await probeRx.StartAsync(default);
            try
            {
                routing.Bus.SendMessage(new PoolStatusNotification{Pool=localPool,Status=PoolStatus.Online});
                using var subAlerts=routing.Bus.Listen<AdminNotification>().Subscribe(malformedAlerts.Add);
                using var unbound=Frame(pair,bOrigin,ShareRelay.WireFormat.ProtocolBuffers);
                await probeRx.ProcessMessageAsync(url,unbound);
            }
            finally { await probeRx.StopAsync(default); }
        }
        Assert.Contains(malformedAlerts,n=>n.Subject=="Merged relay accounting held");

        var multi=Config(); multi.ShareRelays=[new(){Url=url,RecoveryMaxOrigins=1}];
        var independent=Config().Pools[0]; independent.Id="other-parent";
        independent.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId="other-aux",requireAuxAddress=false}};
        multi.Pools=[..multi.Pools,independent,new PoolConfig {Id="other-aux",Enabled=true,PaymentProcessing=new(){PayoutScheme=PayoutScheme.SOLO}}];
        await ApproveMergedSenderAsync(b,multi);
        frameRoutes[independent.Id]=new ShareRelay.MergedRoutes(multi).Contracts.Single(r=>r.Parent==independent.Id);
        await using var multiLab=new AccountingLab(b,multi);
        await b.Admin.ExecuteAsync("UPDATE miningcore_route_control.routes SET revision=revision+1 WHERE parent=@Id",multi.Pools[0]);
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>multiLab.Recorder.VerifyMergedIntakeAsync(multi.Pools[0].Id,multi.Pools[1].Id,true,false,default));
        await multiLab.Recorder.VerifyMergedIntakeAsync(independent.Id,"other-aux",true,false,default);
        using var multiRx=new ShareReceiver(multi,new StandardClock(),multiLab.Bus,TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),multiLab.Recorder,b.Factory);
        await Deliver(proof,aOrigin,multiRx); await Deliver(thirdReceipt,cOrigin,multiRx);
        Assert.True(multiLab.Recorder.RelayPaused(url));
        var unrelatedWork=PpsShare(independent);
        var admitted=new List<Miningcore.Blockchain.Share>();
        using var watch=multiLab.Bus.Listen<Miningcore.Blockchain.Share>().Subscribe(admitted.Add);
        await Deliver(unrelatedWork,bOrigin,multiRx);
        await multiLab.Recorder.PersistSharesCoreAsync([Assert.Single(admitted)]);
        Assert.Equal(unrelatedWork.PpsCalculatedAmount.Value,await b.Admin.ExecuteScalarAsync<decimal>(
            "SELECT amount FROM balances WHERE poolid=@Id AND address=@Miner",new{independent.Id,unrelatedWork.Miner}));
    }

    private static async Task CheckSplitRouteAuthorityAsync()
    {
        await using var db=await Database.Create();
        ClusterConfig Host(string auxiliary,bool required=true)
        {
            var cfg=CapacityConfig();
            var parent=cfg.Pools[0]; parent.Id="route-ltc";
            parent.Extra=new Dictionary<string,object>{["mergedMining"]=new {enabled=true,auxPoolId=auxiliary,requireAuxAddress=required}};
            cfg.Pools=[parent,..new[]{"doge-a","doge-b"}.Select(id=>new PoolConfig {Id=id,Enabled=true,PaymentProcessing=new(){PayoutScheme=PayoutScheme.SOLO}})];
            return cfg;
        }
        var current=Host("doge-b"); var stale=Host("doge-a");
        await ApproveMergedSenderAsync(db,current);
        using(var con=await db.Factory.OpenConnectionAsync())
        using(var pinned=con.BeginTransaction())
        {
            var policy=Assert.Single(new ShareRelay.MergedRoutes(current).Contracts);
            await policy.PinAsync(con,pinned,default);
            using var adminTx=db.Admin.BeginTransaction();
            await db.Admin.ExecuteAsync("SET LOCAL lock_timeout='250ms'",transaction:adminTx);
            var blocked=await Assert.ThrowsAsync<PostgresException>(()=>db.Admin.ExecuteAsync(
                "UPDATE miningcore_route_control.routes SET revision=revision+1 WHERE parent=@Parent",policy,adminTx));
            Assert.Equal("55P03",blocked.SqlState);
            adminTx.Rollback(); pinned.Commit();
            Assert.False(await con.ExecuteScalarAsync<bool>("SELECT has_table_privilege('miningcore_route_control.routes','UPDATE')"));
            using var test=con.BeginTransaction();
            await Assert.ThrowsAsync<LedgerVerificationException>(()=>(policy with {Revision=policy.Revision+1}).PinAsync(con,test,default));
        }
        stale.Persistence=current.Persistence;
        await using var sender=new AccountingLab(db,stale);
        await using var aligned=new AccountingLab(db,current);
        var win=PpsShare(stale.Pools[0]); win.AccountingRole=ShareAccountingRole.Parent;
        var aux=PpsShare(stale.Pools[1]); aux.AccountingRole=ShareAccountingRole.Auxiliary; aux.Miner="aux-beneficiary";
        aux.AccountingId=win.AccountingId; aux.Created=win.Created; win.PairedShare=aux;
        var candidate=win.SnapshotForBeamReceipt();
        candidate.BlockOnly=candidate.IsBlockCandidate=true; candidate.PairedShare=null;
        candidate.AccountingRole=ShareAccountingRole.None; candidate.AccountingId=null; candidate.RewardBasisSatoshis=0;
        candidate.PpsCalculatedAmount=null; candidate.WinningAccountingId=Guid.Parse(win.AccountingId);
        candidate.BlockHash=new string('a',64); candidate.BlockType="merged-parent-uncertain";
        candidate.TransactionConfirmationData=AuxPowBlockConfirmation.ReservationPrefix+AuxPowBlockConfirmation.CreateParentUncertain(candidate.BlockHash);
        using var tx=new ShareRelay(stale,sender.Bus);
        Assert.Equal(ShareRelay.WireFormat.LedgerBound,tx.PrepareEnvelope(win).Format); // locally legitimate
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>sender.Recorder.PersistSharesCoreAsync([win]));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>sender.Recorder.ReserveMergedCandidatesAsync([candidate],win,default));
        var solo=Host("doge-b"); solo.Pools[0].PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        solo.Persistence=current.Persistence;
        await using var oldSender=new AccountingLab(db,solo);
        await db.Admin.ExecuteAsync("UPDATE miningcore_route_control.routes SET auxiliary_scheme='PROP' WHERE parent='route-ltc'");
        await Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.AssertSoloCommissionRefusedAsync(oldSender.Recorder,"route-ltc","doge-b");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>oldSender.Recorder.PersistSharesCoreAsync([PpsShare(solo.Pools[0])]));
        await oldSender.Recorder.VerifyMergedIntakeAsync("other-ltc","other-doge",false,true,default);
        await db.Admin.ExecuteAsync("UPDATE miningcore_route_control.routes SET auxiliary_scheme='SOLO' WHERE parent='route-ltc'");
        // Inspect before any receiver has even been constructed.
        Assert.Equal(0L,await db.Admin.ExecuteScalarAsync<long>(@"SELECT (SELECT count(*) FROM shares)+(SELECT count(*) FROM blocks)+
            (SELECT count(*) FROM pps_share_credits)+(SELECT count(*) FROM share_accounting_groups)+(SELECT count(*) FROM balances)+(SELECT count(*) FROM balance_changes)"));
        var single=PpsShare(current.Pools[0]);
        Assert.False(new ShareRelay.MergedRoutes(current).Accepts(single));
        var optional=Host("doge-b",false); optional.Persistence=current.Persistence;
        Assert.True(new ShareRelay.MergedRoutes(optional).Accepts(single));
        await using var wrongPolicy=new AccountingLab(db,optional);
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>wrongPolicy.Recorder.PersistSharesCoreAsync([single]));
        win.PairedShare.PoolId="doge-b";
        await aligned.Recorder.ReserveMergedCandidatesAsync([candidate],win,default);
        await aligned.Recorder.PersistSharesCoreAsync([win]);
        Assert.Equal((2L,1L,1L,1L),await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT (SELECT count(*) FROM shares),
            (SELECT count(*) FROM blocks),(SELECT count(*) FROM pps_share_credits),(SELECT count(*) FROM balance_changes)"));
        Assert.Equal(new[]{("doge-b",aux.Miner),("route-ltc",win.Miner)},await db.Admin.QueryAsync<(string,string)>("SELECT poolid,miner FROM shares ORDER BY poolid"));
        Assert.Equal((win.Miner,win.PpsCalculatedAmount.Value),await db.Admin.QuerySingleAsync<(string,decimal)>("SELECT address,amount FROM balances"));
    }

    private static async Task CheckSoloMergedReplacementAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        await using var lease=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(default));
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var cluster=CapacityConfig();
        var writer=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
        foreach(var aux in new[]{true,false})
        foreach(var paid in new[]{true,false})
        // Both mixed directions, merged only, ordinary reorg and same-proof
        // recovery across the legacy NULL / bitcoin-direct representations.
        foreach(var route in new[]{"merged","ordinary-first","ordinary-last","ordinary","replay"})
        {
            var cfg=cluster.Pools[0];
            cfg.Id=$"solo-{aux}-{paid}-{route}"; cfg.Template=ModuleInitializer.CoinTemplates[aux?"dogecoin":"litecoin"];
            cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            var fees=0;
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(async c=>{
                await balances.AddAmountAsync(c.Arg<IDbConnection>(),c.Arg<IDbTransaction>(),cfg.Id,"fee",5,"fixture fee");
                fees++;
                return 45m;
            });
            for(var i=0;i<2;i++)
            {
                var type=route switch
                {
                    "ordinary" => null,
                    "replay" => i==0 ? null : "bitcoin-direct",
                    "ordinary-first" when i==0 => null,
                    "ordinary-last" when i==1 => null,
                    _ => aux ? "auxpow" : "merged-parent"
                };
                var b=new Block {PoolId=cfg.Id,BlockHeight=100,Type=type,Hash=new string(i==0 || route=="replay"?'a':'b',64),
                    Miner=i==0?"alice":"bob",Reward=50,Created=DateTime.UtcNow.AddSeconds(i),Status=BlockStatus.Pending,
                    TransactionConfirmationData="coinbase-"+i,NetworkDifficulty=1};
                b.MergedSoloEntitlement=b.IsMergedReward;
                if(i==1 && paid && route=="merged")
                {
                    // Recorded standalone SOLO is independent at a different
                    // height only, unlike ordinary rows with unknown history.
                    using var tx=db.Admin.BeginTransaction();
                    await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata)
                        VALUES(@Id,99,now(),'pending',1,'independent')",cfg,tx);
                    Assert.False(await db.Admin.ExecuteScalarAsync<bool>(BlockRepository.WalletHoldQuery(true,true),new{poolId=cfg.Id},tx));
                    tx.Rollback();
                }
                Assert.True(await blocks.InsertAsync(db.Admin,null,b));
                if(i==1 && paid)
                {
                    if(route=="replay") Assert.False(await blocks.InsertAsync(db.Admin,null,b));
                    await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                        VALUES(@Id,'bob','',100,1,1,now()-interval '1 minute')",cfg);
                    await writer.PayoutPoolBalancesAsync(pool,cfg,handler,default);
                    await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
                }
                b=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id));
                b.Status=i==0 && !paid ? BlockStatus.Orphaned : BlockStatus.Confirmed;
                await writer.RunBlockUpdateTransactionAsync(cfg,b,(c,t)=>b.Status==BlockStatus.Orphaned ?
                    blocks.UpdateBlockAsync(c,t,b) : writer.ApplyConfirmedBlockAsync(c,t,pool,b,handler,new SOLOPaymentScheme(shares,balances),default));
            }
            Assert.Equal(1,fees);
            Assert.Equal(new[]{(paid?"alice":"bob",45m),("fee",5m)},await db.Admin.QueryAsync<(string,decimal)>(
                "SELECT address,amount FROM balance_changes WHERE poolid=@Id ORDER BY address",cfg));
            Assert.Equal(paid?new[]{"confirmed","quarantined"}:new[]{"orphaned","confirmed"},await db.Admin.QueryAsync<string>(
                "SELECT status FROM blocks WHERE poolid=@Id ORDER BY id",cfg));
            if(paid)
            {
                Assert.Equal(new[]{("alice",45m),("fee",5m)},await db.Admin.QueryAsync<(string,decimal)>(
                    "SELECT address,amount FROM balances WHERE poolid=@Id ORDER BY address",cfg));
                Assert.Equal("bob",await db.Admin.QuerySingleAsync<string>("SELECT miner FROM shares WHERE poolid=@Id",cfg));
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE poolid=@Id",cfg));
                await writer.PayoutPoolBalancesAsync(pool,cfg,handler,default);
                await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
            }
        }
    }

    private static async Task CheckConcurrentSoloHeightAsync()
    {
        await using var db=await Database.Create();
        using var services=new ContainerBuilder().Build();
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.Id="solo-height-race";
        cfg.Template=ModuleInitializer.CoinTemplates["litecoin"];
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var time=DateTime.UtcNow;
        var candidate=new Block {PoolId=cfg.Id,BlockHeight=100,Created=time,Status=BlockStatus.Pending,
            Miner="bob",Reward=50,NetworkDifficulty=1,TransactionConfirmationData="legacy"};
        Assert.True(await blocks.InsertAsync(db.Admin,null,candidate));
        await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@Id,'bob','',100,1,1,@time)",new{cfg.Id,time});
        for(var pass=0;pass<2;pass++)
        {
            await using var owner=new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await owner.TryAcquireAsync(default));
            var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),owner,new ProcessStatus());
            var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id));
            row.Status=BlockStatus.Confirmed;
            await manager.RunBlockUpdateTransactionAsync(cfg,row,async (c,t)=>{
                Assert.Equal(0,pass);
                await balances.AddAmountAsync(c,t,cfg.Id,"fee",5,"rolled back fee");
                await balances.AddAmountAsync(c,t,cfg.Id,"bob",45,"rolled back credit");
                await shares.DeleteSettledSoloSharesAsync(c,t,cfg.Id,"bob",100,row.Created,default);
                Assert.True(await blocks.UpdateBlockAsync(c,t,row));
                // A recorder restores paid evidence between preflight and seal.
                Assert.True(await blocks.InsertAsync(db.Admin,null,new Block {PoolId=cfg.Id,BlockHeight=100,Created=time,
                    Status=BlockStatus.Confirmed,Type="bitcoin-direct",Hash=new string('a',64),Miner="alice",Reward=50,
                    NetworkDifficulty=1,TransactionConfirmationData="restored"}));
                return true;
            });
            Assert.Equal((1L,0L,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
                (SELECT count(*) FROM shares),(SELECT count(*) FROM balances),
                (SELECT count(*) FROM balance_changes),(SELECT count(*) FROM payments)"));
            Assert.Equal(pass==0?"pending":"quarantined",await db.Admin.QuerySingleAsync<string>(
                "SELECT status FROM blocks WHERE id=@Id",row));
        }
    }

    private static async Task CheckPendingWalletAdmissionAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        using var services=new ContainerBuilder().Build();
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        foreach(var coin in new[]{"litecoin","dogecoin"})
        foreach(var mode in new[]{PayoutScheme.SOLO,PayoutScheme.PROP})
        {
            cfg.Id=$"pending-{coin}-{mode}";
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            cfg.PaymentProcessing.PayoutScheme=mode;
            var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            var at=DateTime.UtcNow;
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata)
                VALUES(@id,101,@at,'confirmed',1,'paid');
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'alice',50,now(),now())",new{id=cfg.Id,at});
            var late=new Block {PoolId=cfg.Id,BlockHeight=100,Created=at.AddSeconds(1),Status=BlockStatus.Pending,
                Miner="bob",NetworkDifficulty=1,TransactionConfirmationData="late"};
            var selected=Substitute.For<IBalanceRepository>();
            async Task Pay(IBalanceRepository repo)
            {
                await using var owner=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await owner.TryAcquireAsync(default));
                var remote=new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),repo,cluster,
                    new MessageBus(),owner,new ProcessStatus());
                await remote.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            }
            using(var tx=db.Admin.BeginTransaction())
            {
                selected.GetPoolBalancesOverThresholdAsync(default,default,default).ReturnsForAnyArgs(async call=>{
                    var rows=await balances.GetPoolBalancesOverThresholdAsync(call.Arg<IDbConnection>(),cfg.Id,call.Arg<decimal>());
                    Assert.Single(rows);
                    Assert.True(await blocks.InsertAsync(db.Admin,tx,late));
                    return rows;
                });
                await Pay(selected);
                await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
                tx.Commit();
            }
            // Restart with no classification result (daemon unavailable).
            await Pay(balances);
            await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@Id",cfg));
            Assert.Equal(50m,await balances.GetBalanceAsync(db.Admin,cfg.Id,"alice"));
            var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id));
            row.Status=BlockStatus.Orphaned;
            Assert.True(await db.Factory.RunTx((c,t)=>blocks.UpdateBlockAsync(c,t,row)));
            // A normal new height is not a reason to interrupt payouts.
            late.BlockHeight=102;
            Assert.True(await blocks.InsertAsync(db.Admin,null,late));
            await Pay(balances);
            await handler.Received(1).PayoutAsync(pool,Arg.Is<Balance[]>(v=>v.Length==1 && v[0].Amount==50),default);
        }
    }

    private static async Task CheckMergedWalletConflictAsync(bool lateOnly=false,bool inverted=false,bool sameHeight=false,
        bool ordinaryPaid=false,bool ordinaryPending=false)
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.Id="doge-conflict"; cfg.Template=ModuleInitializer.CoinTemplates["dogecoin"];
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        await CommissionFixtureRoundAsync(db,cfg);
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(cfg);
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var injected=Substitute.For<IBalanceRepository>();
        var handler=Substitute.For<IPayoutHandler>();
        var win=Guid.NewGuid();
        var at=DateTime.UtcNow;
        var paid=new Block {PoolId=cfg.Id,BlockHeight=101,Type=ordinaryPaid ? null : "auxpow",Hash=new string('a',64),
            Miner="alice",Reward=50,Created=at,Status=BlockStatus.Confirmed,WinningAccountingId=ordinaryPaid ? null : win,
            TransactionConfirmationData="coinbase",NetworkDifficulty=1};
        Assert.True(await blocks.InsertAsync(db.Admin,null,paid));
        await db.Admin.ExecuteAsync(@"INSERT INTO balances(poolid,address,amount,created,updated)
            VALUES(@id,'alice',50,now(),now()),('doge-unrelated','bob',12,now(),now())",new{id=cfg.Id});
        var inject=true;
        injected.GetPoolBalancesOverThresholdAsync(default,default,default).ReturnsForAnyArgs(async call=>{
            var selected=await balances.GetPoolBalancesOverThresholdAsync(call.Arg<IDbConnection>(),call.Arg<string>(),call.Arg<decimal>());
            Assert.Single(selected);
            if(inject)
            {
                inject=false;
                paid.Type="auxpow-claim";
                paid.TransactionConfirmationData=AuxPowBlockConfirmation.RejectionPrefix+AuxPowBlockConfirmation.ReservationPrefix+
                    AuxPowBlockConfirmation.CreateClaim(paid.Hash,new string('d',160));
                Assert.True(await blocks.InsertAsync(db.Admin,null,paid));
            }
            return selected;
        });
        using var services=new ContainerBuilder().Build();
        for(var pass=0;!lateOnly && pass<2;pass++)
        {
            await using var lease=new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await lease.TryAcquireAsync(default));
            var manager=new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),injected,cluster,
                new MessageBus(),lease,new ProcessStatus());
            await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
            if(pass==1)
            {
                cfg.Id="doge-unrelated";
                await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
                await handler.Received(1).PayoutAsync(pool,Arg.Is<Balance[]>(v=>v.Length==1 && v[0].Amount==12),default);
            }
        }
        cfg.Id="doge-conflict";
        var older=new Block {PoolId=cfg.Id,Miner="finder",BlockHeight=sameHeight?101UL:100UL,Type=ordinaryPending ? null : "auxpow",Hash=new string('b',64),
            Reward=50,Created=at.AddSeconds(inverted?1:-1),Status=BlockStatus.Pending,WinningAccountingId=ordinaryPending ? null : Guid.NewGuid(),
            TransactionConfirmationData="older",NetworkDifficulty=1};
        Assert.True(await blocks.InsertAsync(db.Admin,null,older));
        // Classify the persisted observation, as the real payout loop does. An
        // in-memory UTC timestamp can have finer precision than PostgreSQL's.
        older=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id));
        if(ordinaryPending)
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@PoolId,@Miner,'',@height,1,1,@Created)",new{older.PoolId,older.Miner,height=(long)older.BlockHeight,older.Created});
        else await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@w,2,repeat('A',64),@t);
            INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
            VALUES(@id,'finder','',@height,1,1,@t,@w,3,5000000000)",new{id=cfg.Id,t=older.Created,w=older.WinningAccountingId,height=(long)older.BlockHeight});
        using(var tx=db.Admin.BeginTransaction())
        {
            if(!ordinaryPending) Assert.True(await blocks.LockWinningShareAsync(db.Admin,tx,older));
            Assert.True((await blocks.GetSharedRoundHoldAsync(db.Admin,tx,older,true)).AlreadySettled);
            Assert.True(await blocks.SharedRoundChangedAtCommitAsync(db.Admin,tx,older,true));
            tx.Rollback();
        }
        await using var settlementOwner=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await settlementOwner.TryAcquireAsync(default));
        var writer=new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),balances,cluster,
            new MessageBus(),settlementOwner,new ProcessStatus());
        older.Status=BlockStatus.Confirmed;
        await writer.RunBlockUpdateTransactionAsync(cfg,older,(_,_)=>throw new InvalidOperationException("late allocation reached fee or share processing"));
        Assert.Equal("quarantined",await db.Admin.QuerySingleAsync<string>("SELECT status FROM blocks WHERE id=@Id",older));
        Assert.Equal((0L,1L,50m),await db.Admin.QuerySingleAsync<(long,long,decimal)>(@"SELECT
            (SELECT count(*) FROM balance_changes WHERE poolid=@PoolId),(SELECT count(*) FROM shares WHERE poolid=@PoolId),
            (SELECT amount FROM balances WHERE poolid=@PoolId)",older));
        if(lateOnly)
        {
            Assert.Equal("confirmed",await db.Admin.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid=@id AND hash=@hash",new{id=cfg.Id,hash=paid.Hash}));
            Assert.Contains("older",await db.Admin.QuerySingleAsync<string>("SELECT transactionconfirmationdata FROM blocks WHERE id=@Id",older));
            if(ordinaryPaid || ordinaryPending)
            {
                var paidId=await db.Admin.QuerySingleAsync<long>("SELECT id FROM blocks WHERE poolid=@PoolId AND hash=@Hash",paid);
                Assert.Contains($"settled-row:{paidId}",await db.Admin.QuerySingleAsync<string>("SELECT transactionconfirmationdata FROM blocks WHERE id=@Id",older));
            }
            await writer.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            if(ordinaryPending)
            {
                // A legacy ordinary quarantine predates the explicit late-winner marker.
                await db.Admin.ExecuteAsync("UPDATE blocks SET transactionconfirmationdata='older' WHERE id=@Id",older);
            }
            await settlementOwner.DisposeAsync();
            await using var restarted=new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await restarted.TryAcquireAsync(default));
            var next=new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),balances,cluster,new MessageBus(),restarted,new ProcessStatus());
            await next.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
            Assert.Equal(0,await db.Admin.QuerySingleAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
            cfg.Id="doge-unrelated";
            await next.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            await handler.Received(1).PayoutAsync(pool,Arg.Is<Balance[]>(v=>v.Length==1 && v[0].Amount==12),default);
        }
    }

    private static async Task CheckMergedOrderAsync(Database db,IConnectionFactory cf,PayoutManager manager,PoolConfig cfg,
        IMiningPool pool,IPayoutHandler handler,IPayoutScheme scheme,IBlockRepository blocks)
    {
        var t=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        foreach(var scenario in new[]{"inverted","concurrent","legacy","drain"})
        {
            var id=cfg.Id="merged-order-"+scenario;
            await CommissionFixtureRoundAsync(db,cfg);
            Block Candidate(int height,string miner,int second)=>new() {PoolId=id,Type="auxpow",Hash=height.ToString("x64"),
                TransactionConfirmationData=height.ToString(),Status=BlockStatus.Pending,NetworkDifficulty=1,BlockHeight=(ulong)height,
                Reward=50,Miner=miner,Created=t.AddSeconds(second),WinningAccountingId=Guid.NewGuid()};
            var low=Candidate(100,"bob",2);
            var high=Candidate(101,"carol",scenario=="drain"?3:1);
            async Task RecordShare(Block b)
            {
                await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@win,2,repeat('A',64),@Created);
                    INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
                    VALUES(@PoolId,@Miner,'',@height,1,1,@Created,@win,3,5000000000)",
                    new{b.PoolId,b.Miner,b.Created,height=(long)b.BlockHeight,win=b.WinningAccountingId});
            }
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'alice','',100,1,1,@t)",new{id,t});
            await RecordShare(low);
            if(scenario is "drain" or "legacy") low.WinningAccountingId=null;
            if(scenario!="concurrent") Assert.True(await blocks.InsertAsync(db.Admin,null,low));
            if(scenario=="drain")
            {
                Assert.True(await blocks.HasUnboundMergedRoundsAsync(db.Admin,[id],default));
                // Simulate the OLD writer after producer shutdown and independently verified
                // complete input. No new-version guard is bypassed in the production cutover.
                low.Id=await db.Admin.ExecuteScalarAsync<long>("SELECT id FROM blocks WHERE poolid=@id",new{id});
                low.Status=BlockStatus.Confirmed;
                Assert.True(await cf.RunTx((c,tx)=>manager.ApplyConfirmedBlockAsync(c,tx,pool,low,handler,scheme,default)));
                Assert.False(await blocks.HasUnboundMergedRoundsAsync(db.Admin,[id],default));
            }
            await RecordShare(high);
            Assert.True(await blocks.InsertAsync(db.Admin,null,high));
            if(scenario=="concurrent")
            {
                high.Id=await db.Admin.ExecuteScalarAsync<long>("SELECT id FROM blocks WHERE poolid=@id",new{id});
                high.Status=BlockStatus.Confirmed;
                var provisional=false;
                await manager.RunBlockUpdateTransactionAsync(cfg,high,async(c,tx)=>{
                    Assert.True(await blocks.InsertAsync(db.Admin,null,low)); // separate connection, after initial guard
                    provisional=await manager.ApplyConfirmedBlockAsync(c,tx,pool,high,handler,scheme,default);
                    return provisional;
                });
                Assert.True(provisional);
            }
            for(var pass=0;pass<2;pass++)
            {
                await manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
                var drained=scenario=="drain";
                foreach(var table in new[]{"balances","balance_changes"})
                    Assert.Equal(drained?new[]{("alice",25m),("bob",25m),("carol",50m)}:Array.Empty<(string,decimal)>(),
                        (await db.Admin.QueryAsync<(string,decimal)>($"SELECT address,amount FROM {table} WHERE poolid=@id ORDER BY address",new{id})).ToArray());
                Assert.Equal(drained?Array.Empty<string>():new[]{"alice","bob","carol"},(await db.Admin.QueryAsync<string>(
                    "SELECT miner FROM shares WHERE poolid=@id ORDER BY miner",new{id})).ToArray());
                Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status=@status",
                    new{id,status=drained?"confirmed":"pending"}));
            }
        }
    }

    private async Task CheckConcurrentRoundAsync(Database db,IConnectionFactory cf,PayoutManager manager,PoolConfig cfg,
        IMiningPool pool,IPayoutHandler handler,IPayoutScheme scheme,IBlockRepository blocks,IMessageBus notices)
    {
        var id=cfg.Id="concurrent-shared-round";
        var t=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        Block Candidate(int height,int minute) => new() {PoolId=id,BlockHeight=(ulong)height,Created=t.AddMinutes(minute),
            Miner=height==1?"alice":"bob",NetworkDifficulty=1,Status=BlockStatus.Pending,Reward=50,TransactionConfirmationData=height.ToString()};
        Task AddShare(Block b,IDbTransaction tx=null)=>db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@PoolId,@Miner,'',@height,1,1,@Created)",new{b.PoolId,b.Miner,height=checked((long)b.BlockHeight),b.Created},tx);
        var b=Candidate(2,2);
        Assert.True(await blocks.InsertAsync(db.Admin,null,b));
        await AddShare(b);
        b=await db.Admin.QuerySingleAsync<Block>("SELECT * FROM blocks WHERE poolid=@id",new{id});
        b.Status=BlockStatus.Confirmed;
        var attempted=false;
        await manager.RunBlockUpdateTransactionAsync(cfg,b,async (con,tx)=>{
            // Writer B has already checked order. A commits share and candidate
            // from an independent backend before B opens its consuming cursor.
            using var intake=db.Admin.BeginTransaction();
            var a=Candidate(1,1);
            await AddShare(a,intake);
            Assert.True(await blocks.InsertAsync(db.Admin,intake,a));
            intake.Commit();
            attempted=await manager.ApplyConfirmedBlockAsync(con,tx,pool,b,handler,scheme,default);
            Assert.Equal(2,await con.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id},tx));
            return attempted;
        });
        Assert.True(attempted);
        Assert.Equal((2L,2L,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
            (SELECT count(*) FROM blocks WHERE poolid=@id AND status='pending'),(SELECT count(*) FROM shares WHERE poolid=@id),
            (SELECT count(*) FROM balance_changes WHERE poolid=@id),(SELECT count(*) FROM balances WHERE poolid=@id)",new{id}));
        for(var i=0;i<2;i++) await manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(new[]{("alice",50m),("bob",50m)},(await db.Admin.QueryAsync<(string,decimal)>(
                $"SELECT address,amount FROM {table} WHERE poolid=@id ORDER BY address",new{id})).ToArray());
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status='confirmed'",new{id}));
        id=cfg.Id="tied-shared-round";
        var tied=Candidate(1,1);
        await cf.RunTx(async(con,tx)=>{
            Assert.False(await blocks.SharedRoundChangedAtCommitAsync(con,tx,tied));
            using var intake=db.Admin.BeginTransaction();
            await db.Admin.ExecuteAsync("SET LOCAL lock_timeout='150ms'",transaction:intake);
            var ex=await Assert.ThrowsAsync<PostgresException>(()=>blocks.InsertAsync(db.Admin,intake,tied));
            Assert.Equal("55P03",ex.SqlState);
            intake.Rollback();
        });
        foreach(var row in new[]{tied,Candidate(2,1),Candidate(3,3)})
        {
            Assert.True(await blocks.InsertAsync(db.Admin,null,row)); await AddShare(row);
        }
        for(var i=0;i<3;i++) await manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
        Assert.Equal(new[]{"quarantined","quarantined","pending"},(await db.Admin.QueryAsync<string>(
            "SELECT status FROM blocks WHERE poolid=@id ORDER BY blockheight",new{id})).ToArray());
        Assert.Equal((3L,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long)>(@"SELECT (SELECT count(*) FROM shares WHERE poolid=@id),
            (SELECT count(*) FROM balances WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id)",new{id}));
        AdminNotification[] Alerts(string reason)=>notices.ReceivedCalls().Select(call=>call.GetArguments()[0]).OfType<AdminNotification>()
            .Where(n=>n.PoolId==id && n.Subject=="Shared reward allocation held" && n.Message.Contains(reason)).ToArray();
        foreach(var row in new[]{Candidate(4,4),Candidate(5,4)})
            Assert.True(await blocks.InsertAsync(db.Admin,null,row));
        await manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
        var alerts=Alerts("ambiguous equal timestamps");
        Assert.Equal(4,alerts.Length);
        foreach(var row in await db.Admin.QueryAsync<long>("SELECT id FROM blocks WHERE poolid=@id AND status='quarantined'",new{id}))
            Assert.Contains(alerts,n=>n.Message.Contains($"rows {row} and "));
        // Check the production lookup on real history, without forcing a plan.
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,miner,status,blockheight,networkdifficulty,created,transactionconfirmationdata)
            SELECT @id,'old','confirmed',i,1,@t-i*interval '1 minute',i::text FROM generate_series(1,20000)i;
            ANALYZE blocks",new{id,t});
        foreach(var at in new[]{t.AddMinutes(4),t.AddSeconds(1)})
        {
            var plan=string.Join("\n",await db.Admin.QueryAsync<string>("EXPLAIN (ANALYZE,BUFFERS) "+BlockRepository.SharedRoundQuery,
                new{PoolId=id,Id=0L,Created=at}));
            output.WriteLine(plan);
            Assert.Contains("idx_blocks_round_settled",plan);
            Assert.Contains("idx_blocks_round_unresolved",plan);
        }

        const string inverted="merged-inversion-plan";
        var probe=new {PoolId=inverted,Created=t.AddSeconds(100001),height=100001,Id=0L};
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,miner,status,type,blockheight,networkdifficulty,created,transactionconfirmationdata)
            SELECT @inverted,'finder','confirmed','auxpow',i,1,@t+i*interval '1 second',i::text FROM generate_series(1,100000)i;
            ANALYZE blocks",new{inverted,t});
        foreach(var mixed in new[]{false,true})
        {
            if(mixed)
                await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,miner,status,type,blockheight,networkdifficulty,created,transactionconfirmationdata)
                    VALUES(@inverted,'first','pending','auxpow',99999,1,@t+interval '2 days','x'),(@inverted,'paid','confirmed','auxpow',100003,1,@t,'y')",new{inverted,t});
            var plan=string.Join("\n",await db.Admin.QueryAsync<string>("EXPLAIN (ANALYZE,BUFFERS) "+BlockRepository.MergedOrderQuery,probe));
            output.WriteLine(plan);
            var hit=await db.Admin.QuerySingleOrDefaultAsync<SharedRoundHold>(BlockRepository.MergedOrderQuery,probe);
            Assert.Equal(mixed,hit?.AlreadySettled==true);
            if(!mixed) Assert.Null(hit);
            var buffers=System.Text.RegularExpressions.Regex.Match(plan,@"Buffers: shared hit=(\d+)(?: read=(\d+))?");
            Assert.True(buffers.Success && buffers.Groups.Cast<System.Text.RegularExpressions.Group>().Skip(1)
                .Where(g=>g.Success).Sum(g=>int.Parse(g.Value))<256,plan);
        }
        const string backlog="wallet-backlog";
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,miner,status,blockheight,networkdifficulty,created,transactionconfirmationdata)
            SELECT @backlog,'finder','confirmed',i,1,@t+i*interval '1 second',i::text FROM generate_series(1,100000)i;
            ANALYZE blocks",new{backlog,t});
        var walletArgs=new {poolId=backlog};
        var termsPlan=string.Join("\n",await db.Admin.QueryAsync<string>(
            "EXPLAIN (ANALYZE,BUFFERS) "+OrdinaryRewardPolicy.Mismatch,
            new {poolId=backlog,policy="test",merged=Array.Empty<string>()}));
        Assert.Contains("idx_blocks_round_unresolved",termsPlan);
        Assert.DoesNotContain("Seq Scan on blocks",termsPlan);
        output.WriteLine(termsPlan);
        var emptyPlan=string.Join("\n",await db.Admin.QueryAsync<string>(
            "EXPLAIN (ANALYZE,BUFFERS) "+BlockRepository.WalletHoldQuery(true,true),walletArgs));
        output.WriteLine(emptyPlan);
        Assert.Contains("never executed",emptyPlan);
        Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,backlog,default));
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,miner,status,blockheight,networkdifficulty,created,transactionconfirmationdata)
            SELECT @backlog,'finder','pending',i,1,@t+i*interval '1 second',i::text FROM generate_series(100001,102000)i;
            ANALYZE blocks",new{backlog,t});
        output.WriteLine(string.Join("\n",await db.Admin.QueryAsync<string>(
            "EXPLAIN (ANALYZE,BUFFERS) "+BlockRepository.WalletHoldQuery(true,true),walletArgs)));
        Assert.False(await db.Admin.ExecuteScalarAsync<bool>(BlockRepository.WalletHoldQuery(true,true),walletArgs));
        await db.Admin.ExecuteAsync("UPDATE blocks SET created=@t WHERE poolid=@backlog AND blockheight=102000",new{t,backlog});
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>(BlockRepository.WalletHoldQuery(true,true),walletArgs));
        await db.Admin.ExecuteAsync(@"DELETE FROM blocks WHERE poolid=@backlog AND status='pending' AND blockheight<>102000;
            UPDATE blocks SET type='merged-parent',hash=lpad(to_hex(blockheight),64,'0'),mergedsoloentitlement=true
            WHERE poolid=@backlog AND status='confirmed';
            ANALYZE blocks",new{backlog});
        Assert.DoesNotContain("to_jsonb",BlockRepository.WalletHoldQuery(true,true));
        output.WriteLine(string.Join("\n",await db.Admin.QueryAsync<string>(
            "EXPLAIN (ANALYZE,BUFFERS) "+BlockRepository.WalletHoldQuery(true,true),walletArgs)));
        Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,backlog,default));
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>(BlockRepository.WalletHoldQuery(false,false),walletArgs));
        await db.Admin.ExecuteAsync("UPDATE blocks SET mergedsoloentitlement=NULL WHERE poolid=@backlog AND blockheight=100000",new{backlog});
        Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,backlog,default));
        const string history="merged-effort-history";
        await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            SELECT @history,'finder','',i,1,1,@t+i*interval '1 second' FROM generate_series(1,50000)i;
            ANALYZE shares",new{history,t});
        var effortArgs=new{poolId=history,miner="finder",start=t.AddSeconds(49995),end=t.AddSeconds(50000),previousHeight=49990,maxHeight=50000};
        var effortPlan=string.Join("\n",await db.Admin.QueryAsync<string>("EXPLAIN (ANALYZE, BUFFERS) "+ShareRepository.MergedEffortQuery,effortArgs));
        output.WriteLine(effortPlan);
        Assert.Contains("idx_shares_pool_height_created",effortPlan);
        Assert.DoesNotContain("Seq Scan on shares",effortPlan);
        Assert.Equal((10d,10d),await db.Admin.QuerySingleAsync<(double,double)>(ShareRepository.MergedEffortQuery,effortArgs));

        id=cfg.Id="persistent-root";
        var clock=Assert.IsType<ManualTimeProvider>(manager.BeamHoldClock);
        ulong pending=1;
        handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(args=>{
            var rows=args.Arg<Block[]>();
            foreach(var row in rows.Where(row=>row.BlockHeight!=pending)) row.Status=BlockStatus.Confirmed;
            return Task.FromResult(rows);
        });
        async Task Record(int height,int minute)
        {
            var row=Candidate(height,minute);
            Assert.True(await blocks.InsertAsync(db.Admin,null,row));
            await AddShare(row);
        }
        Task Cycle()=>manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
        for(var i=1;i<=3;i++) await Record(i,i);
        await Cycle();
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(14));
        await Cycle();
        Assert.Empty(Alerts("persistent unresolved round"));
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(1));
        await Cycle(); await Cycle();
        var ids=(await db.Admin.QueryAsync<long>("SELECT id FROM blocks WHERE poolid=@id ORDER BY blockheight",new{id})).ToArray();
        Assert.Contains($"rows {ids[1]} and {ids[0]}:",Assert.Single(Alerts("persistent unresolved round")).Message);
        pending=0; await Cycle();
        Assert.Equal(3,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status='confirmed'",new{id}));

        pending=4;
        for(var i=4;i<=6;i++) await Record(i,i);
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(20));
        await Cycle(); Assert.Single(Alerts("persistent unresolved round"));
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(15)); await Cycle();
        Assert.Equal(2,Alerts("persistent unresolved round").Length);
        // A late candidate tied with an already paid row needs its own immediate
        // notice, even after the persistent reminder and without a handler callback.
        await Record(7,3); await Cycle(); await Cycle();
        var late=await db.Admin.QuerySingleAsync<(long Id,string Status)>(
            "SELECT id,status FROM blocks WHERE poolid=@id AND blockheight=7",new{id});
        Assert.Equal("quarantined",late.Status);
        Assert.Contains($"rows {late.Id} and {ids[2]}:",Assert.Single(Alerts("equal timestamp with settled round")).Message);
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(150m,await db.Admin.ExecuteScalarAsync<decimal>($"SELECT sum(amount) FROM {table} WHERE poolid=@id",new{id}));

    }

    private static async Task CheckOrdinaryOrderAsync(Database db,IConnectionFactory cf,PoolConfig prototype,
        string coin,IPayoutScheme scheme,IBlockRepository blocks,IShareRepository shares,IBalanceRepository balances)
    {
        var id = $"ordinary-inverted-{coin}-{prototype.PaymentProcessing.PayoutScheme}";
        var cfg = new PoolConfig {Id=id,Template=ModuleInitializer.CoinTemplates[coin],
            PaymentProcessing=prototype.PaymentProcessing,RewardRecipients=[]};
        cfg.OrdinaryRewardPolicy = OrdinaryRewardPolicy.Capture(cfg);
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        var handler = Substitute.For<IPayoutHandler>();
        handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
        handler.AdjustBlockEffort(Arg.Any<double>()).Returns(c=>c.Arg<double>());
        var omitLower = true;
        handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(call=>{
            var rows = call.Arg<Block[]>().Where(b=>!omitLower || b.BlockHeight==102).ToArray();
            foreach(var row in rows) row.Status=BlockStatus.Confirmed;
            return rows;
        });
        var time = DateTime.UtcNow.AddMinutes(-10);
        var concurrent = true;
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(async call=>{
            await balances.AddAmountAsync(call.Arg<IDbConnection>(),call.Arg<IDbTransaction>(),id,"fee",2m,"fee");
            if(concurrent)
            {
                concurrent=false;
                // Independent recorder commits after the initial check. The final seal
                // must roll back fees and share consumption despite the later timestamp.
                Assert.True(await blocks.InsertAsync(db.Admin,null,new Block {PoolId=id,BlockHeight=101,
                    Created=time.AddMilliseconds(300),Status=BlockStatus.Pending,NetworkDifficulty=2,
                    Miner="alice",Reward=32,TransactionConfirmationData="lower",OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy}));
            }
            return 30m;
        });
        using var services = new ContainerBuilder().Build();
        Task Cycle() => new PayoutManager(services,cf,blocks,shares,balances,
            new ClusterConfig {Pools=[cfg],PaymentProcessing=new()},new MessageBus(),
            Substitute.For<IPayoutManagerLease>(),new ProcessStatus()).UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,miner,reward,transactionconfirmationdata,ordinaryrewardpolicy)
            VALUES(@id,102,@time,'pending',1,'bob',32,'higher',@policy);
            INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@id,'dan','',101,1,2,@time-interval '2 seconds'),(@id,'alice','',101,1,2,@time-interval '1 second'),
                  (@id,'bob','',102,1,1,@time)",new{id,time,policy=cfg.OrdinaryRewardPolicy});
        await Cycle();
        Assert.False(concurrent);
        await Cycle(); // Omitted lower candidate remains visible in the persisted history.
        omitLower=false;
        await Cycle(); // Both directions of the inversion must defer.
        Assert.Equal((2L,3L,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
            (SELECT count(*) FROM blocks WHERE poolid=@id AND status='pending'),(SELECT count(*) FROM shares WHERE poolid=@id),
            (SELECT count(*) FROM balances WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id)",new{id}));
        // Simulate independent evidence resolving the lower timestamp. Direct settlement
        // must not be a custodial boundary, even with an otherwise conflicting height.
        await db.Admin.ExecuteAsync(@"UPDATE blocks SET created=@time-interval '1 second' WHERE poolid=@id AND blockheight=101;
            INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata,type,
                settlementmode,grossrewardsatoshis,directminerrewardsatoshis,directminerscriptpubkey,directrecipientoutputs,
                directsubmissionstate,directsubmissionattempts,directsubmissiondefinitivemisses)
            VALUES(@id,103,@time+interval '1 second','confirmed',1,'direct','bitcoin-coinbase-direct',
                'coinbase-direct',1,1,'51','[]','legacy-observed',0,0)",new{id,time});
        await Cycle();
        await Cycle();
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(new[]{("alice",15m),("bob",30m),("dan",15m),("fee",4m)},
                await db.Admin.QueryAsync<(string,decimal)>($"SELECT address,sum(amount) FROM {table} WHERE poolid=@id GROUP BY address ORDER BY address",new{id}));
        Assert.Equal(scheme is PROPPaymentScheme ? 0 : 1,
            await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
        using(var tx=db.Admin.BeginTransaction())
        {
            var next=new Block {PoolId=id,BlockHeight=103,Created=time.AddMinutes(1),Status=BlockStatus.Pending,
                NetworkDifficulty=1,Miner="next",TransactionConfirmationData="custodial"};
            Assert.Null(await blocks.GetCustodialConflictAsync(db.Admin,tx,next,false,true));
            Assert.True(await blocks.InsertAsync(db.Admin,tx,next));
            Assert.False(await db.Admin.ExecuteScalarAsync<bool>(BlockRepository.WalletHoldQuery(true,true),new {poolId=id},tx));
            tx.Rollback();
        }
        // The real shared allocator just consumed this history. A restarted
        // owner with a different scheme cannot undo that fact by confirming a late proof.
        cfg.PaymentProcessing=new() { Enabled=true, PayoutScheme=PayoutScheme.SOLO };
        cfg.OrdinaryRewardPolicy = OrdinaryRewardPolicy.Capture(cfg);
        var late = new Block {PoolId=id,BlockHeight=100,Created=time.AddMinutes(1),Status=BlockStatus.Pending,
            OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy,
            NetworkDifficulty=1,Miner="late",Reward=32,TransactionConfirmationData="legacy"};
        Assert.True(await blocks.InsertAsync(db.Admin,null,late));
        late=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
        Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        var remaining=await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id});
        scheme=new SOLOPaymentScheme(shares,balances);
        await Cycle();
        await Cycle();
        var evidence=await db.Admin.QuerySingleAsync<string>(
            "SELECT transactionconfirmationdata FROM blocks WHERE id=@Id AND status='quarantined'",late);
        Assert.StartsWith("merged-conflict:",evidence);
        Assert.Contains("legacy",evidence);
        Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        Assert.Equal(remaining,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
        foreach(var table in new[]{"balances","balance_changes"})
            Assert.Equal(new[]{("alice",15m),("bob",30m),("dan",15m),("fee",4m)},
                await db.Admin.QueryAsync<(string,decimal)>($"SELECT address,sum(amount) FROM {table} WHERE poolid=@id GROUP BY address ORDER BY address",new{id}));
        late.Status=BlockStatus.Quarantined;
        await Assert.ThrowsAsync<ArgumentNullException>(()=>blocks.UpdateBlockAsync(db.Admin,null,late));
    }

    private static async Task CheckOrdinaryCutoffAsync(Database db,IConnectionFactory cf,PoolConfig prototype,
        IPayoutScheme scheme,IBlockRepository blocks,IShareRepository shares,IBalanceRepository balances)
    {
        using var services = new ContainerBuilder().Build();
        foreach(var parent in new[]{true,false})
        {
            var mode = prototype.PaymentProcessing.PayoutScheme;
            var id = $"ordinary-{mode}-{parent}";
            var cfg = new PoolConfig { Id=id, Template=ModuleInitializer.CoinTemplates[parent ? "litecoin" : "dogecoin"],
                RewardRecipients=[], PaymentProcessing=prototype.PaymentProcessing };
            var cluster = new ClusterConfig { Pools=[cfg], PaymentProcessing=new() };
            var pool = Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler = Substitute.For<IPayoutHandler>();
            handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
            handler.AdjustBlockEffort(Arg.Any<double>()).Returns(c=>c.Arg<double>());
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(50m);
            handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(c=>{
                var rows=c.Arg<Block[]>();
                foreach(var b in rows) b.Status=BlockStatus.Confirmed;
                return rows;
            });
            Task Cycle() => new PayoutManager(services,cf,blocks,shares,balances,cluster,new MessageBus(),
                Substitute.For<IPayoutManagerLease>(),new ProcessStatus()).UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
            var time = DateTime.UtcNow.AddMinutes(-10);
            var next = time.AddSeconds(1);
            var win = Guid.NewGuid();
            await db.Admin.ExecuteAsync(@"INSERT INTO miningcore_route_control.routes VALUES('shares'::regclass,
                @ltc,@doge,1,true,@leftScheme,@rightScheme);
                INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
                    VALUES(@id,101,1,'pending','alice',50,'ordinary',@time);
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                    VALUES(@id,'alice','',101,1,1,@time),(@id,'bob','',102,1,1,@time-interval '300 milliseconds'),
                          (@id,'alice','',102,1,1,@time-interval '200 milliseconds')",
                new {id,time,ltc=parent?id:"parent-"+id,doge=parent?"aux-"+id:id,
                    leftScheme=parent?mode.ToString():"SOLO",rightScheme=parent?"SOLO":mode.ToString()});
            await Cycle(); await Cycle();
            Assert.Equal(("alice",50m),await db.Admin.QuerySingleAsync<(string,decimal)>(
                "SELECT address,amount FROM balance_changes WHERE poolid=@id",new{id}));
            Assert.Equal((1d,1d),await db.Admin.QuerySingleAsync<(double,double)>(
                "SELECT effort,minereffort FROM blocks WHERE poolid=@id",new{id}));
            Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND blockheight=102",new{id}));
            await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@win,2,repeat('A',64),@next);
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
                    VALUES(@id,'carol','',102,1,1,@next,@win,@role,5000000000);
                INSERT INTO blocks(poolid,blockheight,type,networkdifficulty,status,miner,reward,transactionconfirmationdata,created,winningaccountingid)
                    VALUES(@id,102,@kind,1,'pending','carol',50,'merged',@next,@win)",
                new {id,next,win,role=parent?2:3,kind=parent?"merged-parent":"auxpow"});
            await Cycle(); await Cycle();
            Assert.Equal(("confirmed",3d,1d),await db.Admin.QuerySingleAsync<(string,double,double)>(
                "SELECT status,effort,minereffort FROM blocks WHERE poolid=@id AND blockheight=102",new{id}));
            Assert.Equal(100m,await db.Admin.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balance_changes WHERE poolid=@id",new{id}));
            Assert.Equal(mode==PayoutScheme.PROP ? 3 : 1,await db.Admin.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM balance_changes WHERE poolid=@id AND amount<50 OR poolid=@id AND address='carol' AND amount=50",new{id}));
        }
    }

    private static async Task CheckAuxiliaryCutoffAsync(Database db,IConnectionFactory cf,PayoutManager manager,PoolConfig cfg,
        IMiningPool pool,IPayoutScheme scheme,IBlockRepository blocks,IShareRepository shares,IBalanceRepository balances)
    {
        var prop=cfg.PaymentProcessing.PayoutScheme==PayoutScheme.PROP;
        var time=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        foreach(var uncertain in new[]{false,true})
        foreach(var legacy in new[]{false,true})
        {
            var id=cfg.Id=$"aux-boundary-{cfg.PaymentProcessing.PayoutScheme}-{uncertain}-{legacy}";
            await CommissionFixtureRoundAsync(db,cfg);
            Task Share(string miner,int height,DateTime created)=>db.Admin.ExecuteAsync(@"INSERT INTO shares
                (poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created) VALUES(@id,@miner,'',@height,1,1,@created)",
                new{id,miner,height,created});
            await Share("bob",100,time.AddMinutes(-2));
            var header=string.Concat(Enumerable.Repeat(Guid.NewGuid().ToString("N"),5));
            var marker=await Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.RecordDelayedAuxiliaryAsync(
                time,uncertain,async ()=>
                {
                    await Share("next",101,time.AddMinutes(-1)); // Earlier timestamp: must survive pruning.
                    await Share("ahead",101,time); // Sorts before Alice in an equal-time PPLNS window.
                    await Share("alice",101,time.AddSeconds(-1)); // Same finder, wrong height.
                },header:header);
            var alice=new Block { PoolId=id, Miner=marker.Miner, BlockHeight=(ulong)marker.BlockHeight, NetworkDifficulty=marker.NetworkDifficulty,
                Reward=50,Status=BlockStatus.Pending,Type=marker.BlockType,Hash=marker.BlockHash,Created=legacy?time.AddMinutes(2):marker.Created,
                WinningAccountingId=legacy?null:marker.WinningAccountingId,
                TransactionConfirmationData=marker.TransactionConfirmationData };
            Assert.True(await blocks.InsertAsync(db.Admin,null,alice));
            cfg.Address="pool"; cfg.RewardRecipients=[new(){Address="fee",Percentage=10m}];
            var fee=new PayoutHandlerBaseTests.TestPayoutHandler(cf,AutoMapperFactory.CreateMapper(),shares,blocks,balances,
                Substitute.For<IPaymentRepository>(),new StandardClock(),new MessageBus());
            fee.Configure(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            var classify=await new BitcoinPayoutHandlerTests().MatureAuxClassifierAsync(marker.BlockHash,header);
            handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(c=>classify(c.Arg<Block[]>()));
            handler.AdjustBlockEffort(Arg.Any<double>()).Returns(c=>c.Arg<double>());
            handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(c=>
                fee.UpdateBlockRewardBalancesAsync(c.ArgAt<IDbConnection>(0),c.ArgAt<IDbTransaction>(1),pool,c.ArgAt<Block>(3),default));
            Task Cycle()=>manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
            await Cycle(); await Cycle(); await Cycle();
            async Task Held(int count)
            {
                Assert.Equal(("auxpow","pending",count,0L,0L),await db.Admin.QuerySingleAsync<(string,string,int,long,long)>(
                    @"SELECT type,status,(SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balances WHERE poolid=@id),
                      (SELECT count(*) FROM balance_changes WHERE poolid=@id) FROM blocks WHERE poolid=@id",new{id}));
            }
            await Held(4);
            // A pending classification from the old binary included the next
            // height. The bounded recalculation must be able to reduce it.
            await db.Admin.ExecuteAsync("UPDATE blocks SET effort=5,minereffort=2 WHERE poolid=@id",new{id});
            // Same sender timestamp alone is not evidence; only the recorded UUID and
            // the right pool, miner, height and role authorize this allocation.
            await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@win,2,repeat('A',64),@time);
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
                VALUES(@id,'alice','',100,1,1,@time,@win,3,5000000000)",new{id,time,win=marker.WinningAccountingId});
            await Cycle(); await Cycle();
            if(legacy) { await Held(5); continue; }
            Assert.Equal((2d,1d),await db.Admin.QuerySingleAsync<(double,double)>(
                "SELECT effort,minereffort FROM blocks WHERE poolid=@id",new{id}));
            Assert.Equal(("auxpow","confirmed"),await db.Admin.QuerySingleAsync<(string,string)>(
                "SELECT type,status FROM blocks WHERE poolid=@id",new{id}));
            foreach(var table in new[]{"balances","balance_changes"})
                Assert.Equal(prop?new[]{("alice",22.5m),("bob",22.5m),("fee",5m)}:new[]{("alice",45m),("fee",5m)},
                    (await db.Admin.QueryAsync<(string,decimal)>($"SELECT address,amount FROM {table} WHERE poolid=@id ORDER BY address",new{id})).ToArray());
            Assert.Equal(prop?new[]{"ahead","alice","next"}:new[]{"ahead","alice","alice","next"},(await db.Admin.QueryAsync<string>(
                "SELECT miner FROM shares WHERE poolid=@id ORDER BY miner",new{id})).ToArray());
            var later=time.AddMinutes(1);
            var win=Guid.NewGuid();
            var hash=new string('c',64);
            await db.Admin.ExecuteAsync(@"INSERT INTO share_accounting_groups VALUES(@win,2,repeat('A',64),@later);
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
                VALUES(@id,'alice','',101,1,1,@later,@win,3,5000000000)",new{id,win,later});
            Assert.True(await blocks.InsertAsync(db.Admin,null,new Block {PoolId=id,Miner="alice",Type="auxpow",BlockHeight=101,
                Hash=hash,Created=later,Reward=50,NetworkDifficulty=1,Status=BlockStatus.Pending,
                WinningAccountingId=win,TransactionConfirmationData="coinbase-txid"}));
            classify=await new BitcoinPayoutHandlerTests().MatureAuxClassifierAsync(hash,new string('d',160),101);
            await Cycle(); await Cycle();
            Assert.Equal(("confirmed",4d,2d),await db.Admin.QuerySingleAsync<(string,double,double)>(
                "SELECT status,effort,minereffort FROM blocks WHERE poolid=@id AND blockheight=101",new{id}));
        }
    }

    private static async Task CheckPublicBlockPagesAsync(Database db)
    {
        using var tx=db.Admin.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        var repo=new BlockRepository(AutoMapperFactory.CreateMapper());
        const string pool="block-page-fixture";
        Task Add(string status,string miner,string type,int height)=>db.Admin.ExecuteAsync(@"INSERT INTO blocks
            (poolid,blockheight,networkdifficulty,status,transactionconfirmationdata,miner,type,created)
            VALUES(@pool,@height,1,@status,'fixture',@miner,@type,now())",new{pool,height,status,miner,type},tx);
        await Add("pending","a",null,100);
        await Add("confirmed","a","beam-submission-uncertain",101);
        for(var count=0;count<=16;count++)
        {
            if(count>0) await Add("confirmed","a",null,count);
            if(count is not (0 or 1 or 15 or 16)) continue;
            foreach(var miner in new[]{null,"a"})
                foreach(var page in new[]{0,1})
                {
                    var result=await repo.PagePublicBlockHistoryAsync(db.Admin,tx,pool,miner,[BlockStatus.Confirmed],page,15,default);
                    Assert.Equal((uint)count,result.Total);
                    Assert.Equal(count==0?0u:count<=15?1u:2u,PoolApiController.BlockHistoryPageCount(result.Total,15));
                    Assert.Equal(Math.Clamp(count-page*15,0,15),result.Rows.Length);
                    Assert.All(result.Rows,row=>Assert.Equal(BlockStatus.Confirmed,row.Status));
                }
        }
        await Add("confirmed","b",null,99);
        Assert.Equal(17u,(await repo.PagePublicBlockHistoryAsync(db.Admin,tx,pool,null,[BlockStatus.Confirmed],0,15,default)).Total);
        Assert.Equal(16u,(await repo.PagePublicBlockHistoryAsync(db.Admin,tx,pool,"a",[BlockStatus.Confirmed],0,15,default)).Total);
        tx.Rollback();
    }

    private static async Task CheckLegacyNonPpsRetirementAsync(Database db,CoinTemplate template)
    {
        var config=CapacityConfig();
        var pool=new PoolConfig {Id="legacy-candidate",Enabled=true,Template=template,
            PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.PPLNS}};
        config.Pools=[pool];
        foreach(var accounted in new[]{false,true})
        {
            if(accounted) await ApproveMergedSenderAsync(db,config);
            await using var lab=new AccountingLab(db,config);
            var share=PpsShare(pool);
            share.IsBlockCandidate=!accounted;
            if(!accounted)
            {
                share.AccountingId=null; share.AccountingRole=0; share.RewardBasisSatoshis=0;
                share.OrdinaryRewardPolicy=OrdinaryRewardPolicy.Capture(pool);
                share.BlockHash=new string('a',64); share.TransactionConfirmationData="100"; share.BlockReward=1;
            }
            var table=accounted?"share_accounting_groups":"blocks";
            var file=config.ShareRecoveryFile;
            var line=Newtonsoft.Json.JsonConvert.SerializeObject(share);
            await File.WriteAllLinesAsync(file,[line]);
            lab.Recorder.RecoveryArchiveMoveCheckpoint=()=>throw new IOException("interrupted");
            await Assert.ThrowsAsync<IOException>(()=>lab.Recorder.RecoverSharesAsync(file));
            var state=new ShareRecoveryImportState(file,config.ShareRecoveryStateDirectory);
            var marker=state.TryRead();
            Assert.StartsWith(accounted?"a:":"i:",marker.Origins);
            await db.Admin.ExecuteAsync($@"ALTER TABLE {table} RENAME TO original_dest;
                CREATE TABLE {table} (LIKE original_dest INCLUDING ALL); GRANT ALL ON {table} TO {db.AppRole}");
            lab.Recorder.RecoveryArchiveMoveCheckpoint=()=>{};
            await Assert.ThrowsAsync<InvalidDataException>(()=>lab.Recorder.RecoverSharesAsync(file));
            Assert.Equal(marker,state.TryRead()); Assert.False(File.Exists(marker.ArchiveFilename));
            Assert.Equal(new[]{line},await File.ReadAllLinesAsync(file));
            await db.Admin.ExecuteAsync($"DROP TABLE {table}; ALTER TABLE original_dest RENAME TO {table}");
            Assert.True(File.Exists(await lab.Recorder.RecoverSharesAsync(file)));
            Assert.Null(state.TryRead());
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id",pool));
            Assert.Equal(accounted?2:1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",pool));
        }
    }

    private static async Task CheckLegacyPpsRebindAndRetirementAsync(Database db,ClusterConfig config,PoolConfig pool)
    {
        await using var lab=new AccountingLab(db,config);
        var s=PpsShare(pool);
        s.RecoveryOriginLedger="unverified";
        var file=config.ShareRecoveryFile;
        var line=Newtonsoft.Json.JsonConvert.SerializeObject(s);
        await File.WriteAllLinesAsync(file,[line]);
        var state=new ShareRecoveryImportState(file,config.ShareRecoveryStateDirectory);
        await Assert.ThrowsAsync<InvalidDataException>(()=>lab.Recorder.RecoverSharesAsync(file));
        var pending=state.TryRead();
        await lab.Recorder.RecoverSharesAsync(file,rebind:"inspect");
        var repo=new ShareRepository(AutoMapperFactory.CreateMapper());
        var approved=await RecoveryJournalOrigins.DestinationAsync(repo,db.Admin,null,pending.Origins,['p']);
        var token=RecoveryJournalOrigins.Hash(string.Join("\n",ShareRecoveryFatalState.ComputeRecoveryPathHash(file),
            pending.FileHash,pending.RecordCount,pending.Phase,pending.Ledger,pending.Ledger,"manifest-absent",pending.Origins,approved));
        await lab.Recorder.RecoverSharesAsync(file,rebind:token);
        Assert.Equal(approved,state.TryRead().Origins);
        var replace=$@"ALTER TABLE balances RENAME TO approved_balances; CREATE TABLE balances (LIKE approved_balances INCLUDING ALL);
            GRANT ALL ON balances TO {db.AppRole}";
        const string restore="DROP TABLE balances; ALTER TABLE approved_balances RENAME TO balances";
        await db.Admin.ExecuteAsync(replace);
        await Assert.ThrowsAsync<InvalidDataException>(()=>lab.Recorder.RecoverSharesAsync(file));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM share_recovery_imports WHERE filehash=@FileHash",pending));
        await db.Admin.ExecuteAsync(restore);
        lab.Recorder.RecoveryImportStateWriteCheckpoint=phase=>{
            if(phase==ShareRecoveryImportState.ImportPhase.Committed) db.Admin.Execute(replace);
        };
        await Assert.ThrowsAsync<InvalidDataException>(()=>lab.Recorder.RecoverSharesAsync(file));
        Assert.Equal(ShareRecoveryImportState.ImportPhase.Committed,state.TryRead().Phase);
        Assert.Equal(new[]{line},await File.ReadAllLinesAsync(file));
        Assert.False(File.Exists(pending.ArchiveFilename));
        await db.Admin.ExecuteAsync(restore);
        var checkedLock=false;
        lab.Recorder.RecoveryArchiveMoveCheckpoint=()=>{
            using var other=db.Admin.BeginTransaction();
            db.Admin.Execute("SET LOCAL lock_timeout='150ms'",transaction:other);
            Assert.Equal("55P03",Assert.Throws<PostgresException>(()=>db.Admin.Execute(
                "DELETE FROM share_recovery_imports WHERE filehash=@FileHash",new {pending.FileHash},other)).SqlState);
            other.Rollback();
            checkedLock=true;
        };
        Assert.True(File.Exists(await lab.Recorder.RecoverSharesAsync(file)));
        Assert.True(checkedLock);
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM pps_share_credits WHERE accountingid=@id",new{id=Guid.Parse(s.AccountingId)}));
    }

    private static async Task CheckRepeatedPpsRecordsAsync(Database db, PoolConfig pool)
    {
        var config=CapacityConfig();
        config.Pools=[pool];
        await ApproveMergedSenderAsync(db,config);
        foreach(var gap in new[]{0,99})
        {
            await using var lab=new AccountingLab(db,config);
            var records=Enumerable.Range(0,gap+2).Select(_=>PpsShare(pool)).ToList();
            records.Insert(gap+1,records[0]);
            var file=Path.Combine(Path.GetDirectoryName(config.ShareRecoveryFile)!,"duplicates.txt");
            await File.WriteAllLinesAsync(file,records.Select(x=>Newtonsoft.Json.JsonConvert.SerializeObject(x)));
            var retirementObserved=false;
            lab.Recorder.RecoveryArchiveMoveCheckpoint=()=>{
                var marker=new ShareRecoveryImportState(file,config.ShareRecoveryStateDirectory).TryRead();
                Assert.StartsWith("p:",marker.Origins);
                using var other=db.Admin.BeginTransaction();
                db.Admin.Execute("SET LOCAL lock_timeout='150ms'",transaction:other);
                Assert.Equal("55P03",Assert.Throws<PostgresException>(()=>db.Admin.Execute(
                    "UPDATE share_recovery_imports SET recordcount=recordcount+1 WHERE filehash=@FileHash",
                    new {marker.FileHash},other)).SqlState);
                other.Rollback();
                using var inherit=db.Admin.BeginTransaction();
                db.Admin.Execute("SET LOCAL lock_timeout='150ms'",transaction:inherit);
                Assert.Equal("55P03",Assert.Throws<PostgresException>(()=>db.Admin.Execute(
                    "CREATE TABLE retirement_child () INHERITS (shares)",transaction:inherit)).SqlState);
                inherit.Rollback();
                retirementObserved=true;
            };
            var assertLocks=lab.Recorder.RecoveryArchiveMoveCheckpoint;
            lab.Recorder.RecoveryArchiveMoveCheckpoint=()=>throw new IOException("interrupted before archive");
            await Assert.ThrowsAsync<IOException>(()=>lab.Recorder.RecoverSharesAsync(file));
            await db.Admin.ExecuteAsync($@"ALTER TABLE balances RENAME TO original_pps_balances;
                CREATE TABLE balances (LIKE original_pps_balances INCLUDING ALL); GRANT ALL ON balances TO {db.AppRole}");
            var pending=new ShareRecoveryImportState(file,config.ShareRecoveryStateDirectory).TryRead();
            await Assert.ThrowsAsync<InvalidDataException>(()=>lab.Recorder.RecoverSharesAsync(file));
            Assert.True(File.Exists(file));
            Assert.False(File.Exists(pending.ArchiveFilename));
            await db.Admin.ExecuteAsync("DROP TABLE balances; ALTER TABLE original_pps_balances RENAME TO balances");
            lab.Recorder.RecoveryArchiveMoveCheckpoint=assertLocks;
            await lab.Recorder.RecoverSharesAsync(file);
            Assert.True(retirementObserved);
            var ids=records.Select(x=>Guid.Parse(x.AccountingId)).Distinct().ToArray();
            Assert.Equal(ids.Length,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM pps_share_credits WHERE accountingid=ANY(@ids)",new{ids}));
            var conflict=records[0].SnapshotForBeamReceipt();
            conflict.Worker="different-worker";
            var fresh=PpsShare(pool);
            var contradictory=Path.Combine(Path.GetDirectoryName(file)!,"conflict.txt");
            await File.WriteAllLinesAsync(contradictory,new[]{fresh,records[0],conflict}.Select(x=>Newtonsoft.Json.JsonConvert.SerializeObject(x)));
            await Assert.ThrowsAsync<InvalidDataException>(()=>lab.Recorder.RecoverSharesAsync(contradictory));
            Assert.True(File.Exists(contradictory));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM pps_share_credits WHERE accountingid=@id",new{id=Guid.Parse(fresh.AccountingId)}));
        }
    }

    private static async Task CheckCommittedClassificationAsync(Database db, ILifetimeScope services, BlockRepository blocks,
        ShareRepository shares, BalanceRepository balances, IMessageBus bus)
    {
        const string id = "xmr-classification";
        var first = true;
        var depth=1;
        await using var server = await RpcDiagnosticTests.Server.Start(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var request = JObject.Parse(await reader.ReadToEndAsync());
            var result = new JObject { ["nettype"] = "mainnet" };
            if((string)request["method"] == "getblockheaderbyheight")
            {
                if(first)
                {
                    first = false;
                    await db.Admin.ExecuteAsync("UPDATE blocks SET miner='repaired' WHERE poolid=@id AND status='pending'", new {id});
                }
                result = JObject.FromObject(new {block_header=new {hash="proof",depth,reward=1_000_000_000_000L}});
            }
            await ctx.Response.WriteAsync(new JObject {["id"]=request["id"],["result"]=result}.ToString());
        });
        var wallet = server.Endpoint();
        wallet.Category = CryptonoteConstants.WalletDaemonCategory;
        var cfg = new PoolConfig {Id=id,Template=ModuleInitializer.CoinTemplates["monero"],Daemons=[server.Endpoint(),wallet],
            RewardRecipients=[new(){Address="fee",Percentage=98m}],PaymentProcessing=new(){PayoutScheme=PayoutScheme.SOLO}};
        var cluster = new ClusterConfig {Pools=[cfg], PaymentProcessing=new()};
        // Only one pooled connection is available. The cutoff and both sums must run on the writer.
        var factory = new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString) {
            Pooling=true,MaxPoolSize=1,MinPoolSize=0,Timeout=2,ApplicationName=id }.ConnectionString);
        var handler = new CryptonotePayoutHandler(services,factory,AutoMapperFactory.CreateMapper(),shares,blocks,balances,
            services.Resolve<IPaymentRepository>(),new StandardClock(),bus);
        await handler.ConfigureAsync(cluster,cfg,default);
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        var lease = Substitute.For<IPayoutManagerLease>();
        lease.TryBeginWalletPayoutAsync(default,Arg.Any<WalletPayoutBatch>()).Returns(true);
        var manager = new PayoutManager(services,factory,blocks,shares,balances,cluster,bus,lease,new ProcessStatus());
        var scheme = new SOLOPaymentScheme(shares,balances);
        var unlocks=0;
        var progress=0;
        using var a=bus.Listen<BlockUnlockedNotification>().Subscribe(_=>Interlocked.Increment(ref unlocks));
        using var b=bus.Listen<BlockConfirmationProgressNotification>().Subscribe(_=>Interlocked.Increment(ref progress));
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
            VALUES(@id,1,1,'confirmed','old',1,'old',now()-interval '2 hours'),(@id,2,1,'pending','first',1,'proof',now());
            INSERT INTO shares(poolid,blockheight,difficulty,networkdifficulty,miner,ipaddress,created) VALUES
            (@id,1,100,1,'repaired','',now()-interval '3 hours'),
            (@id,2,2,2,'peer','',now()-interval '1 hour')",new{id});
        Task Classify() => manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme,default);
        await Classify();
        Assert.Equal((0,0),(unlocks,progress));
        Assert.Equal("pending",await db.Admin.ExecuteScalarAsync<string>("SELECT status FROM blocks WHERE poolid=@id AND blockheight=2",new{id}));
        await Classify();
        Assert.Equal(("pending",1d,(double?)null),await db.Admin.QuerySingleAsync<(string,double,double?)>(
            "SELECT status,effort,minereffort FROM blocks WHERE poolid=@id AND blockheight=2",new{id}));
        await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,difficulty,networkdifficulty,miner,ipaddress,created)
            VALUES(@id,2,6,2,'repaired','',now()-interval '1 hour')",new{id});
        depth=1000;
        await factory.RunTx((c,tx)=>balances.AddAmountAsync(c,tx,id,"already-owed",2m,"existing balance"));
        await Classify();
        Assert.Equal(("confirmed",4d,3d),await db.Admin.QuerySingleAsync<(string,double,double)>(
            "SELECT status,effort,minereffort FROM blocks WHERE poolid=@id AND blockheight=2",new{id}));
        Assert.Equal((1,2),(unlocks,progress));
        await Classify();
        Assert.Equal(new[]{("already-owed",2m),("fee",0.98m)},
            (await balances.GetPoolBalancesOverThresholdAsync(db.Admin,id,0.01m)).OrderBy(b=>b.Address)
                .Select(b=>(b.Address,b.Amount)).ToArray());
        cfg.PaymentProcessing.MinimumPayment=1m;
        var walletBoundary=Substitute.For<IPayoutHandler>();
        await manager.PayoutPoolBalancesAsync(pool,cfg,walletBoundary,default);
        await walletBoundary.Received(1).PayoutAsync(pool,Arg.Is<Balance[]>(rows=>rows.Length==1 &&
            rows[0].Address=="already-owed" && rows[0].Amount==2m),default);
        await lease.Received(1).CompleteWalletPayoutAsync(default);
    }

    private sealed class DelayedDashboardCheckout(IConnectionFactory inner) : IConnectionFactory, ICancellableConnectionFactory
    {
        private int calls;
        public readonly TaskCompletionSource FollowUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IDbConnection> OpenConnectionAsync() => throw new InvalidOperationException("Dashboard used uncancellable checkout");
        public async Task<IDbConnection> OpenConnectionAsync(CancellationToken ct)
        {
            if(Interlocked.Increment(ref calls)==1) return await inner.OpenConnectionAsync();
            FollowUp.TrySetResult();
            await Task.Delay(Timeout.Infinite,ct);
            throw new InvalidOperationException();
        }
    }

    private static async Task CheckKnownSoloOutcomeJournalAsync(Database db,PayoutManager manager,IBlockRepository blocks,
        IShareRepository shares,IBalanceRepository balances,IPayoutHandler handler)
    {
        var cluster=CapacityConfig();
        var parent=cluster.Pools.Single();
        parent.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        parent.Id="ltc-solo";
        parent.Coin="litecoin";
        parent.Template=ModuleInitializer.CoinTemplates["litecoin"];
        var aux=new PoolConfig { Id="doge-solo", Enabled=true, Coin="dogecoin", Template=ModuleInitializer.CoinTemplates["dogecoin"],
            PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.SOLO} };
        parent.Extra=new Dictionary<string,object> { ["mergedMining"]=new Dictionary<string,object> { ["enabled"]=true, ["auxPoolId"]=aux.Id } };
        cluster.Pools=[parent,aux];
        OrdinaryRewardPolicy.Install(cluster);
        var offline=Substitute.For<IConnectionFactory>();
        offline.OpenConnectionAsync().Returns(Task.FromException<IDbConnection>(new TimeoutException("offline ledger")));
        await using var lab=new AccountingLab(db,cluster,recorderFactory:offline);
        var submitted=false;
        var outcome=await Blockchain.Bitcoin.MergedMining.MergedMiningManagerReorgTests.RecordDelayedAuxiliaryAsync(
            DateTime.UtcNow,false,()=>{submitted=true;return Task.CompletedTask;},offlineSolo:lab.Recorder);
        Assert.True(submitted);
        Assert.False(outcome.SoloMergedOutcome); // Only the private journal snapshot carries this assertion.
        Assert.Contains("SoloMergedOutcome",await File.ReadAllTextAsync(cluster.ShareRecoveryFile),StringComparison.OrdinalIgnoreCase);
        var original=await File.ReadAllBytesAsync(cluster.ShareRecoveryFile);
        var anchor=new ShareRecoveryTerminalState(cluster.ShareRecoveryFile,cluster.ShareRecoveryStateDirectory).Filename;
        var terminal=await File.ReadAllBytesAsync(anchor);
        await db.Admin.ExecuteAsync(@"INSERT INTO miningcore_route_control.routes VALUES
            ('shares'::regclass,'solo-journal-parent',@id,1,true,'SOLO','PPS')",new{id=aux.Id});
        async Task<(long,long,long)> Counts()=>await db.Admin.QuerySingleAsync<(long,long,long)>(
            "SELECT (SELECT count(*) FROM blocks),(SELECT count(*) FROM share_recovery_imports),(SELECT count(*) FROM balance_changes)");
        var counts=await Counts();
        await ImportWithRecoveryCli(db,cluster,aux,false,cluster.ShareRecoveryFile,error:null);
        Assert.Equal(counts,await Counts());
        Assert.Equal(original,await File.ReadAllBytesAsync(cluster.ShareRecoveryFile));
        Assert.Equal(terminal,await File.ReadAllBytesAsync(anchor));
        await db.Admin.ExecuteAsync("DELETE FROM miningcore_route_control.routes WHERE auxiliary=@id",new{id=aux.Id});
        parent.RewardRecipients=[new(){Address="changed",Percentage=1}];
        await ImportWithRecoveryCli(db,cluster,aux,false,cluster.ShareRecoveryFile,error:"restore the original terms");
        Assert.Equal(counts,await Counts());
        Assert.Equal(original,await File.ReadAllBytesAsync(cluster.ShareRecoveryFile));
        parent.RewardRecipients=[];
        await ImportWithRecoveryCli(db,cluster,aux,journal:cluster.ShareRecoveryFile);
        Assert.False(File.Exists(cluster.ShareRecoveryFile));
        var winner=Assert.Single((await blocks.GetPendingBlocksForPoolAsync(db.Admin,aux.Id)).Where(b=>b.Hash==outcome.BlockHash));
        winner.Status=BlockStatus.Confirmed; winner.Reward=50;
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(aux);
        Assert.True(winner.MergedSoloEntitlement);
        var staleCluster=CapacityConfig();
        var stale=staleCluster.Pools.Single();
        stale.Id=aux.Id; stale.PaymentProcessing.PayoutScheme=PayoutScheme.PPS; stale.Extra=null;
        using var services=new ContainerBuilder().Build();
        var restarted=new PayoutManager(services,db.Factory,blocks,shares,balances,staleCluster,new MessageBus(),
            Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
        await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@PoolId,@Miner,'',@height,1,1,@Created)",
            new {winner.PoolId,winner.Miner,height=checked((long)winner.BlockHeight),winner.Created});
        Assert.False(await restarted.RunBlockUpdateTransactionAsync(stale,winner,
            (_,_)=>throw new InvalidOperationException("Stale allocator reached fee or share processing")));
        await db.Factory.RunTx(async(c,t)=>Assert.Equal(0,(await shares.PruneSharesBeforeInclusiveAsync(c,t,aux.Id,
            winner.Created.AddDays(1),100,default)).PrunedRows));
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM shares WHERE poolid=@PoolId AND miner=@Miner)",winner));
        Assert.Equal("pending",await db.Admin.QuerySingleAsync<string>("SELECT status FROM blocks WHERE id=@Id",winner));
        Assert.Equal(counts.Item3,await db.Admin.QuerySingleAsync<long>("SELECT count(*) FROM balance_changes"));
        for(var pass=0;pass<2;pass++)
            await manager.RunBlockUpdateTransactionAsync(aux,winner,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,pool,winner,handler,
                new SOLOPaymentScheme(shares,balances),default));
        Assert.Equal(50m,await db.Admin.QuerySingleAsync<decimal>("SELECT amount FROM balance_changes WHERE poolid=@id AND address=@miner",new{id=aux.Id,miner=outcome.Miner}));
    }

    private static async Task ImportWithRecoveryCli(Database db, ClusterConfig cluster, PoolConfig pool,bool expectSuccess=true,
        string journal=null,string approval=null,string error="recorder's payout ledger",string malformedRecipientsFor=null)
    {
        var pg = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        var directory = Path.GetDirectoryName(cluster.ShareRecoveryFile)!;
        var file = Path.Combine(directory,"import.json");
        var cfg = new { pools=(journal==null ? new[]{pool} : cluster.Pools).Select(p=>new{
            id=p.Id,coin=p.Coin??"litecoin",address=p.Address,
            rewardRecipients=p.Id==malformedRecipientsFor?(object)"invalid":p.RewardRecipients,
            paymentProcessing=new {enabled=p.PaymentProcessing?.Enabled,payoutScheme=p.PaymentProcessing?.PayoutScheme.ToString()},
            mergedMining=p.Extra?.TryGetValue("mergedMining",out var route)==true ? route:null}), shareRecoveryFile=cluster.ShareRecoveryFile,
            shareRecoveryStateDirectory=cluster.ShareRecoveryStateDirectory, persistence=new { postgres=new {
                host=pg.Host,port=pg.Port,database=pg.Database,user=pg.Username,password=pg.Password,mergedMiningLedger=approval } } };
        var options=new FileStreamOptions { Mode=FileMode.CreateNew, Access=FileAccess.Write, Share=FileShare.None };
        if(!OperatingSystem.IsWindows()) options.UnixCreateMode=UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using(var stream=new FileStream(file,options))
                await System.Text.Json.JsonSerializer.SerializeAsync(stream,cfg,new System.Text.Json.JsonSerializerOptions
                    {DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull});
            var start=new ProcessStartInfo("dotnet") {UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in new[]{"exec","--runtimeconfig",Path.Combine(AppContext.BaseDirectory,"Miningcore.Tests.runtimeconfig.json"),
                "--depsfile",Path.Combine(AppContext.BaseDirectory,"Miningcore.Tests.deps.json"),
                Path.Combine(AppContext.BaseDirectory,"Miningcore.dll"),"-c",file,"-rs",journal??cluster.ShareRecoveryFile})
                start.ArgumentList.Add(arg);
            using var child=Process.Start(start)!;
            var stdout=child.StandardOutput.ReadToEndAsync();
            var stderr=child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1)); }
            finally { if(!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
            var output=((await stdout)+(await stderr)).Replace(pg.Password,"[redacted]");
            Assert.True((child.ExitCode==0)==expectSuccess,output);
            if(!expectSuccess && error!=null) Assert.Contains(error,output);
        }
        finally { File.Delete(file); }
    }

    private static async Task CheckRecorderContinuationAsync(Database db, ShareRecorder recorder, PayoutManager manager,
        IMiningPool mining, BlockRepository blocks, PoolConfig config, IMessageBus bus)
    {
        var data=BitcoinDirectSubmissionTestData.Create();
        var prepared=BitcoinDirectSoloIntegrationTests.CreateDirectBlock(data,"direct-bind",BitcoinDirectSubmission.Prepared,
            BlockStatus.Pending,0,0);
        await blocks.InsertAsync(db.Admin,null,prepared);
        var pending=Assert.Single(await recorder.GetDirectBlockSubmissionsForReplayAsync(prepared.PoolId,0,10,default));
        var candidate=new Miningcore.Blockchain.Share {PoolId=prepared.PoolId,BlockHash=data.BlockHash};
        await db.Admin.ExecuteAsync($@"CREATE TABLE overlay.blocks (LIKE public.blocks INCLUDING ALL);
            GRANT ALL ON overlay.blocks TO {db.AppRole}");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>recorder.GetDirectBlockSubmissionsForReplayAsync(prepared.PoolId,0,10,default));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>recorder.RecordDirectBlockSubmissionAttemptAsync(candidate,BitcoinDirectSubmissionOutcome.Ambiguous,DateTime.UtcNow));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>recorder.QuarantineDirectBlockSubmissionAsync(prepared.PoolId,pending.Id,default));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>manager.LoadBlocksForClassificationAsync(mining,default));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT directsubmissionattempts FROM public.blocks WHERE id=@Id",pending));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM overlay.blocks"));
        await db.Admin.ExecuteAsync("DROP TABLE overlay.blocks");
        async Task SetProofHash(string hash)
        {
            await using var tx=await db.Admin.BeginTransactionAsync();
            await db.Admin.ExecuteAsync("SET LOCAL miningcore.direct_settlement_update='on'; UPDATE public.blocks SET hash=@hash WHERE id=@Id",
                new {pending.Id,hash},tx);
            await tx.CommitAsync();
        }
        await SetProofHash(new string('f',64));
        var malformed=Assert.Single(await recorder.GetDirectBlockSubmissionsForReplayAsync(prepared.PoolId,0,10,default));
        Assert.Throws<InvalidDataException>(()=>BitcoinDirectSubmission.ValidatePersistedBlock(malformed));
        await SetProofHash(data.BlockHash);
        // A stale quarantine decision must not retire a now-valid prepared payload.
        Assert.Equal(BitcoinDirectSubmission.Prepared,
            (await recorder.QuarantineDirectBlockSubmissionAsync(prepared.PoolId,malformed.Id, default)).DirectSubmissionState);
        Assert.Equal(pending.Id, Assert.Single(await recorder.GetDirectBlockSubmissionsForReplayAsync(prepared.PoolId,0,10,default)).Id);
        Assert.Equal(1,(await recorder.RecordDirectBlockSubmissionAttemptAsync(candidate,BitcoinDirectSubmissionOutcome.Ambiguous,DateTime.UtcNow)).DirectSubmissionAttempts);

        var eth=new PoolConfig {Id="eth-classify",Template=ModuleInitializer.CoinTemplates["ethereum"],
            PaymentProcessing=new(){PayoutScheme=PayoutScheme.SOLO}};
        var live=Substitute.For<IMiningPool>(); live.Config.Returns(eth);
        var classifier=Substitute.For<IPayoutHandler>();
        await db.Admin.ExecuteAsync(@"INSERT INTO public.blocks(poolid,blockheight,networkdifficulty,status,miner,reward,transactionconfirmationdata,created)
            VALUES(@Id,222,1,'pending','first-finder',5,'proof',now())",eth);
        var notices=0;
        using var unlocked=bus.Listen<BlockUnlockedNotification>().Subscribe(_=>Interlocked.Increment(ref notices));
        using var progress=bus.Listen<BlockConfirmationProgressNotification>().Subscribe(_=>Interlocked.Increment(ref notices));
        await db.Admin.ExecuteAsync($@"CREATE TABLE overlay.blocks AS SELECT * FROM public.blocks WHERE poolid=@Id;
            UPDATE overlay.blocks SET miner='other-finder',blockheight=224;
            GRANT SELECT ON overlay.blocks TO {db.AppRole}",eth);
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>manager.UpdatePoolBalancesAsync(live,eth,classifier,Substitute.For<IPayoutScheme>(),default));
        Assert.Empty(classifier.ReceivedCalls());
        Assert.Equal(("first-finder","other-finder"),await db.Admin.QuerySingleAsync<(string,string)>(@"
            SELECT a.miner,b.miner FROM public.blocks a JOIN overlay.blocks b USING(id) WHERE a.poolid=@Id",eth));
        await db.Admin.ExecuteAsync("DROP TABLE overlay.blocks");
        classifier.ClassifyBlocksAsync(live,Arg.Any<Block[]>(),Arg.Any<CancellationToken>()).Returns(async call=>{
            var found=Assert.Single(call.Arg<Block[]>());
            await db.Admin.ExecuteAsync("UPDATE public.blocks SET miner='replacement',blockheight=223 WHERE id=@Id",found);
            found.Status=BlockStatus.Confirmed;
            found.NotifyBlockUnlockedOnUpdate=found.NotifyBlockConfirmationProgressOnUpdate=true;
            return new[]{found};
        });
        await manager.UpdatePoolBalancesAsync(live,eth,classifier,Substitute.For<IPayoutScheme>(),default);
        Assert.Equal(("pending","replacement",0L),await db.Admin.QuerySingleAsync<(string,string,long)>(
            "SELECT status,miner,(SELECT count(*) FROM balances WHERE poolid=@Id) FROM blocks WHERE poolid=@Id",eth));
        Assert.Equal(0,notices);

        await db.Admin.ExecuteAsync($@"INSERT INTO shares(poolid,blockheight,difficulty,networkdifficulty,miner,ipaddress,created)
            VALUES('pps',1,1,1,'old-evidence','',now()-interval '60 days');
            CREATE TABLE overlay.share_accounting_prune_state AS SELECT * FROM public.share_accounting_prune_state;
            GRANT ALL ON overlay.share_accounting_prune_state TO {db.AppRole}");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>manager.ProcessPoolsAsync(default));
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE miner='old-evidence'"));
        await db.Admin.ExecuteAsync("DROP TABLE overlay.share_accounting_prune_state");
        await db.Admin.ExecuteAsync($@"CREATE TABLE overlay.shares AS SELECT * FROM public.shares WHERE miner='old-evidence';
            GRANT ALL ON overlay.shares TO {db.AppRole};
            UPDATE public.share_accounting_prune_state SET cursorcreated=now(),cursoraccountingid=gen_random_uuid()");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>manager.ProcessPoolsAsync(default));
        Assert.Equal((1L,1L,true),await db.Admin.QuerySingleAsync<(long,long,bool)>(@"SELECT
            (SELECT count(*) FROM public.shares WHERE miner='old-evidence'),(SELECT count(*) FROM overlay.shares),
            cursoraccountingid IS NOT NULL FROM public.share_accounting_prune_state"));
        await db.Admin.ExecuteAsync("DROP TABLE overlay.shares");
        await db.Admin.ExecuteAsync($"ALTER TABLE public.blocks RENAME TO original_blocks; CREATE TABLE public.blocks (LIKE public.original_blocks INCLUDING ALL); GRANT SELECT ON public.blocks TO {db.AppRole}");
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>manager.MaintainShareAccountingRetentionAsync(default));
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE miner='old-evidence'"));
        await db.Admin.ExecuteAsync("DROP TABLE public.blocks; ALTER TABLE public.original_blocks RENAME TO blocks");
        await manager.MaintainShareAccountingRetentionAsync(default);
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE miner='old-evidence'"));

        // Sequence advancement survives rollback: only the first attempt changes xmin.
        await db.Admin.ExecuteAsync($@"CREATE SEQUENCE test_retry_once;
            CREATE FUNCTION test_retry_grant() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
            BEGIN IF nextval('public.test_retry_once')=1 THEN GRANT USAGE ON SCHEMA public TO {db.AppRole}; END IF; RETURN NEW; END $$;
            CREATE TRIGGER retry_grant AFTER INSERT ON shares FOR EACH ROW EXECUTE FUNCTION test_retry_grant()");
        await recorder.PersistSharesCoreAsync([new Miningcore.Blockchain.Share {PoolId=config.Id,Miner="retry",Difficulty=1,
            NetworkDifficulty=1,Created=DateTime.UtcNow,IpAddress=""}]);
        Assert.Equal((2L,1L),await db.Admin.QuerySingleAsync<(long,long)>(
            "SELECT last_value,(SELECT count(*) FROM shares WHERE miner='retry') FROM test_retry_once"));
        await db.Admin.ExecuteAsync("DROP TRIGGER retry_grant ON shares; DROP FUNCTION test_retry_grant(); DROP SEQUENCE test_retry_once");
    }

    private static async Task CheckDashboardSnapshotAndCancellationAsync(Database db, PoolApiController dashboard, string poolId)
    {
        async Task WaitForLock(string kind) => await Until(() => db.Admin.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (SELECT FROM pg_stat_activity WHERE usename=@role AND wait_event_type='Lock' AND wait_event=@kind)",
            new {role=db.AppRole,kind}), 10);

        // Pause inside the aggregate's statement snapshot, not before the HTTP request.
        Assert.Empty((await dashboard.PagePoolPaymentsV2Async(poolId,int.MaxValue,100)).Result);
        foreach(var call in new Func<Task>[] {
            ()=>dashboard.PagePoolPaymentsV2Async(poolId,0,101), ()=>dashboard.PageMinerPaymentsAsync(poolId,"alice",0,101),
            ()=>dashboard.PageMinerEarningsByDayV2Async(poolId,"alice",-1,100), ()=>dashboard.PageMinerBalanceChangesV2Async(poolId,"alice",0,101)})
            Assert.Equal(400,(await Assert.ThrowsAsync<Miningcore.Api.ApiException>(call)).ResponseStatusCode);
        Assert.Equal(0u,(await dashboard.PagePoolPaymentsV2Async(poolId,0)).PageCount);
        Assert.Empty((await dashboard.PageMinerEarningsByDayV2Async(poolId,"alice",0)).Result);
        // The separate payment transaction commits before the dashboard can read on.
        await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,created,ipaddress)
            VALUES(@poolId,123,'alice',1,1,now(),'');
            CREATE FUNCTION public.test_dashboard_gate() RETURNS boolean VOLATILE LANGUAGE plpgsql
            AS $$ BEGIN PERFORM pg_advisory_xact_lock_shared(49201); RETURN true; END $$;
            ALTER TABLE shares ENABLE ROW LEVEL SECURITY;
            CREATE POLICY dashboard_fixture ON shares FOR SELECT USING (public.test_dashboard_gate());
            SELECT pg_advisory_lock(49201)",new {poolId});
        var read=dashboard.GetMinerInfoAsync(poolId,"alice");
        try
        {
            await WaitForLock("advisory");
            await db.Admin.ExecuteAsync(@"UPDATE balances SET amount=0 WHERE poolid=@poolId AND address='alice';
                INSERT INTO payments(poolid,coin,address,amount,transactionconfirmationdata,created)
                VALUES(@poolId,'BTC','alice',4,'fixture',now())",new {poolId});
        }
        finally { await db.Admin.ExecuteAsync("SELECT pg_advisory_unlock(49201)"); }
        var before=await read.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4m,before.PendingBalance);
        Assert.Equal(0m,before.TotalPaid);
        Assert.Null(before.LastPayment);
        await db.Admin.ExecuteAsync("ALTER TABLE shares DISABLE ROW LEVEL SECURITY; DROP POLICY dashboard_fixture ON shares; DROP FUNCTION public.test_dashboard_gate()");
        var after=await dashboard.GetMinerInfoAsync(poolId,"alice");
        Assert.Equal(0m,after.PendingBalance);
        Assert.Equal(4m,after.TotalPaid);
        Assert.NotNull(after.LastPayment);
        var candidate=await db.Admin.ExecuteScalarAsync<long>(@"INSERT INTO blocks
            (poolid,blockheight,networkdifficulty,status,type,miner,transactionconfirmationdata,created)
            VALUES(@poolId,456,1,'pending','beam-submission-uncertain','alice','456',now()) RETURNING id",new {poolId});
        foreach(var visible in new[]{false,true})
        {
            if(visible) await db.Admin.ExecuteAsync("UPDATE blocks SET type=NULL WHERE id=@candidate",new {candidate});
            var info=await dashboard.GetMinerInfoAsync(poolId,"alice");
            var page=await dashboard.PageMinerBlocksAsync(poolId,"alice",0,state:[BlockStatus.Pending]);
            Assert.Equal(visible ? 1u : 0u,info.TotalPendingBlocks);
            Assert.Equal((int)info.TotalPendingBlocks,page.Length);
        }
        await db.Admin.ExecuteAsync("DELETE FROM blocks WHERE id=@candidate",new {candidate});

        for(var count=1;count<=16;count++)
        {
            if(count>1) await db.Admin.ExecuteAsync(@"INSERT INTO payments(poolid,coin,address,amount,transactionconfirmationdata,created)
                VALUES(@poolId,'BTC','alice',1,'page-fixture',now()-@days*interval '1 day')",new {poolId,days=count});
            if(count is not (1 or 15 or 16)) continue;
            foreach(var page in new[]{0,1,2})
            {
                var payments=await dashboard.PagePoolPaymentsV2Async(poolId,page);
                var days=await dashboard.PageMinerEarningsByDayV2Async(poolId,"alice",page);
                Assert.Equal(((uint)count,(uint)((count+14)/15),Math.Clamp(count-page*15,0,15)),
                    (payments.ItemCount,payments.PageCount,payments.Result.Length));
                Assert.Equal((payments.ItemCount,payments.PageCount,payments.Result.Length),
                    (days.ItemCount,days.PageCount,days.Result.Length));
            }
        }
        await using(var pending=await db.Admin.BeginTransactionAsync())
        {
            await db.Admin.ExecuteAsync(@"INSERT INTO payments(poolid,coin,address,amount,transactionconfirmationdata,created)
                VALUES(@poolId,'BTC','alice',1,'concurrent-page',now()-interval '30 days')",new {poolId},pending);
            var payments=dashboard.PagePoolPaymentsV2Async(poolId,0,32);
            var days=dashboard.PageMinerEarningsByDayV2Async(poolId,"alice",0,32);
            await pending.CommitAsync();
            var p=await payments; var d=await days;
            Assert.InRange(p.ItemCount,16u,17u); Assert.Equal(p.ItemCount,(uint)p.Result.Length);
            Assert.InRange(d.ItemCount,16u,17u); Assert.Equal(d.ItemCount,(uint)d.Result.Length);
        }

        using var cancel=new CancellationTokenSource();
        dashboard.HttpContext.RequestAborted=cancel.Token;
        await using var locker=await db.Admin.BeginTransactionAsync();
        try
        {
            await db.Admin.ExecuteAsync("LOCK TABLE payments IN ACCESS EXCLUSIVE MODE",transaction:locker);
            var history=dashboard.PageMinerPaymentsV2Async(poolId,"alice",0);
            // Observe the blocked backend from outside the lock holder's transaction.
            await Until(()=>db.Operator.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM pg_locks
                WHERE relation='public.payments'::regclass AND NOT granted)"),10);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>history.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(await db.Operator.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM pg_locks
                WHERE relation='public.payments'::regclass AND NOT granted)"));
        }
        finally { await locker.RollbackAsync(); dashboard.HttpContext.RequestAborted=default; }
    }
}
