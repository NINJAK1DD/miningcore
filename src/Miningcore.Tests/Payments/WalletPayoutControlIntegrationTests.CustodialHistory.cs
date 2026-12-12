using System;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Dapper;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Extensions;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    private static async Task CheckSoloCleanupOverlapAsync()
    {
        await using var db=await Database.Create();
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        var pool=Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        var handler=Substitute.For<IPayoutHandler>();
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(async call=>{
            await balances.AddAmountAsync(call.Arg<IDbConnection>(),call.Arg<IDbTransaction>(),cfg.Id,"fee",5,"fee");
            return 45m;
        });
        var time=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        foreach(var scenario in new[]{"normal","inverted","inflight","other","future","paid"})
        foreach(var coin in new[]{"litecoin","bitcoin","bitcoin-cash"})
        {
            if(scenario=="paid" && coin!="litecoin") continue;
            var id=cfg.Id=$"solo-clean-{coin}-{scenario}";
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            var independent=scenario is "other" or "future";
            var end=time.AddMilliseconds(scenario=="normal" ? -300 : 300);
            var winner=new Block {PoolId=id,BlockHeight=102,Created=time,Status=BlockStatus.Pending,NetworkDifficulty=1,
                Reward=50,Miner="alice",TransactionConfirmationData="winner"};
            var arriving=new Block {PoolId=scenario=="other"?id+"-other":id,BlockHeight=scenario is "future" or "paid"?103UL:101UL,
                Created=end,Status=scenario=="paid"?BlockStatus.Confirmed:BlockStatus.Pending,NetworkDifficulty=1,
                Reward=50,Miner=scenario=="normal"?"alice":"dan",TransactionConfirmationData="arrival"};
            Assert.True(await blocks.InsertAsync(db.Admin,null,winner));
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'alice','',100,1,1,@time-interval '3 seconds'),(@id,'alice','',101,2,1,@time-interval '2 seconds'),
                      (@id,'dan','',101,3,1,@time-interval '1 second')",new{id,time});
            using var outstanding=scenario=="inflight" ? db.Admin.BeginTransaction() : null;
            async Task Attempt(bool first)
            {
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                using var reader=await db.AdminFactory.OpenConnectionAsync();
                var row=(await blocks.GetPendingBlocksForPoolAsync(reader,id)).Single(b=>b.BlockHeight==102);
                row.Status=BlockStatus.Confirmed;
                await manager.RunBlockUpdateTransactionAsync(cfg,row,async (c,t)=>{
                    var result=await manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,new SOLOPaymentScheme(shares,balances),default);
                    if(first)
                    {
                        Assert.Equal(0,await c.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND miner='alice'",new{id},t));
                        Assert.True(await blocks.InsertAsync(db.Admin,outstanding,arriving));
                    }
                    return result;
                });
            }
            await Attempt(true);
            outstanding?.Commit();
            if(!independent)
            {
                Assert.Equal(("pending",3L,0L,0L),await db.Admin.QuerySingleAsync<(string,long,long,long)>(@"SELECT status,
                    (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balances WHERE poolid=@id),
                    (SELECT count(*) FROM balance_changes WHERE poolid=@id) FROM blocks WHERE poolid=@id AND blockheight=102",new{id}));
                await Attempt(false);
                if(scenario=="paid")
                {
                    Assert.Equal("quarantined",await db.Admin.QuerySingleAsync<string>(
                        "SELECT status FROM blocks WHERE poolid=@id AND blockheight=102",new{id}));
                    Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@id",new{id}));
                    continue;
                }
                Assert.Equal((6d,3d),await shares.GetRoundEffortAsync(db.Admin,null,id,arriving.Miner,time.AddMinutes(-1),end,default,101,99));
            }
            Assert.Equal(new[]{("alice",45m),("fee",5m)},await db.Admin.QueryAsync<(string,decimal)>(
                "SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
            Assert.Equal("confirmed",await db.Admin.QuerySingleAsync<string>(
                "SELECT status FROM blocks WHERE poolid=@id AND blockheight=102",new{id}));
        }
    }

    private static async Task CheckHistoricalCustodialPolicyAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var shares=new ShareRepository(mapper);
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        var pool=Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        foreach(var coin in new[]{"litecoin","dogecoin"})
        foreach(var policy in new[]{"ordinary","solo","null","false","missing"})
        {
            var id=cfg.Id=$"custodial-{coin}-{policy}";
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            var independent=policy=="solo";
            var handler=Substitute.For<IPayoutHandler>();
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(30m);
            var paidType=policy=="ordinary"?null:coin=="litecoin"?"merged-parent":"auxpow";
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,type,hash,miner,networkdifficulty,transactionconfirmationdata,mergedsoloentitlement)
                VALUES(@id,102,now(),'confirmed',@paidType,repeat('a',64),'dan',1,'paid',@flag);
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'dan',30,now(),now());
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                    VALUES(@id,'alice','',101,1,1,now()-interval '2 minutes')",
                new{id,paidType,flag=policy=="false"?false:independent?true:(bool?)null});
            if(policy=="missing") await db.Admin.ExecuteAsync("ALTER TABLE blocks DROP COLUMN mergedsoloentitlement");
            Assert.True(await blocks.InsertAsync(db.Admin,null,new Block {PoolId=id,BlockHeight=101,Created=DateTime.UtcNow.AddMinutes(-1),
                Miner="alice",Reward=30,NetworkDifficulty=1,Status=BlockStatus.Pending,TransactionConfirmationData="original-proof"}));
            Assert.Equal(!independent,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            for(var pass=0;pass<2;pass++)
            {
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                if(pass==0)
                {
                    var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                    row.Status=BlockStatus.Confirmed;
                    await manager.RunBlockUpdateTransactionAsync(cfg,row,(c,t)=>manager.ApplyConfirmedBlockAsync(
                        c,t,pool,row,handler,new SOLOPaymentScheme(shares,balances),default));
                }
                else await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            }
            await handler.ReceivedWithAnyArgs(independent?1:0).PayoutAsync(default,default,default);
            await handler.ReceivedWithAnyArgs(independent?1:0).UpdateBlockRewardBalancesAsync(default,default,default,default,default);
            var stored=await db.Admin.QuerySingleAsync<(string Status,string Evidence)>(
                "SELECT status,transactionconfirmationdata FROM blocks WHERE poolid=@id AND blockheight=101",new{id});
            Assert.Equal(independent?"confirmed":"quarantined",stored.Status);
            Assert.Contains("original-proof",stored.Evidence);
            Assert.Equal(!independent,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            Assert.Equal(independent?30m:0m,await balances.GetBalanceAsync(db.Admin,id,"alice"));
            Assert.Equal(30m,await balances.GetBalanceAsync(db.Admin,id,"dan"));
            Assert.Equal((independent?0L:1L,independent?1L:0L,0L,independent?1L:0L),
                await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
                    (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id),
                    (SELECT count(*) FROM payments WHERE poolid=@id),(SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id)",new{id}));
            if(policy=="missing") await db.Admin.ExecuteAsync("ALTER TABLE blocks ADD COLUMN mergedsoloentitlement boolean");
        }
    }

    private async Task CheckAdmissionContentionAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        await using var owner=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        const string id="bounded-admission";
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,type,hash,networkdifficulty,transactionconfirmationdata,mergedsoloentitlement)
            SELECT @id,i,now(),'confirmed','merged-parent',lpad(to_hex(i),64,'0'),1,'solo',true FROM generate_series(1,100000)i;
            INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata)
            VALUES(@id,100001,now()-interval '1 minute','pending',1,'older');
            ANALYZE blocks",new{id});
        var batch=new WalletPayoutBatch(id,new string('d',64)) {CheckMergedOutcomes=true,WalletScope=WalletLedger.Scope.MergedWallet};
        using var recorder=await db.AdminFactory.OpenConnectionAsync();
        using var observer=await db.AdminFactory.OpenConnectionAsync();
        using(var blocker=db.Admin.BeginTransaction())
        {
            await db.Admin.ExecuteAsync("LOCK TABLE miningcore_payout_control.state IN ACCESS EXCLUSIVE MODE",transaction:blocker);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var admission=owner.TryBeginWalletPayoutAsync(default,batch);
            while(!await observer.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database()
                AND usename=@role AND wait_event_type='Lock' AND position('begin_batch' in query)>0)",new{role=db.AppRole}))
                await Task.Delay(10,deadline.Token);
            var timer=Stopwatch.StartNew();
            var insert=new BlockRepository(AutoMapperFactory.CreateMapper()).InsertAsync(recorder,null,new Block {
                PoolId=id,BlockHeight=100002,Created=DateTime.UtcNow,Miner="finder",Status=BlockStatus.Pending,
                NetworkDifficulty=1,TransactionConfirmationData="concurrent"},deadline.Token);
            Assert.False(await admission.WaitAsync(deadline.Token));
            Assert.True(await insert);
            output.WriteLine($"Recorder latency during stalled batch admission: {timer.ElapsedMilliseconds} ms");
            blocker.Rollback();
        }
        Assert.True(owner.CanReleaseOwnership);
        Assert.Equal(0,(await db.State()).OutstandingBatches);
        Assert.True(await owner.TryBeginWalletPayoutAsync(default,batch));
        await owner.CompleteWalletPayoutAsync(default);
    }
}
