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
using Miningcore.Tests.Persistence.Postgres;
using Miningcore.Extensions;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    [WalletControlFact]
    public async Task SoloCleanup_ProductionEffortMatchesRetentionWindow()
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
        foreach(var scenario in new[]{"normal","inverted","inflight","other","future","paid","raise","lower"})
        foreach(var coin in new[]{"litecoin","bitcoin","bitcoin-cash"})
        {
            var adjusted=scenario is "raise" or "lower";
            if(adjusted && coin!="litecoin") continue;
            if(scenario=="paid" && coin!="litecoin") continue;
            var id=cfg.Id=$"solo-clean-{coin}-{scenario}";
            cfg.Template=ModuleInitializer.CoinTemplates[adjusted?"ethereum":coin];
            var independent=scenario is "other" or "future" or "lower";
            var end=time.AddMilliseconds(scenario=="normal" ? -300 : 300);
            var winner=new Block {PoolId=id,BlockHeight=scenario=="raise"?100UL:102UL,Created=time,Status=BlockStatus.Pending,NetworkDifficulty=1,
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
                var row=(await blocks.GetPendingBlocksForPoolAsync(reader,id)).Single(b=>b.BlockHeight==winner.BlockHeight);
                if(adjusted) row.BlockHeight=scenario=="raise"?102UL:100UL;
                row.Status=BlockStatus.Confirmed;
                await manager.RunBlockUpdateTransactionAsync(cfg,row,async (c,t)=>{
                    var result=await manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,new SOLOPaymentScheme(shares,balances),default);
                    if(first)
                    {
                        Assert.Equal(scenario=="lower"?1:0,await c.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND miner='alice'",new{id},t));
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
                    (SELECT count(*) FROM balance_changes WHERE poolid=@id) FROM blocks WHERE poolid=@id AND blockheight=@height",new{id,height=(long)winner.BlockHeight}));
                await Attempt(false);
                if(scenario=="paid")
                {
                    Assert.Equal("quarantined",await db.Admin.QuerySingleAsync<string>(
                        "SELECT status FROM blocks WHERE poolid=@id AND blockheight=102",new{id}));
                    Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@id",new{id}));
                    continue;
                }
                Assert.Equal((6d,3d),await shares.GetRoundEffortAsync(db.Admin,null,id,arriving.Miner,time.AddMinutes(-1),end,default,101,99));
                if(scenario is "normal" or "inverted")
                {
                    await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata)
                        VALUES(@id,99,@time-interval '1 minute','confirmed','dan',1,'prior');
                        INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                        VALUES(@id,@miner,'',103,100,1,@time-interval '1 second');
                        UPDATE blocks SET effort=@stale,minereffort=@stale WHERE poolid=@id AND blockheight=101",
                        new{id,time,arriving.Miner,stale=scenario=="normal"?(double?)null:99d});
                    handler.AdjustBlockEffort(Arg.Any<double>()).Returns(c=>c.Arg<double>());
                    handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(c=>Task.FromResult(c.Arg<Block[]>()));
                    await using var lease=new PostgresPayoutManagerLease(db.Factory);
                    Assert.True(await lease.TryAcquireAsync(default));
                    var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                    await manager.UpdatePoolBalancesAsync(pool,cfg,handler,new SOLOPaymentScheme(shares,balances),default);
                    Assert.Equal((6d,3d),await db.Admin.QuerySingleAsync<(double,double)>(
                        "SELECT effort,minereffort FROM blocks WHERE poolid=@id AND blockheight=101",new{id}));
                }
            }
            Assert.Equal(new[]{("alice",45m),("fee",5m)},await db.Admin.QueryAsync<(string,decimal)>(
                "SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
            Assert.Equal("confirmed",await db.Admin.QuerySingleAsync<string>(
                "SELECT status FROM blocks WHERE poolid=@id AND blockheight=@height",new{id,height=scenario=="lower"?100:102}));
            if(adjusted)
                Assert.Equal(scenario=="raise"?3:2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_PendingTransitionSurvivesRestart()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        foreach(var original in new[]{PayoutScheme.PROP,PayoutScheme.PPLNS,PayoutScheme.PPLNSBF,PayoutScheme.SOLO,PayoutScheme.PPS,(PayoutScheme?)null})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id="transition-"+(original?.ToString()??"legacy");
            cfg.Template=ModuleInitializer.CoinTemplates["litecoin"];
            cfg.PaymentProcessing.PayoutScheme=original??PayoutScheme.SOLO;
            var stamp=original.HasValue?OrdinaryRewardPolicy.Capture(cfg):null;
            var share=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=100,Created=DateTime.UtcNow,IsBlockCandidate=true,
                Miner="dan",BlockReward=30,NetworkDifficulty=1,TransactionConfirmationData="proof",OrdinaryRewardPolicy=stamp};
            var candidate=Miningcore.Blockchain.Bitcoin.BitcoinJobManager.CreateCandidateWithoutAccounting(share);
            var received=ProtoBuf.Serializer.DeepClone(candidate.CreateRelaySnapshot("sender"));
            received.BlockReward=(decimal)received.BlockRewardDouble;
            var replay=Newtonsoft.Json.JsonConvert.DeserializeObject<Miningcore.Blockchain.Share>(
                Newtonsoft.Json.JsonConvert.SerializeObject(received));
            var block=mapper.Map<Block>(replay);
            Assert.Equal(stamp,block.OrdinaryRewardPolicy);
            block.Status=BlockStatus.Pending;
            Assert.True(await blocks.InsertAsync(db.Admin,null,block));
            await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES(@id,'alice','',100,1,1,now()-interval '2 minutes'),(@id,'dan','',100,1,1,now()-interval '1 minute');
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'dan',10,now(),now())",new{id});
            if(original.HasValue)
            {
                Assert.NotNull(stamp);
                await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,stamp,default);
                if(original==PayoutScheme.PPLNSBF)
                {
                    cfg.PaymentProcessing.PayoutSchemeConfig=Newtonsoft.Json.Linq.JObject.Parse("{'blockFinderPercentage':20}");
                    await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,OrdinaryRewardPolicy.Capture(cfg),default));
                    cfg.PaymentProcessing.PayoutSchemeConfig=null;
                }
            }
            cfg.PaymentProcessing.PayoutScheme=original==PayoutScheme.SOLO?PayoutScheme.PROP:PayoutScheme.SOLO;
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            for(var restart=0;restart<2;restart++)
            {
                cfg.OrdinaryRewardPolicy=OrdinaryRewardPolicy.Capture(cfg);
                await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,cfg.OrdinaryRewardPolicy,default));
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                Assert.Equal(stamp,row.OrdinaryRewardPolicy);
                row.Status=BlockStatus.Confirmed;
                await manager.RunBlockUpdateTransactionAsync(cfg,row,(_,_)=>throw new InvalidOperationException("allocation admitted"));
                await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            }
            await handler.ReceivedWithAnyArgs(0).PayoutAsync(default,default,default);
            Assert.Equal(("pending","proof",stamp,30m,"dan"),await db.Admin.QuerySingleAsync<(string,string,string,decimal,string)>(
                "SELECT status,transactionconfirmationdata,ordinaryrewardpolicy,reward,miner FROM blocks WHERE poolid=@id",new{id}));
            Assert.Equal((2L,0L,0L,0L),await db.Admin.QuerySingleAsync<(long,long,long,long)>(@"SELECT
                (SELECT count(*) FROM shares WHERE poolid=@id),(SELECT count(*) FROM balance_changes WHERE poolid=@id),
                (SELECT count(*) FROM payments WHERE poolid=@id),(SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id)",new{id}));
            Assert.Equal(("dan",10m),await db.Admin.QuerySingleAsync<(string,decimal)>("SELECT address,amount FROM balances WHERE poolid=@id",new{id}));
            if(original==PayoutScheme.PROP)
            {
                cfg.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
                cfg.OrdinaryRewardPolicy=OrdinaryRewardPolicy.Capture(cfg);
                await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,cfg.OrdinaryRewardPolicy,default);
                await using var lease=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await lease.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
                handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(30m);
                handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
                var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                row.Status=BlockStatus.Confirmed;
                var scheme=new PROPPaymentScheme(db.Factory,shares,blocks,balances);
                // An older journal can arrive after preflight, even during
                // settlement. A higher, later row is outside the normal window.
                Assert.True(await manager.RunBlockUpdateTransactionAsync(cfg,row,async (c,t)=>{
                    var allocated=await manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,scheme,default);
                    Assert.True(await blocks.InsertAsync(db.Admin,null,new Block {PoolId=id,BlockHeight=110,Created=row.Created.AddMinutes(1),
                        Status=BlockStatus.Pending,NetworkDifficulty=1,Reward=20,Miner="late",TransactionConfirmationData="late"}));
                    return allocated;
                }));
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));
                Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new{id}));
                // Simulate independent reconciliation of the late test record.
                await db.Admin.ExecuteAsync("UPDATE blocks SET status='orphaned',reward=0 WHERE poolid=@id AND blockheight=110",new{id});
                for(var pass=0;pass<2;pass++)
                    await manager.RunBlockUpdateTransactionAsync(cfg,row,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,pool,row,handler,scheme,default));
                Assert.Equal(new[]{("alice",15m),("dan",15m)},await db.Admin.QueryAsync<(string,decimal)>(
                    "SELECT address,amount FROM balance_changes WHERE poolid=@id ORDER BY address",new{id}));
                Assert.Equal(("confirmed",stamp),await db.Admin.QuerySingleAsync<(string,string)>(
                    "SELECT status,ordinaryrewardpolicy FROM blocks WHERE poolid=@id AND blockheight=100",new{id}));
            }
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RetryCannotStrandEarlierWinner()
    {
        await using var db=await Database.Create();
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        foreach(var coin in new[]{"litecoin","dogecoin"})
        foreach(var scheme in new[]{PayoutScheme.SOLO,PayoutScheme.PPS})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id=coin+"-retry-"+scheme;
            cfg.PaymentProcessing.PayoutScheme=scheme;
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            cfg.OrdinaryRewardPolicy=OrdinaryRewardPolicy.Capture(cfg);
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            var calls=new System.Collections.Generic.List<ulong>();
            handler.ClassifyBlocksAsync(pool,Arg.Any<Block[]>(),default).Returns(c=>{
                var rows=c.Arg<Block[]>();
                foreach(var row in rows) row.Status=BlockStatus.Confirmed;
                return Task.FromResult(rows.OrderByDescending(x=>x.BlockHeight).ToArray());
            });
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(c=>{
                calls.Add(c.Arg<Block>().BlockHeight);
                return Task.FromResult(30m);
            });
            var time=DateTime.UtcNow.AddMinutes(-1);
            Block Candidate(ulong height,string miner,int offset) => new() {PoolId=id,BlockHeight=height,Miner=miner,Status=BlockStatus.Pending,
                Reward=30,NetworkDifficulty=1,Created=time.AddSeconds(offset),TransactionConfirmationData=miner,OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy};
            Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(101,"alice",0)));
            Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(102,"dan",scheme==PayoutScheme.SOLO?-1:1)));
            await using var lease=new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await lease.TryAcquireAsync(default));
            var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),lease,new ProcessStatus());
            Task Cycle() => manager.UpdatePoolBalancesAsync(pool,cfg,handler,scheme==PayoutScheme.SOLO?
                new SOLOPaymentScheme(shares,balances):new PPSPaymentScheme(shares),default);
            using(var writer=db.Admin.BeginTransaction())
            {
                Assert.True(await blocks.InsertAsync(db.Admin,writer,Candidate(103,"transient",3)));
                await Cycle();
                writer.Rollback();
            }
            Assert.Equal(new ulong[]{101},calls);
            Assert.Equal(2,(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id)).Length);
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));
            await Cycle();
            await Cycle();
            Assert.Equal(new ulong[]{101,101,102},calls);
            Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@id AND status='confirmed'",new{id}));
            Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            foreach(var miner in new[]{"alice","dan"})
                Assert.Equal(scheme==PayoutScheme.SOLO?30m:0m,await balances.GetBalanceAsync(db.Admin,id,miner));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_DuplicateHeightCannotPayTwice()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var shares=new ShareRepository(mapper);
        foreach(var coin in new[]{"bitcoin","bitcoin-cash"})
        foreach(var mode in new[]{"concurrent","writers","replay","replacement","mixed"})
        {
            var config=CapacityConfig();
            var cfg=config.Pools.Single();
            var id=cfg.Id=coin+"-"+mode;
            cfg.Coin=coin;
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            cfg.RewardRecipients=[new(){Address="fee",Percentage=4}];
            OrdinaryRewardPolicy.Install(config);
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(async call=>{
                await balances.AddAmountAsync(call.Arg<IDbConnection>(),call.Arg<IDbTransaction>(),id,"fee",0.125m,"fee");
                return 3m;
            });
            var time=DateTime.UtcNow.AddMinutes(-1);
            Block Candidate(bool second) => new() {PoolId=id,BlockHeight=110,Created=time,Status=BlockStatus.Pending,
                Hash=new string(second && mode=="replacement"?'b':'a',64),Miner=second && mode=="replacement"?"dan":"alice",
                Reward=3.125m,NetworkDifficulty=1,Type=second && mode=="mixed"?"bitcoin-direct":null,
                TransactionConfirmationData="coinbase",OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy};
            Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(false)));
            async Task Pass(bool inject=false)
            {
                await using var owner=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await owner.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,config,new MessageBus(),owner,new ProcessStatus());
                foreach(var pending in (await blocks.GetPendingBlocksForPoolAsync(db.Admin,id)).OrderBy(x=>x.Id))
                {
                    pending.Status=BlockStatus.Confirmed;
                    var retry=await manager.RunBlockUpdateTransactionAsync(cfg,pending,async(c,t)=>{
                        var result=await manager.ApplyConfirmedBlockAsync(c,t,pool,pending,handler,new SOLOPaymentScheme(shares,balances),default);
                        if(inject) Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(true)));
                        return result;
                    });
                    Assert.Equal(inject,retry);
                }
                if(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default))
                    await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            }
            if(mode=="writers")
            {
                Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(true)));
                await using var owner=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await owner.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,config,new MessageBus(),owner,new ProcessStatus());
                var contenders=await blocks.GetPendingBlocksForPoolAsync(db.Admin,id);
                Assert.Equal(2,contenders.Count());
                await Task.WhenAll(contenders.Select(pending=>{
                    pending.Status=BlockStatus.Confirmed;
                    return manager.RunBlockUpdateTransactionAsync(cfg,pending,(c,t)=>
                        manager.ApplyConfirmedBlockAsync(c,t,pool,pending,handler,new SOLOPaymentScheme(shares,balances),default));
                })).WaitAsync(TimeSpan.FromSeconds(20));
            }
            else if(mode=="concurrent")
            {
                await Pass(true);
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@id",new{id}));
            }
            else
            {
                await Pass();
                if(mode=="replay")
                {
                    await using var lab=new AccountingLab(db,config);
                    var replay=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=110,Created=time,Miner="alice",
                        IsBlockCandidate=true,BlockHash=new string('a',64),IpAddress="127.0.0.1",NetworkDifficulty=1,Difficulty=1,
                        TransactionConfirmationData="coinbase",BlockReward=3.125m,OrdinaryRewardPolicy=cfg.OrdinaryRewardPolicy};
                    await lab.Recorder.WriteRecoveryJournalAsync([replay]);
                    await lab.Recorder.RecoverSharesAsync(config.ShareRecoveryFile);
                }
                else Assert.True(await blocks.InsertAsync(db.Admin,null,Candidate(true)));
                Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            }
            await Pass();
            await Pass();
            Assert.Equal(new[]{"confirmed","quarantined"},await db.Admin.QueryAsync<string>(
                "SELECT status FROM blocks WHERE poolid=@id ORDER BY status",new{id}));
            Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
            foreach(var table in new[]{"balances","balance_changes"})
                Assert.Equal(new[]{("alice",3m),("fee",0.125m)},await db.Admin.QueryAsync<(string,decimal)>(
                    $"SELECT address,amount FROM {table} WHERE poolid=@id ORDER BY address",new{id}));
            await handler.ReceivedWithAnyArgs(0).PayoutAsync(default,default,default);
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>(@"SELECT (SELECT count(*) FROM payments WHERE poolid=@id)
                +(SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id)",new{id}));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RecoveryRejectsUnknownAndChangedTermsBeforeWriting()
    {
        await using var db=await Database.Create();
        foreach(var mode in new[]{"legacy","v1","fee","self","retained","rotation"})
        {
            var config=CapacityConfig();
            var cfg=config.Pools.Single();
            var id=cfg.Id="ordinary-recovery-"+mode;
            cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            cfg.Address=mode=="self"?"alice":"original";
            cfg.RewardRecipients=[new(){Address="alice",Percentage=2},new(){Address="bob",Percentage=1}];
            var policy=OrdinaryRewardPolicy.Capture(cfg);
            Array.Reverse(cfg.RewardRecipients);
            Assert.Equal(policy,OrdinaryRewardPolicy.Capture(cfg));
            cfg.Address=mode=="retained"?"alice":"another";
            if(mode=="fee") cfg.RewardRecipients[0].Percentage=4;
            if(mode is "self" or "retained") Assert.NotEqual(policy,OrdinaryRewardPolicy.Capture(cfg));
            if(mode=="rotation") Assert.Equal(policy,OrdinaryRewardPolicy.Capture(cfg));
            await using var lab=new AccountingLab(db,config);
            var share=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=120,Created=DateTime.UtcNow,Miner="dan",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            var candidate=share.SnapshotForBeamReceipt();
            candidate.IsBlockCandidate=true;
            candidate.BlockHash=new string('a',64);
            candidate.BlockReward=30;
            candidate.TransactionConfirmationData="proof";
            candidate.OrdinaryRewardPolicy=mode switch { "legacy"=>null,"v1"=>policy.Replace("v2","v1"),_=>policy };
            await lab.Recorder.WriteRecoveryJournalAsync([share,candidate]);
            var original=await System.IO.File.ReadAllBytesAsync(config.ShareRecoveryFile);
            if(mode=="rotation")
            {
                await ImportWithRecoveryCli(db,config,cfg,journal:config.ShareRecoveryFile);
                Assert.Equal(policy,await db.Admin.QuerySingleAsync<string>("SELECT ordinaryrewardpolicy FROM blocks WHERE poolid=@id",new{id}));
                continue;
            }
            await ImportWithRecoveryCli(db,config,cfg,false,config.ShareRecoveryFile,
                error:mode is "legacy" or "v1"?"previous release":"restore the original terms");
            Assert.Equal(original,await System.IO.File.ReadAllBytesAsync(config.ShareRecoveryFile));
            Assert.False(System.IO.File.Exists(lab.Recorder.RecoveryImportStateFilename));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>(@"SELECT (SELECT count(*) FROM shares WHERE poolid=@id)
                +(SELECT count(*) FROM blocks WHERE poolid=@id)+(SELECT count(*) FROM balance_changes WHERE poolid=@id)
                +(SELECT count(*) FROM balances WHERE poolid=@id)+(SELECT count(*) FROM share_recovery_imports)",new{id}));
            await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,OrdinaryRewardPolicy.Capture(cfg),default);
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_MergedPairBindsBothSidesAndWallet()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var config=CapacityConfig();
        var parent=config.Pools.Single();
        parent.Id="bound-ltc";
        parent.Template=ModuleInitializer.CoinTemplates["litecoin"];
        parent.Coin="litecoin";
        parent.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        parent.Address="parent-address";
        parent.RewardRecipients=[new(){Address="fee",Percentage=1}];
        var aux=new PoolConfig { Id="bound-doge",Enabled=true,Coin="dogecoin",Template=ModuleInitializer.CoinTemplates["dogecoin"],
            Address="aux-address",PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.PPLNS},
            RewardRecipients=[new(){Address="aux-fee",Percentage=1}] };
        parent.Extra=new System.Collections.Generic.Dictionary<string,object>{["mergedMining"]=new{enabled=true,auxPoolId=aux.Id,routeRevision=7}};
        config.Pools=[parent,aux];
        OrdinaryRewardPolicy.Install(config);
        var pair=OrdinaryRewardPolicy.Merged(parent,aux);
        await using var owner=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        foreach(var side in config.Pools)
        {
            var id=side.Id;
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,type,status,miner,networkdifficulty,created,transactionconfirmationdata,reward,ordinaryrewardpolicy)
                VALUES(@id,101,@type,'pending','alice',1,now(),'proof',50,@stamp)",
                new{id,type=side==parent?"merged-parent":"auxpow",stamp=side.MergedRewardPolicies.Single()});
            await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,side.OrdinaryRewardPolicy,default,side.MergedRewardPolicies);
        }
        foreach(var mode in new[]{"factor","increase","decrease","replace","self","revision","solo"})
        {
            aux.PaymentProcessing.PayoutSchemeConfig=mode=="factor"?Newtonsoft.Json.Linq.JObject.Parse("{'factor':1}"):null;
            aux.RewardRecipients[0].Percentage=mode=="increase"?5m:mode=="decrease"?0.5m:1m;
            parent.RewardRecipients[0].Address=mode=="replace"?"new":"fee";
            parent.Address=mode=="self"?"fee":"parent-address";
            parent.Extra["mergedMining"]=new{enabled=true,auxPoolId=aux.Id,routeRevision=mode=="revision"?8:7};
            if(mode=="solo")
            {
                parent.Id="independent-ltc";
                aux.Id="independent-doge";
                parent.Extra["mergedMining"]=new{enabled=true,auxPoolId=aux.Id,routeRevision=7};
                aux.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
                OrdinaryRewardPolicy.Install(config);
                pair=OrdinaryRewardPolicy.Merged(parent,aux);
                foreach(var side in config.Pools)
                    await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,type,status,miner,networkdifficulty,created,
                        transactionconfirmationdata,reward,ordinaryrewardpolicy,mergedsoloentitlement)
                        VALUES(@Id,102,@type,'pending','alice',1,now(),'solo-proof',50,@stamp,true)",
                        new {side.Id,type=side==parent?"merged-parent":"auxpow",stamp=side.MergedRewardPolicies.Single()});
                parent.RewardRecipients[0].Percentage=2m;
            }
            OrdinaryRewardPolicy.Install(config);
            foreach(var side in config.Pools)
            {
                Assert.DoesNotContain(side==parent?pair.Parent:pair.Auxiliary,side.MergedRewardPolicies);
                await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(
                    db.Admin,side.Id,side.OrdinaryRewardPolicy,default,side.MergedRewardPolicies));
                var batch=WalletPayoutBatch.Create(side.Id,[new Balance {Address="alice",Amount=50}]) with {
                    OrdinaryRewardPolicy=side.OrdinaryRewardPolicy, MergedRewardPolicies=side.MergedRewardPolicies,CheckMergedOutcomes=true };
                Assert.False(await owner.TryBeginWalletPayoutAsync(default,batch));
            }
        }
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_LateSharedCreditBlocksWallet()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        using var services=new ContainerBuilder().Build();
        foreach(var scheme in new[]{PayoutScheme.PROP,PayoutScheme.PPLNS,PayoutScheme.PPLNSBF,PayoutScheme.SOLO})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id="late-"+scheme;
            cfg.Coin=scheme==PayoutScheme.PPLNS?"bitcoin-cash":"bitcoin";
            cfg.Template=ModuleInitializer.CoinTemplates[cfg.Coin];
            cfg.PaymentProcessing.PayoutScheme=scheme;
            OrdinaryRewardPolicy.Install(cluster);
            var independent=scheme==PayoutScheme.SOLO;
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata,ordinaryrewardpolicy)
                VALUES(@id,102,now(),'confirmed','dan',1,'paid',@policy);
                INSERT INTO balances(poolid,address,amount,created,updated) VALUES(@id,'dan',30,now(),now())",
                new{id,policy=cfg.OrdinaryRewardPolicy});
            await using var lab=new AccountingLab(db,cluster);
            var winner=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=101,Created=DateTime.UtcNow.AddMinutes(-2),
                Miner="alice",IsBlockCandidate=true,BlockHash=new string('a',64),BlockReward=10,TransactionConfirmationData="late",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            OrdinaryRewardPolicy.StampCandidate(cfg,winner);
            await lab.Recorder.WriteRecoveryJournalAsync([winner]);
            await ImportWithRecoveryCli(db,cluster,cfg,journal:cluster.ShareRecoveryFile);
            var pool=Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            for(var pass=0;pass<(independent?1:3);pass++)
            {
                if(pass==2)
                {
                    cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
                    OrdinaryRewardPolicy.Install(cluster);
                }
                await using var owner=new PostgresPayoutManagerLease(db.Factory);
                Assert.True(await owner.TryAcquireAsync(default));
                var manager=new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),
                    new BalanceRepository(mapper),cluster,new MessageBus(),owner,new ProcessStatus());
                Assert.Equal(!independent,await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
                await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
                await handler.ReceivedWithAnyArgs(independent?1:0).PayoutAsync(default,default,default);
                if(pass!=0 || independent) continue;
                var row=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,id));
                row.Status=BlockStatus.Confirmed;
                await manager.RunBlockUpdateTransactionAsync(cfg,row,(_,_)=>throw new InvalidOperationException("late allocation"));
                Assert.True(await db.Admin.ExecuteScalarAsync<bool>(@"SELECT status='quarantined' AND
                    starts_with(transactionconfirmationdata,'merged-conflict:') FROM blocks WHERE poolid=@id AND blockheight=101",new{id}));
            }
            Assert.Equal(independent?1:0,await db.Admin.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new{id}));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_ProducerJournalRoundTrip()
    {
        await using var db=await Database.Create();
        foreach(var coin in new[]{"bitcoin-blake2b","bitrae","bitcoin","bitcoin-cash","litecoin","dogecoin"})
        {
            var cluster=CapacityConfig();
            var cfg=cluster.Pools.Single();
            var id=cfg.Id="local-"+coin;
            cfg.Coin=coin;
            cfg.Template=ModuleInitializer.CoinTemplates[coin];
            var pps=coin is "bitcoin-blake2b" or "bitrae";
            cfg.PaymentProcessing.Enabled=pps;
            var other=CapacityConfig().Pools.Single();
            other.Id="other-"+coin;
            other.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            cluster.Pools=[cfg,other];
            OrdinaryRewardPolicy.Install(cluster);
            await using var lab=new AccountingLab(db,cluster);
            var candidate=new Miningcore.Blockchain.Share {PoolId=id,BlockHeight=120,Created=DateTime.UtcNow,Miner="dan",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1",IsBlockCandidate=true,BlockHash=new string('b',64),
                BlockReward=30,TransactionConfirmationData="proof"};
            OrdinaryRewardPolicy.StampCandidate(cfg,candidate);
            if(pps) candidate=Miningcore.Blockchain.Bitcoin.BitcoinJobManager.CreateCandidateWithoutAccounting(candidate);
            candidate=ProtoBuf.Serializer.DeepClone(candidate.CreateRelaySnapshot("sender"));
            ShareReceiver.NormalizeCreatedTimestamp(candidate,DateTime.UtcNow);
            candidate.BlockReward=(decimal)candidate.BlockRewardDouble;
            Assert.Null(candidate.OrdinaryRewardPolicy);
            Assert.Equal(pps,candidate.MiningOnlyPolicy==null);
            Assert.True(OrdinaryRewardPolicy.MatchesLiveCandidate(cfg,candidate));
            var share=new Miningcore.Blockchain.Share {PoolId=other.Id,BlockHeight=1,Created=DateTime.UtcNow,
                Miner="alice",NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            await lab.Recorder.WriteRecoveryJournalAsync([share,candidate]);
            if(!pps)
            {
                cfg.PaymentProcessing.Enabled=true;
                await ImportWithRecoveryCli(db,cluster,cfg,false,cluster.ShareRecoveryFile,error:"restore the original terms");
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{other.Id}));
                cfg.PaymentProcessing.Enabled=false;
            }
            await ImportWithRecoveryCli(db,cluster,cfg,journal:cluster.ShareRecoveryFile);
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{other.Id}));
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>(@"SELECT count(*) FROM blocks WHERE poolid=@id
                AND ordinaryrewardpolicy IS NULL AND status='pending' AND type IS NOT DISTINCT FROM @type",new{id,type=pps?"bitcoin-direct":null}));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes"));
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_ValidatesIndexAndPaidHistory()
    {
        await using var db=await Database.Create();
        async Task Refuse(string reason)
        {
            var ex=await Assert.ThrowsAsync<PoolStartupException>(()=>OrdinaryRewardPolicy.VerifyAsync(db.Admin,"old","terms",default));
            Assert.Contains(reason,ex.Message);
        }
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,miner,networkdifficulty,transactionconfirmationdata)
            VALUES('old',90,now(),'confirmed','alice',1,'proof'),('old',90,now(),'confirmed','dan',1,'second')");
        await Refuse("duplicate paid heights");
        await db.Admin.ExecuteAsync(@"UPDATE blocks SET status='quarantined',transactionconfirmationdata='merged-conflict:allocated:second' WHERE miner='dan'");
        await Refuse("duplicate paid heights");
        await db.Admin.ExecuteAsync(@"DROP INDEX idx_blocks_round_unresolved;
            CREATE INDEX idx_blocks_round_unresolved ON blocks(poolid,id,created) WHERE status='pending'");
        await Refuse("idx_blocks_round_unresolved");
        await db.Admin.ExecuteAsync(@"DROP INDEX idx_blocks_round_unresolved;
            CREATE INDEX idx_blocks_round_unresolved ON blocks(poolid,created,id) WHERE status IN ('pending','quarantined') AND type IS DISTINCT FROM 'bitcoin-coinbase-direct';
            DROP INDEX idx_blocks_custodial_credit;
            CREATE UNIQUE INDEX idx_blocks_custodial_credit ON blocks(poolid,blockheight) WHERE status='confirmed' AND type='bitcoin-direct'");
        await Refuse("idx_blocks_custodial_credit");
        await db.Admin.ExecuteAsync(@"DROP INDEX idx_blocks_custodial_credit;
            UPDATE blocks SET status='confirmed',ordinaryrewardpolicy='ordinary-v2:SOLO:'||repeat('A',64) WHERE poolid='old'");
        var duplicate=await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>db.Admin.ExecuteAsync(
            @"CREATE UNIQUE INDEX CONCURRENTLY idx_blocks_custodial_credit ON blocks(poolid,blockheight)
                WHERE status='confirmed' AND ordinaryrewardpolicy IS NOT NULL AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'"));
        Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation,duplicate.SqlState);
        Assert.False(await db.Admin.ExecuteScalarAsync<bool>("SELECT indisvalid FROM pg_index WHERE indexrelid='idx_blocks_custodial_credit'::regclass"));
        await Refuse("idx_blocks_custodial_credit");
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RecoveryIsolatesForeignRoutes()
    {
        await using var db=await Database.Create();
        foreach(var reverse in new[]{false,true})
        {
            var id="aux-"+reverse;
            PoolConfig Side(string name,bool auxiliary=false)
            {
                var coin=auxiliary?"dogecoin":"litecoin";
                return new PoolConfig { Id=name,Enabled=true,Coin=coin,Template=ModuleInitializer.CoinTemplates[coin],
                    PaymentProcessing=new(){Enabled=true,PayoutScheme=PayoutScheme.SOLO},
                    Extra=auxiliary?null:new System.Collections.Generic.Dictionary<string,object>{["mergedMining"]=new{enabled=true,auxPoolId=id}} };
            }
            var cluster=CapacityConfig();
            var unrelated=cluster.Pools.Single();
            unrelated.Id="retired-"+reverse;
            unrelated.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            var first=Side("first-"+reverse);
            var second=Side("second-"+reverse);
            var aux=Side(id,true);
            cluster.Pools=[unrelated,first,second,aux];
            if(reverse) Array.Reverse(cluster.Pools);
            OrdinaryRewardPolicy.Install(cluster);
            Assert.Equal(2,aux.MergedRewardPolicies.Length);
            await using var lab=new AccountingLab(db,cluster);
            var ordinary=new Miningcore.Blockchain.Share {PoolId=unrelated.Id,BlockHeight=1,Created=DateTime.UtcNow,Miner="dan",
                NetworkDifficulty=1,Difficulty=1,IpAddress="127.0.0.1"};
            var awards=aux.MergedRewardPolicies.Select((stamp,i)=>new Miningcore.Blockchain.Share {
                PoolId=id,IsBlockCandidate=true,BlockOnly=true,BlockType="auxpow",OrdinaryRewardPolicy=stamp,
                Miner="finder-"+i,BlockHash=new string(i==0?'c':'d',64),BlockReward=10,BlockHeight=101+i,
                NetworkDifficulty=1,Difficulty=1,Created=DateTime.UtcNow,IpAddress="127.0.0.1",TransactionConfirmationData="proof"
            }).ToArray();
            await lab.Recorder.WriteRecoveryJournalAsync([ordinary,..awards]);
            var original=await System.IO.File.ReadAllBytesAsync(cluster.ShareRecoveryFile);
            await ImportWithRecoveryCli(db,cluster,aux,false,cluster.ShareRecoveryFile,
                error:"restore the original terms",malformedRecipientsFor:first.Id);
            Assert.Equal(original,await System.IO.File.ReadAllBytesAsync(cluster.ShareRecoveryFile));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{unrelated.Id}));
            await ImportWithRecoveryCli(db,cluster,aux,journal:cluster.ShareRecoveryFile,malformedRecipientsFor:unrelated.Id);
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new{unrelated.Id}));
            Assert.Equal(aux.MergedRewardPolicies, (await db.Admin.QueryAsync<string>(
                "SELECT ordinaryrewardpolicy FROM blocks WHERE poolid=@id AND mergedsoloentitlement ORDER BY blockheight",new{id})).ToArray());
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_ForeignMergedStampHoldsOnlyDependentRewards()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var cluster=CapacityConfig();
        var cfg=cluster.Pools.Single();
        cfg.Id="foreign-stamp";
        cfg.Coin="litecoin";
        cfg.Template=ModuleInitializer.CoinTemplates[cfg.Coin];
        cfg.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        OrdinaryRewardPolicy.Install(cluster);
        var foreign="merged-v2:P:"+new string('A',64);
        Assert.False(OrdinaryRewardPolicy.MatchesLiveCandidate(cfg,new Miningcore.Blockchain.Share {
            IsBlockCandidate=true,BlockType="merged-parent",OrdinaryRewardPolicy=foreign}));
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,type,miner,networkdifficulty,transactionconfirmationdata,ordinaryrewardpolicy)
            VALUES(@Id,102,now(),'pending','merged-parent','dan',1,'foreign',@foreign),
                  (@Id,101,now()-interval '1 minute','pending',NULL,'alice',1,'ordinary',@policy)",
            new{cfg.Id,foreign,policy=cfg.OrdinaryRewardPolicy});
        using var services=new ContainerBuilder().Build();
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var shares=new ShareRepository(mapper);
        var pool=Substitute.For<IMiningPool>();
        pool.Config.Returns(cfg);
        var handler=Substitute.For<IPayoutHandler>();
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(30m);
        await using var owner=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await owner.TryAcquireAsync(default));
        var manager=new PayoutManager(services,db.Factory,blocks,shares,balances,cluster,new MessageBus(),owner,new ProcessStatus());
        var rows=await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id);
        var mismatched=rows.Single(x=>x.IsMergedReward);
        foreach(var status in new[]{BlockStatus.Pending,BlockStatus.Orphaned,BlockStatus.Confirmed})
        {
            mismatched.Status=status;
            Assert.False(await manager.RunBlockUpdateTransactionAsync(cfg,mismatched,(_,_)=>throw new InvalidOperationException("foreign award")));
        }
        var good=rows.Single(x=>!x.IsMergedReward);
        good.Status=BlockStatus.Confirmed;
        good.Reward=30;
        await manager.RunBlockUpdateTransactionAsync(cfg,good,(c,t)=>manager.ApplyConfirmedBlockAsync(
            c,t,pool,good,handler,new SOLOPaymentScheme(shares,balances),default));
        Assert.Equal(30m,await balances.GetBalanceAsync(db.Admin,cfg.Id,"alice"));
        Assert.Equal(mismatched.Id,Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id)).Id);
        await manager.PayoutPoolBalancesAsync(pool,cfg,handler,default);
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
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
