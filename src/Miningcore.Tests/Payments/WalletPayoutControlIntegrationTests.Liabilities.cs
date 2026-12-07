using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Dapper;
using Miningcore.Api.Controllers;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Pearl;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Tests.Blockchain.Pearl;
using Miningcore.Time;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    private static async Task CheckLiabilityLedgerAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var factory=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString){SearchPath="overlay,public"}.ConnectionString,false,true);
        await using var lease=new PostgresPayoutManagerLease(factory);
        await db.Admin.ExecuteAsync("ALTER TABLE public.balances ENABLE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidDataException>(()=>lease.TryAcquireAsync(default));
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>("SELECT owner_id IS NULL FROM payout_manager_ownership"));
        await db.Admin.ExecuteAsync("ALTER TABLE public.balances DISABLE ROW LEVEL SECURITY");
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
        Assert.Contains("accounting tables do not match",(await Assert.ThrowsAsync<InvalidDataException>(Confirm)).Message);
        Assert.Contains("accounting tables do not match",(await Assert.ThrowsAsync<InvalidDataException>(Record)).Message);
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

        await using var pearl=await PearlPayoutIntegrationTests.Lab.Create(true);
        var oyster=await pearl.Handler(factory);
        var recipients=await pearl.Seed();
        await db.Admin.ExecuteAsync(@"INSERT INTO pearl_payout_holds VALUES('pearl',@id,repeat('a',64));
            CREATE TABLE overlay.pearl_payout_holds (LIKE public.pearl_payout_holds INCLUDING ALL)",new{id});
        await Assert.ThrowsAsync<InvalidDataException>(()=>oyster.PayoutAsync(null,recipients,default));
        Assert.Equal(0,pearl.Server.Sends);
        await db.Admin.ExecuteAsync($@"DROP TABLE overlay.pearl_payout_holds;
            CREATE TABLE overlay.pearl_payout_intents (LIKE public.pearl_payout_intents INCLUDING ALL);
            INSERT INTO overlay.pearl_payout_intents VALUES('pearl',repeat('x',64),'[]',NULL,now());
            GRANT ALL ON overlay.pearl_payout_intents TO {db.AppRole}");
        await Assert.ThrowsAsync<InvalidDataException>(()=>oyster.PendingRecipientsAsync(default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>oyster.PayoutAsync(null,recipients,default));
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
}
