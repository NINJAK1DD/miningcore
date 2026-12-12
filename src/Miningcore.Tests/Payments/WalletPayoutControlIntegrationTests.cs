using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Dapper;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Beam.DaemonResponses;
using System.Data;
using System.Linq;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Tests.Blockchain.Bitcoin;
using Miningcore.Tests.Util.Postgres;
using Miningcore.Time;
using Newtonsoft.Json.Linq;
using Npgsql;
using NSubstitute;
using Xunit;
using Node = Miningcore.Tests.Blockchain.Bitcoin.BitcoinPayoutHandlerRegtestTests.BitcoinCoreRegtestNode;

namespace Miningcore.Tests.Payments;

[Collection(BitcoinCorePayoutIntegrationCollection.Name)]
public partial class WalletPayoutControlIntegrationTests : TestBase
{
    private static async Task CheckRenamedBeamLedgerAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var migrate=(await File.ReadAllTextAsync(PostgresTestScripts.PathFor("add_beam_receipts.sql"))).Replace("\\set ON_ERROR_STOP on","");
        await db.Admin.ExecuteAsync($"CREATE SCHEMA second AUTHORIZATION {db.OperatorRole}; SET ROLE {db.OperatorRole}; SET search_path=second; CREATE TABLE shares(poolid text);\n"+migrate+"\nRESET ROLE; SET search_path=public");
        await db.Operator.ExecuteAsync("INSERT INTO miningcore_beam_control.holds VALUES('second','renamed','proof','claim'),('second','independent','proof','claim')");
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>db.Operator.ExecuteAsync(
            "INSERT INTO miningcore_beam_control.holds VALUES('public','renamed','proof','claim')"))).SqlState);
        using(var app=await db.Factory.OpenConnectionAsync())
            Assert.False(await new BlockRepository(AutoMapperFactory.CreateMapper()).HasBeamOutcomeConflictAsync(app,null,"renamed"));
        await db.Admin.ExecuteAsync(@"INSERT INTO beam_proof_claims(poolid,proofkey,claimkey,outcomes)
            VALUES('renamed','proof','claim',2);
            INSERT INTO miningcore_beam_control.holds VALUES('public','renamed','proof','claim');
            ALTER SCHEMA public RENAME TO renamed_ledger");
        var settings=new NpgsqlConnectionStringBuilder(db.ConnectionString){SearchPath="renamed_ledger"};
        var factory=new PgConnectionFactory(settings.ConnectionString);
        using var remote=await factory.OpenConnectionAsync();
        Assert.Equal(2,await remote.ExecuteScalarAsync<int>("SELECT outcomes FROM beam_proof_claims WHERE poolid='renamed'"));
        var ledger=await remote.ExecuteScalarAsync<string>("SELECT "+BalanceRepository.BeamBalanceLedger);
        await using var guard=new PostgresPayoutManagerLease(factory);
        Assert.True(await guard.TryAcquireAsync(default));
        Assert.True(await guard.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch("independent",new string('b',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
        await guard.CompleteWalletPayoutAsync(default);
        Assert.False(await guard.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch("renamed",new string('a',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id='renamed'"));
    }

    [WalletControlFact]
    public async Task ExplicitServerStatementTimeout_RollsBackAdmissionWithoutStrandingOwnership()
    {
        await using var db = await Database.Create();
        await db.SetPaused(false);
        await db.Admin.ExecuteAsync($"ALTER ROLE {db.AppRole} SET statement_timeout='200ms'");
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
        await using(var tx = await db.Operator.BeginTransactionAsync())
        {
            await db.Operator.ExecuteAsync("SELECT miningcore_payout_control.set_paused(true,2,'statement timeout fixture')", transaction: tx);
            var elapsed = Stopwatch.StartNew();
            Assert.False(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("timeout", new string('a', 64))));
            Assert.InRange(elapsed.Elapsed.TotalMilliseconds, 100, 1500); // Before the SQL function's 2s lock_timeout.
            Assert.True(lease.CanReleaseOwnership);
            await tx.RollbackAsync();
        }
        Assert.Equal(0, (await db.State()).OutstandingBatches);
        Assert.True(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("retry", new string('b', 64))));
        await lease.CompleteWalletPayoutAsync(CancellationToken.None);
        foreach(var afterDispatch in new[]{false,true})
        {
            await using var test=await Database.Create();
            await test.SetPaused(false);
            await using var guard=new PostgresPayoutManagerLease(test.Factory);
            Assert.True(await guard.TryAcquireAsync(default));
            var ledger=await test.Admin.ExecuteScalarAsync<string>("SELECT "+BalanceRepository.BeamBalanceLedger);
            await using var blocker=await test.Admin.BeginTransactionAsync();
            await test.Admin.ExecuteAsync(afterDispatch ? "LOCK TABLE miningcore_payout_control.state IN ACCESS EXCLUSIVE MODE"
                : "LOCK TABLE miningcore_beam_control.holds IN ACCESS EXCLUSIVE MODE",transaction:blocker);
            using var cancel=new CancellationTokenSource();
            var attempt=guard.TryBeginWalletPayoutAsync(cancel.Token,new WalletPayoutBatch("beam",new string('b',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger});
            // Cancel only once the real backend is inside the selected command.
            using var observer=await test.AdminFactory.OpenConnectionAsync();
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while(!await observer.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database()
                AND usename=@role AND wait_event_type='Lock' AND position(@fragment in query)>0)",
                new {role=test.AppRole,fragment=afterDispatch?"begin_batch":"miningcore_beam_control.holds"}))
                await Task.Delay(10,deadline.Token);
            cancel.Cancel();
            // Both are inside a pinned transaction. COMMIT was never attempted
            // and PostgreSQL acknowledged rollback, even in begin_batch.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>attempt);
            await blocker.RollbackAsync();
            Assert.True(guard.CanReleaseOwnership);
            Assert.Equal(0,(await test.State()).OutstandingBatches);
        }
    }

    [WalletControlFact]
    public async Task NonOwnerRuntime_PreflightAdmissionMetadataAndApiContract()
    {
        await CheckNonBeamWalletLedgerAsync();
        await CheckLiabilityLedgerAsync();
        await CheckMergedWalletConflictAsync();
        await CheckMergedWalletConflictAsync(lateOnly:true);
        await CheckMergedWalletConflictAsync(lateOnly:true,inverted:true);
        foreach(var inverted in new[]{false,true})
        {
            await CheckMergedWalletConflictAsync(lateOnly:true,inverted:inverted,ordinaryPaid:true);
            await CheckMergedWalletConflictAsync(lateOnly:true,inverted:inverted,ordinaryPending:true);
            await CheckMergedWalletConflictAsync(lateOnly:true,inverted:inverted,ordinaryPending:true,ordinaryPaid:true);
        }
        await CheckMergedWalletConflictAsync(lateOnly:true,inverted:true,sameHeight:true);
        await CheckMergedWalletConflictAsync(inverted:true,sameHeight:true);
        await CheckSoloMergedReplacementAsync();
        await CheckConcurrentSoloHeightAsync();
        await CheckSoloCleanupOverlapAsync();
        await CheckHistoricalCustodialPolicyAsync();
        await CheckAdmissionContentionAsync();
        await CheckPendingWalletAdmissionAsync();
        await CheckOwnerRelayLedgerAsync();
        await CheckAllocatedHeightCardinalityAsync();
        await CheckHistoricalBeamPoliciesAsync();
        await CheckRestrictedJournalResumeAsync();
        await CheckRenamedBeamLedgerAsync();
        await CheckPartialBeamLedgerAsync();
        await CheckPartialBeamLedgerAsync(true);
        await CheckPartialBeamLedgerAsync(aclDuringDebit:true);
        await using var db = await Database.Create();
        await WalletPayoutControlState.PreflightAsync(db.Factory, CancellationToken.None);
        using var app = await db.Factory.OpenConnectionAsync();
        Assert.False(await app.ExecuteScalarAsync<bool>("SELECT relowner=(SELECT oid FROM pg_roles WHERE rolname=current_user) FROM pg_class WHERE oid='payout_manager_ownership'::regclass"));
        var controller = Api.Controllers.AdminApiPaymentProcessingTests.CreateController(db.Factory, true);
        var paused = (await controller.GetWalletPayoutControl(CancellationToken.None)).Value;
        Assert.True(paused.Paused);
        Assert.Equal(2, paused.ProtocolVersion);
        Assert.Equal(1, paused.Revision);
        Assert.Equal(0, paused.OutstandingBatches);
        await db.SetPaused(false);
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
        var batch = WalletPayoutBatch.Create("pool-a", new[] { new Balance { Address = "private-recipient", Amount = 3m } });
        Assert.True(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, batch));
        Assert.Equal(batch.PoolId, await db.Admin.ExecuteScalarAsync<string>("SELECT pool_id FROM miningcore_payout_control.batches"));
        Assert.Equal(batch.Digest, await db.Admin.ExecuteScalarAsync<string>("SELECT payout_digest FROM miningcore_payout_control.batches"));
        var active = (await controller.GetWalletPayoutControl(CancellationToken.None)).Value;
        Assert.False(active.Paused);
        Assert.Equal(2, active.Revision);
        Assert.Equal(1, active.OutstandingBatches);
        Assert.DoesNotContain("private-recipient", Newtonsoft.Json.JsonConvert.SerializeObject(active));
        await lease.CompleteWalletPayoutAsync(CancellationToken.None);
        Assert.Equal(0, (await controller.GetWalletPayoutControl(CancellationToken.None)).Value.OutstandingBatches);
        await CheckBeamWalletHoldAsync(db,lease);
    }

    private static async Task CheckHistoricalBeamPoliciesAsync()
    {
        await using var db = await Database.Create();
        await db.SetPaused(false);
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var report = (await File.ReadAllTextAsync(PostgresTestScripts.OperatorPathFor("report-beam-holds.sql")))
            .Replace("\\set ON_ERROR_STOP on","");
        using var services = new ContainerBuilder().Build();
        PayoutManager Writer(IPayoutManagerLease owner) => new(services,db.Factory,blocks,new ShareRepository(mapper),
            balances,new ClusterConfig {PaymentProcessing=new()},new MessageBus(),owner,new ProcessStatus());
        foreach(var mode in new[]{PayoutScheme.PROP,PayoutScheme.PPLNS,PayoutScheme.PPLNSBF,PayoutScheme.SOLO})
        {
            var cfg = new PoolConfig {Id="historical-"+mode,Template=new BeamCoinTemplate(),
                PaymentProcessing=new() {PayoutScheme=mode,MinimumPayment=1}};
            var pool = Substitute.For<IMiningPool>();
            pool.Config.Returns(cfg);
            var handler = Substitute.For<IPayoutHandler>();
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,transactionconfirmationdata,networkdifficulty,miner,reward)
                VALUES(@Id,102,now(),'pending','paid',1,'alice',3)",cfg);
            var winner = Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Admin,cfg.Id));
            winner.Status = BlockStatus.Confirmed;
            await using(var first = new PostgresPayoutManagerLease(db.Factory))
            {
                Assert.True(await first.TryAcquireAsync(default));
                await Writer(first).RunBlockUpdateTransactionAsync(cfg,winner,async (c,t)=>{
                    await balances.AddAmountAsync(c,t,cfg.Id,"alice",3m,"reward");
                    return await blocks.UpdateBlockAsync(c,t,winner);
                });
            }
            Assert.Equal(mode==PayoutScheme.SOLO,await db.Admin.QuerySingleAsync<bool>(
                "SELECT soloallocation FROM beam_receipt_windows WHERE poolid=@Id AND height=102",cfg));
            // A second observation invalidates the timestamp, but not the
            // known higher height. A fresh owner must use the recorded policy.
            var future = new Block { PoolId=cfg.Id,BlockHeight=103,Created=DateTime.UtcNow.AddMinutes(2),
                Miner="bob",NetworkDifficulty=1,Hash=new string('b',BeamConstants.NonceSize+BeamConstants.SolutionSize),
                TransactionConfirmationData=BeamDeferredCredit.Encode(1) };
            Task Fence(Block claim) => db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,cfg.Id,"future","fixture",claim));
            await Fence(future);
            Assert.DoesNotContain(cfg.Id,await db.Admin.QueryAsync<string>(report));
            await Fence(null);
            Assert.True(await db.Admin.QuerySingleAsync<bool>(
                "SELECT height=103 AND observed IS NULL FROM beam_journal_receipts WHERE poolid=@Id",cfg));
            if(mode==PayoutScheme.PPLNSBF)
                await db.Admin.ExecuteAsync("UPDATE beam_receipt_windows SET soloallocation=NULL WHERE poolid=@Id",cfg);
            cfg.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
            await using var remote = new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await remote.TryAcquireAsync(default));
            var writer = Writer(remote);
            Assert.Equal(mode!=PayoutScheme.SOLO,(await db.Admin.QueryAsync<string>(report)).Contains(cfg.Id));
            await writer.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            await handler.ReceivedWithAnyArgs(mode==PayoutScheme.SOLO ? 1 : 0).PayoutAsync(default,default,default);
            handler.ClearReceivedCalls();
            await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,cfg.Id,"future"));
            Assert.DoesNotContain(cfg.Id,await db.Admin.QueryAsync<string>(report));
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,transactionconfirmationdata,networkdifficulty)
                VALUES(@Id,101,now()+interval '1 minute','quarantined','lower',1)",cfg);
            if(mode!=PayoutScheme.SOLO)
            {
                Assert.Contains(cfg.Id,await db.Admin.QueryAsync<string>(report));
                await writer.PayoutPoolBalancesAsync(pool,cfg,handler,default);
                await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
                Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@Id",cfg));
                Assert.Equal(3m,await balances.GetBalanceAsync(db.Admin,cfg.Id,"alice"));
                // Retain one dispute as an isolation control for the subsequent pools.
                if(mode==PayoutScheme.PROP) continue;
                await db.Admin.ExecuteAsync("UPDATE blocks SET status='orphaned' WHERE poolid=@Id AND blockheight=101",cfg);
            }
            Assert.DoesNotContain(cfg.Id,await db.Admin.QueryAsync<string>(report));
            await writer.PayoutPoolBalancesAsync(pool,cfg,handler,default);
            await handler.ReceivedWithAnyArgs(1).PayoutAsync(default,default,default);
        }
    }

    private static async Task CheckBeamWalletHoldAsync(Database db, PostgresPayoutManagerLease lease)
    {
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var config=new PoolConfig {Id="beam-wallet",Template=new BeamCoinTemplate(),
            PaymentProcessing=new PoolPaymentProcessingConfig {MinimumPayment=1}};
        var pool=Substitute.For<IMiningPool>();
        pool.Config.Returns(config);
        var handler=Substitute.For<IPayoutHandler>();
        var hash=new string('a',BeamConstants.NonceSize+BeamConstants.SolutionSize);
        var claim=new Block {PoolId=config.Id,Miner="finder",Created=DateTime.UtcNow,BlockHeight=12,
            NetworkDifficulty=2,Hash=hash,Type=BeamConstants.UncertainBlockType,Status=BlockStatus.Pending,
            TransactionConfirmationData=BeamDeferredCredit.Accepted(hash,1)};
        await db.Factory.RunTx((c,t)=>blocks.InsertAsync(c,t,claim));
        await db.Factory.RunTx((c,t)=>blocks.RecordBeamOrdinaryCreditAsync(c,t,claim,1,true));
        await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,claim,"receipt",true));
        await db.Admin.ExecuteAsync("UPDATE blocks SET status='confirmed' WHERE poolid=@Id",config);
        await db.Factory.RunTx((c,t)=>balances.AddAmountAsync(c,t,config.Id,"finder",3m,"settled"));
        using var services=new ContainerBuilder().Build();
        var manager=new PayoutManager(services,db.Factory,blocks,new ShareRepository(mapper),balances,
            new ClusterConfig {PaymentProcessing=new ClusterPaymentProcessingConfig()},new MessageBus(),lease,new ProcessStatus());
        Task Pay() => manager.PayoutPoolBalancesAsync(pool,config,handler,default);
        config.PaymentProcessing.PayoutScheme = PayoutScheme.PROP;
        await db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,config.Id,"unknown-height","fixture",null));
        await Pay();
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,config.Id,"unknown-height"));
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,transactionconfirmationdata,networkdifficulty)
            VALUES(@Id,13,now()-interval '1 hour','pending','inverted-higher',1)",config);
        await Pay();
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        await db.Admin.ExecuteAsync("UPDATE blocks SET status='orphaned' WHERE poolid=@Id AND blockheight=13",config);
        var late = new Block { PoolId=config.Id, BlockHeight=11, Created=DateTime.UtcNow.AddMinutes(1), Miner="late",
            Hash=new string('b',BeamConstants.NonceSize+BeamConstants.SolutionSize), NetworkDifficulty=1,
            TransactionConfirmationData=BeamDeferredCredit.Encode(1) };
        await db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,config.Id,"late-recovery","fixture",late));
        await Pay();
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,config.Id,"late-recovery"));
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,transactionconfirmationdata,networkdifficulty)
            VALUES(@Id,11,now()+interval '1 minute','quarantined','late-lower',1)",config);
        await Pay();
        config.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
        await Pay(); // NULL historical policy must not inherit today's SOLO setting.
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@Id",config));
        await db.Admin.ExecuteAsync("UPDATE blocks SET status='orphaned' WHERE poolid=@Id AND blockheight=11",config);
        await using(var intake=await db.Admin.BeginTransactionAsync())
        {
            await blocks.RecordBeamOutcomeAsync(db.Admin,intake,claim,"receipt",false);
            await Pay().WaitAsync(TimeSpan.FromSeconds(5)); // uncommitted import owns admission fence
            await intake.CommitAsync();
        }
        await Pay(); // remote writer now sees the durable hold
        await db.Admin.ExecuteAsync("UPDATE beam_proof_claims SET outcomes=1 WHERE poolid=@Id",config);
        await Pay(); // restoring an older ledger snapshot must not clear a protected hold
        await db.Admin.ExecuteAsync("UPDATE beam_proof_claims SET outcomes=3 WHERE poolid=@Id",config);
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        Assert.Equal(3m,await balances.GetBalanceAsync(db.Admin,config.Id,"finder"));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@Id",config));
        var resolve=await File.ReadAllTextAsync(PostgresTestScripts.OperatorPathFor("resolve-beam-outcome.sql"));
        foreach(var commit in new[]{false,true})
        {
            await using var tx=await db.Admin.BeginTransactionAsync();
            await db.Admin.ExecuteAsync(@"SET LOCAL search_path TO pg_catalog;
                SELECT set_config('beam_case.database',current_database(),true),
                    set_config('beam_case.pool',poolid,true),set_config('beam_case.proof',proofkey,true),
                    set_config('beam_case.claim',claimkey,true),set_config('beam_case.block_id',blockid::text,true),
                    set_config('beam_case.evidence_sha256',repeat('a',64),true),set_config('beam_case.decision','accepted',true),
                    set_config('beam_case.ledger_review','all origins, balances and wallet batches reconciled',true),
                    set_config('beam_case.case_id',gen_random_uuid()::text,true),
                    set_config('beam_case.proof_hex',@raw,true),set_config('beam_case.original_claim',@original,true),set_config('beam_case.weight_text','1',true)
                FROM public.beam_proof_claims WHERE poolid=@Id",new {config.Id,raw=hash,original=OriginalClaim(claim)},tx);
            await db.Admin.ExecuteAsync(resolve,transaction:tx);
            if(commit) await tx.CommitAsync(); else await tx.RollbackAsync();
            Assert.Equal(!commit,await blocks.HasBeamOutcomeConflictAsync(db.Admin,null,config.Id));
        }
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>(@"SELECT outcomes=3 AND resolution=1 AND resolutionaudit->>'decision'='accepted'
            FROM beam_proof_claims JOIN miningcore_beam_control.decisions USING(poolid,proofkey,claimkey) WHERE poolid=@Id",config));
        Assert.False(await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,claim,"receipt",false)));
        Assert.False(await blocks.HasBeamOutcomeConflictAsync(db.Admin,null,config.Id));
        Assert.Null(await db.Factory.RunTx((c,t)=>blocks.GetBeamSettlementBlockerAsync(c,t,
            new Block {PoolId=config.Id,BlockHeight=13,Created=DateTime.UtcNow,Miner="next"},false,true,false,null)));
        await Pay();
        await handler.ReceivedWithAnyArgs(1).PayoutAsync(default,default,default);
        await CheckBeamDecisionCasesAsync(db,blocks,resolve,lease);
    }

    private static string OriginalClaim(Block b) => Newtonsoft.Json.JsonConvert.SerializeObject(new object[]{
        b.Miner,b.Source,b.Created.Ticks/10,b.NetworkDifficulty,BeamDeferredCredit.PendingMarker(b.TransactionConfirmationData)});

    private static async Task CheckAllocatedHeightCardinalityAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var blocks=new BlockRepository(AutoMapperFactory.CreateMapper());
        var report=(await File.ReadAllTextAsync(PostgresTestScripts.OperatorPathFor("report-beam-holds.sql"))).Replace("\\set ON_ERROR_STOP on","");
        using var remote=await db.Factory.OpenConnectionAsync();
        var ledger=await remote.ExecuteScalarAsync<string>("SELECT "+BalanceRepository.BeamBalanceLedger);
        await using var lease=new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(default));
        if(Environment.GetEnvironmentVariable("MININGCORE_TEST_BEAM_ADMISSION_REPORT") is {Length:>0} reportPath)
            await MeasureBeamAdmissionAsync(db,remote,lease,ledger,reportPath);
        foreach(var released in new[]{false,true})
        {
            var pool=released ? "duplicate-released":"different-ordinary";
            var marker=(released ? BeamDeferredCredit.ReleasedPrefix : BeamDeferredCredit.AcceptedPrefix)+new string('a',64);
            const string insert=@"INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,hash,transactionconfirmationdata)
                VALUES(@pool,42,now(),'confirmed',1,repeat('b',64),@marker) RETURNING id";
            var id=await db.Admin.ExecuteScalarAsync<long>(insert,new {pool,marker});
            await db.Factory.RunTx((c,t)=>blocks.RecordBeamAllocationAsync(c,t,new Block {Id=id,PoolId=pool,BlockHeight=42}));
            var batch=new WalletPayoutBatch(pool,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger};
            Assert.DoesNotContain(pool,await remote.QueryAsync<string>(report));
            Assert.True(await lease.TryBeginWalletPayoutAsync(default,batch));
            await lease.CompleteWalletPayoutAsync(default);
            await db.Admin.ExecuteScalarAsync<long>(insert,new {pool,marker=released ? marker : BeamDeferredCredit.AcceptedPrefix+new string('c',64)});
            Assert.Contains(pool,await remote.QueryAsync<string>(report));
            Assert.False(await lease.TryBeginWalletPayoutAsync(default,batch with {Digest=new string('e',64)}));
            Assert.Equal(1,await remote.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@pool",new {pool}));
        }
    }

    // Opt-in qualification against the disposable wallet-control fixture. Never contact a wallet.
    private static async Task MeasureBeamAdmissionAsync(Database db,IDbConnection app,PostgresPayoutManagerLease lease,
        string ledger,string reportPath)
    {
        const string poolId="beam-admission-measurement";
        const int windows=25000;
        var batch=new WalletPayoutBatch(poolId,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger};
        await db.Admin.ExecuteAsync(@"INSERT INTO beam_receipt_gate(poolid) VALUES(@poolId);
            INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,hash,transactionconfirmationdata)
            SELECT @poolId,i,now(),'confirmed',1,md5(i::text),i::text FROM generate_series(1,@windows) i;
            INSERT INTO beam_receipt_windows(poolid,height,revision,allocatedmarker)
            SELECT poolid,blockheight,0,jsonb_build_array('ordinary-v1',id,lower(hash),transactionconfirmationdata)::text
            FROM blocks WHERE poolid=@poolId; ANALYZE beam_receipt_windows; ANALYZE blocks",new {poolId,windows});
        using var output=new StreamWriter(new FileStream(reportPath,FileMode.CreateNew,FileAccess.Write));
        foreach(var backlog in new[]{0,5000})
        {
            if(backlog>0) await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,created,status,networkdifficulty,transactionconfirmationdata)
                SELECT @poolId,@windows+i,now(),'pending',1,i::text FROM generate_series(1,@backlog) i; ANALYZE blocks",
                new {poolId,windows,backlog});
            var plan=await app.QueryAsync<string>("EXPLAIN (ANALYZE, BUFFERS) "+BlockRepository.BeamConflictSql,new {poolId});
            var samples=new double[40];
            for(var i=-1;i<samples.Length;i++)
            {
                var elapsed=Stopwatch.StartNew();
                Assert.True(await lease.TryBeginWalletPayoutAsync(default,batch));
                if(i>=0) samples[i]=elapsed.Elapsed.TotalMilliseconds;
                await lease.CompleteWalletPayoutAsync(default);
            }
            Array.Sort(samples);
            await output.WriteLineAsync(FormattableString.Invariant($"windows={windows} backlog={backlog} samples={samples.Length} p95_ms={samples[37]:F2}"));
            foreach(var line in plan) await output.WriteLineAsync(line);
        }
    }

    private static async Task CheckMixedJournalLockOrderAsync(Database db)
    {
        // Pick the inversion from this server's actual hash function. In journal order
        // ids[0] comes first; in advisory-key order ids[1] must be acquired first.
        var ids=await db.Admin.QuerySingleAsync<string[]>(@"WITH p AS (
            SELECT 'mixed-lock-'||i AS id FROM generate_series(1,32) i)
            SELECT ARRAY[a.id,b.id] FROM p a,p b WHERE a.id COLLATE ""C"" < b.id
            AND hashtext(a.id)>hashtext(b.id) ORDER BY a.id,b.id LIMIT 1");
        var dir=Directory.CreateTempSubdirectory("mixed-intake-");
        try
        {
            var mapper=AutoMapperFactory.CreateMapper();
            var repo=new BlockRepository(mapper);
            ShareRecorder Recorder(string file) => new(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                new ShareRepository(mapper),repo,new ClusterConfig {
                    Pools=ids.Select(id=>new PoolConfig {Id=id,Template=new BeamCoinTemplate()}).ToArray(),
                    ShareRecoveryFile=Path.Combine(dir.FullName,file),ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state-"+file)
                },new MessageBus());
            Miningcore.Blockchain.Share[] Batch(string miner) => ids.Select(id=>new Miningcore.Blockchain.Share {
                PoolId=id,Miner=miner,BlockHeight=1,Difficulty=1,NetworkDifficulty=1,IpAddress="",Created=DateTime.UtcNow
            }).ToArray();
            using var recovery=Recorder("seed");
            using var writer=Recorder("new");
            await recovery.WriteRecoveryJournalAsync(Batch("seed"));
            using var guard=await db.Factory.OpenConnectionAsync();
            using var tx=guard.BeginTransaction();
            await repo.LockRecoveryIntakeAsync(guard,tx,[ids[1]],true);
            async Task WaitQueued(int count)
            {
                var timer=Stopwatch.StartNew();
                while(await db.Admin.ExecuteScalarAsync<int>(@"SELECT count(*) FROM pg_locks WHERE locktype='advisory'
                    AND database=(SELECT oid FROM pg_database WHERE datname=current_database())
                    AND classid=1111834958 AND objsubid=2 AND objid::bigint=(hashtext(@id)::bigint & 4294967295) AND NOT granted",
                    new {id=ids[1]}) < count)
                {
                    if(timer.Elapsed>TimeSpan.FromSeconds(10)) throw new TimeoutException("Missing queued journal/recovery intake");
                    await Task.Delay(20);
                }
            }
            var writing=writer.WriteRecoveryJournalAsync(Batch("new"));
            Task<string> importing=null;
            try
            {
                await WaitQueued(1);
                // Under the old order the writer was already holding this second key.
                Assert.True(await guard.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_xact_lock(1111834958,hashtext(@id))",
                    new {id=ids[0]},tx));
                importing=recovery.RecoverSharesAsync(Path.Combine(dir.FullName,"seed"));
                await WaitQueued(2);
            }
            finally
            {
                tx.Rollback();
                await writing.WaitAsync(TimeSpan.FromSeconds(30));
                if(importing!=null) await importing.WaitAsync(TimeSpan.FromSeconds(30));
            }
            Assert.True(File.Exists(await importing));
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM share_recovery_imports WHERE filename='seed' AND recordcount=2"));
            foreach(var id in ids)
                Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND miner='seed'",new {id}));
            Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE poolid=ANY(@ids)",new {ids}));
            Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(DISTINCT poolid) FROM beam_journal_receipts WHERE poolid=ANY(@ids) AND record::jsonb->>'Miner'='new'",new {ids}));
        }
        finally { dir.Delete(true); }
    }

    private static async Task CheckRecoveryIntakeFenceAsync(Database db)
    {
        var repo=new BlockRepository(AutoMapperFactory.CreateMapper());
        using var recovery=await db.Factory.OpenConnectionAsync();
        using var writer=await db.Factory.OpenConnectionAsync();
        foreach(var beamScope in new[]{false,true})
        {
            var id="recovery-lock-"+beamScope;
            using(var tx=recovery.BeginTransaction())
            {
                await repo.LockRecoveryIntakeAsync(recovery,tx,[id],beamScope);
                Assert.True(await repo.HasBeamJournalAsync(recovery,tx));
                Assert.Empty(await repo.FindBeamReservationsAsync(recovery,tx,[id],["fixture"]));
                // After a negative scan, a real second intake transaction cannot insert
                // the same receipt before commit (including on the committed-resume path).
                using var concurrent=writer.BeginTransaction();
                await writer.ExecuteAsync("SET LOCAL lock_timeout='250ms'",transaction:concurrent);
                var blocked=await Assert.ThrowsAsync<PostgresException>(()=>
                    repo.FenceBeamJournalAsync(writer,concurrent,id,"fixture","{}",null));
                Assert.Equal("55P03",blocked.SqlState);
                concurrent.Rollback();
                tx.Commit();
            }
            using var after=writer.BeginTransaction();
            await repo.FenceBeamJournalAsync(writer,after,id,"fixture","{}",null);
            Assert.Contains("fixture",await repo.FindBeamReservationsAsync(writer,after,[id],["fixture"]));
            after.Rollback();
        }

        await db.Admin.ExecuteAsync("ALTER TABLE beam_journal_receipts ENABLE ROW LEVEL SECURITY");
        try
        {
            using var tx=recovery.BeginTransaction();
            await Assert.ThrowsAsync<InvalidDataException>(()=>repo.HasBeamJournalAsync(recovery,tx));
            tx.Rollback();
        }
        finally { await db.Admin.ExecuteAsync("ALTER TABLE beam_journal_receipts DISABLE ROW LEVEL SECURITY"); }
    }

    private static async Task CheckNonBeamWalletLedgerAsync()
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var factory=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString){SearchPath="overlay,public"}.ConnectionString);
        await using var lease=new PostgresPayoutManagerLease(factory);
        Assert.True(await lease.TryAcquireAsync(default));
        var mapper=AutoMapperFactory.CreateMapper();
        var shares=new ShareRepository(mapper);
        var blocks=new BlockRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var bus=new MessageBus();
        var config=new PoolConfig {Id="schema-wallet",Template=new BitcoinTemplate {Symbol="BTC"},
            PaymentProcessing=new PoolPaymentProcessingConfig {MinimumPayment=1}};
        using var services=new ContainerBuilder().Build();
        var manager=new PayoutManager(services,factory,blocks,shares,balances,new ClusterConfig {PaymentProcessing=new()},bus,lease,new ProcessStatus());
        var debit=new PayoutHandlerBaseTests.TestPayoutHandler(factory,mapper,shares,blocks,balances,new PaymentRepository(mapper),new StandardClock(),bus);
        debit.Configure(config);
        const string shadow="ALTER TABLE overlay.dormant RENAME TO balances";
        await db.Admin.ExecuteAsync($@"CREATE SCHEMA overlay; CREATE TABLE overlay.dormant (LIKE public.balances INCLUDING ALL);
            GRANT USAGE ON SCHEMA overlay TO {db.AppRole}; GRANT ALL ON overlay.dormant TO {db.AppRole};
            INSERT INTO public.balances VALUES('schema-wallet','original',3,now(),now());
            INSERT INTO overlay.dormant VALUES('schema-wallet','alternate',5,now(),now()); "+shadow);
        var handler=Substitute.For<IPayoutHandler>();
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>manager.PayoutPoolBalancesAsync(null,config,handler,default));
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>lease.TryBeginWalletPayoutAsync(default,
            new WalletPayoutBatch(config.Id,new string('d',64)){CheckWalletTables=true}));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
        await db.Admin.ExecuteAsync("ALTER TABLE overlay.balances RENAME TO dormant");
        var sends=0;
        handler.PayoutAsync(null,Arg.Any<Balance[]>(),Arg.Any<CancellationToken>()).Returns(async c=>{
            var selected=c.Arg<Balance[]>();
            Assert.Equal("original",Assert.Single(selected).Address);
            sends++;
            await db.Admin.ExecuteAsync(shadow);
            await debit.PersistAsync(selected,"simulated-wallet-receipt");
        });
        await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(()=>manager.PayoutPoolBalancesAsync(null,config,handler,default));
        Assert.Equal(1,sends);
        Assert.Equal((3m,5m,0L,0L,1L),await db.Admin.QuerySingleAsync<(decimal,decimal,long,long,long)>(@"SELECT
            (SELECT amount FROM public.balances),(SELECT amount FROM overlay.balances),
            (SELECT count(*) FROM public.payments),(SELECT count(*) FROM public.payment_batches),
            (SELECT count(*) FROM miningcore_payout_control.batches WHERE completed IS NULL)"));
    }

    private static async Task CheckRestrictedJournalResumeAsync()
    {
        await using var db=await Database.Create();
        await CheckRecoveryIntakeFenceAsync(db);
        await CheckMixedJournalLockOrderAsync(db);
        await db.Admin.ExecuteAsync($"REVOKE USAGE ON SCHEMA miningcore_beam_control FROM {db.AppRole}");
        var mapper=AutoMapperFactory.CreateMapper();
        var shares=new ShareRepository(mapper);
        var dir=Directory.CreateTempSubdirectory("ordinary-journal-");
        try
        {
            var file=Path.Combine(dir.FullName,"shares.txt");
            var cfg=new ClusterConfig {Pools=[new PoolConfig {Id="solo-btc",Coin="bitcoin",Template=new BitcoinTemplate()}],
                ShareRecoveryFile=file,ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
            var builder=new ContainerBuilder();
            builder.RegisterModule(new AutofacModule());
            using var services=builder.Build();
            using var recorder=new ShareRecorder(db.Factory,mapper,services.Resolve<Newtonsoft.Json.JsonSerializerSettings>(),
                shares,new BlockRepository(mapper),cfg,new MessageBus());
            using var con=await db.Factory.OpenConnectionAsync();
            Assert.False(await con.ExecuteScalarAsync<bool>("SELECT has_schema_privilege('miningcore_beam_control','USAGE')"));
            await recorder.WriteRecoveryJournalAsync([new Miningcore.Blockchain.Share {PoolId="solo-btc",Miner="fixture",IpAddress="",
                BlockHeight=1,Created=DateTime.UtcNow,Difficulty=1,NetworkDifficulty=1}]);

            // A matching reservation, even without a Beam template, requires the registry.
            var line=File.ReadLines(file).Single(s=>s.StartsWith("{",StringComparison.Ordinal));
            var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(line)));
            await db.Admin.ExecuteAsync(@"INSERT INTO beam_receipt_gate(poolid) VALUES('solo-btc');
                INSERT INTO beam_journal_receipts(poolid,receipt,record) VALUES('solo-btc',@digest,'fixture')",new {digest});
            Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>recorder.RecoverSharesAsync(file))).SqlState);
            Assert.False(File.Exists(recorder.RecoveryImportStateFilename));
            await db.Admin.ExecuteAsync("DELETE FROM beam_journal_receipts WHERE poolid='solo-btc'");
            recorder.RecoveryImportStateWriteCheckpoint=phase=>{
                if(phase==ShareRecoveryImportState.ImportPhase.Committed) throw new IOException("pause after manifest commit");
            };
            await Assert.ThrowsAsync<IOException>(()=>recorder.RecoverSharesAsync(file));
            var state=new ShareRecoveryImportState(file,cfg.ShareRecoveryStateDirectory);
            var pending=state.TryRead();
            Assert.Equal(ShareRecoveryImportState.ImportPhase.Pending,pending.Phase);
            // Even the original server and a matching committed manifest cannot
            // authenticate a marker made before TCP carried a live-server witness.
            var oldLedger=await con.QuerySingleAsync<string>(@"SELECT 'shares:'||encode(sha256(convert_to(jsonb_build_array(
                inet_server_addr(),current_setting('port'),current_database(),(SELECT oid::text FROM pg_database WHERE datname=current_database()),
                c.relnamespace::text,c.oid::text,'share_recovery_imports'::regclass::oid::text)::text,'UTF8')),'hex')
                FROM pg_class c WHERE c.oid='shares'::regclass");
            Assert.StartsWith("shares:tcp-live:",pending.Ledger);
            var saved=await File.ReadAllLinesAsync(state.Filename);
            Assert.Equal("miningcore-share-recovery-import-v7",saved[0]);
            var old = saved.ToArray();
            old[0]="miningcore-share-recovery-import-v4";
            old[9]="ledger="+oldLedger;
            await File.WriteAllLinesAsync(state.Filename,old);
            await Assert.ThrowsAsync<InvalidDataException>(()=>recorder.RecoverSharesAsync(file));
            Assert.Equal(old,await File.ReadAllLinesAsync(state.Filename));
            await File.WriteAllLinesAsync(state.Filename,saved.Take(9).Select(s=>s.Replace("import-v7","import-v2")));
            await Assert.ThrowsAsync<InvalidDataException>(()=>recorder.RecoverSharesAsync(file));
            Assert.True(File.Exists(file));
            await File.WriteAllLinesAsync(state.Filename,saved);
            var pg=new NpgsqlConnectionStringBuilder(db.ConnectionString);
            if(pg.Host=="127.0.0.1") pg.Host="localhost";
            var config=Path.Combine(dir.FullName,"recovery.json");
            await File.WriteAllTextAsync(config, Newtonsoft.Json.JsonConvert.SerializeObject(new {
                pools=new[]{new {id="solo-btc",coin="bitcoin"}},shareRecoveryFile=file,shareRecoveryStateDirectory=cfg.ShareRecoveryStateDirectory,
                persistence=new {postgres=new {host=pg.Host,port=pg.Port,user=pg.Username,password=pg.Password,database=pg.Database}}}));
            var start=new ProcessStartInfo("dotnet"){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in new[]{"exec","--runtimeconfig",Path.Combine(AppContext.BaseDirectory,"Miningcore.Tests.runtimeconfig.json"),
                        "--depsfile",Path.Combine(AppContext.BaseDirectory,"Miningcore.Tests.deps.json"),
                        Path.Combine(AppContext.BaseDirectory,"Miningcore.dll"),"-c",config,"-rs",file})
                start.ArgumentList.Add(arg);
            using var cli=Process.Start(start);
            var stdout=cli.StandardOutput.ReadToEndAsync();
            var stderr=cli.StandardError.ReadToEndAsync();
            try { await cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            catch { cli.Kill(true); throw; }
            var output=(await stdout+await stderr).Replace(pg.Password,"[redacted]");
            Assert.True(cli.ExitCode==0,output);
            Assert.True(File.Exists(pending.ArchiveFilename),output);
            Assert.False(File.Exists(file));
            Assert.Null(state.TryRead());
            Assert.Equal(1,await con.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid='solo-btc'"));
            Assert.Equal(1,await con.ExecuteScalarAsync<int>("SELECT count(*) FROM share_recovery_imports WHERE filehash=@FileHash",pending));
        }
        finally {dir.Delete(true);}
    }

    private static async Task CheckPartialBeamLedgerAsync(bool renameDuringDebit=false,bool aclDuringDebit=false)
    {
        await using var db=await Database.Create();
        await db.SetPaused(false);
        var ledger=await db.Admin.ExecuteScalarAsync<string>("SELECT "+BalanceRepository.BeamBalanceLedger);
        const string id="partial-ledger";
        const string marker="beam-released-v1:fixture";
        var factory=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString){SearchPath="overlay,public"}.ConnectionString);
        await using var lease=new PostgresPayoutManagerLease(factory);
        Assert.True(await lease.TryAcquireAsync(default)); // Install the overlay on a running wallet.
        await db.Admin.ExecuteAsync($@"CREATE SCHEMA overlay; CREATE TABLE overlay.shares (LIKE public.shares);
            GRANT USAGE ON SCHEMA overlay TO {db.AppRole}; GRANT SELECT ON overlay.shares TO {db.AppRole};
            INSERT INTO public.blocks(poolid,blockheight,networkdifficulty,status,transactionconfirmationdata,miner,reward,created)
            VALUES(@id,1,1,'confirmed',@marker,'finder',1,now());
            INSERT INTO public.beam_proof_claims(poolid,proofkey,claimkey,outcomes,blockid)
            SELECT @id,'proof','claim',3,id FROM public.blocks WHERE poolid=@id;
            INSERT INTO miningcore_beam_control.holds VALUES('public',@id,'proof','claim');
            INSERT INTO miningcore_beam_control.decisions SELECT 'public',@id,'proof','claim',2,
                jsonb_build_object('blockid',id,'previous_marker',CAST(@marker AS text)) FROM public.blocks WHERE poolid=@id;
            INSERT INTO public.shares(poolid,blockheight,miner,difficulty,networkdifficulty,created,ipaddress,beamproof)
            VALUES(@id,1,'finder',1,1,now(),'','proof')",new {id,marker});
        using var remote=await factory.OpenConnectionAsync();
        Assert.Equal(0,await remote.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id",new {id}));
        Assert.Equal(1,await remote.ExecuteScalarAsync<int>("SELECT count(*) FROM public.shares WHERE poolid=@id",new {id}));
        await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureBeamControlPrivilegesAsync(factory));
        Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(id,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new {id}));
        var report=(await File.ReadAllTextAsync(PostgresTestScripts.OperatorPathFor("report-beam-holds.sql"))).Replace("\\set ON_ERROR_STOP on","");
        var mismatch=await Assert.ThrowsAsync<PostgresException>(()=>remote.QueryAsync<string>(report));
        Assert.Contains("ledger identity",mismatch.MessageText);
        await remote.ExecuteAsync("ROLLBACK");
        await db.Admin.ExecuteAsync("DROP TABLE overlay.shares");
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var recovery=new ShareRepository(mapper);
        var original=await recovery.GetRecoveryLedgerAsync(remote,true,default);
        await db.Admin.ExecuteAsync($@"CREATE TABLE overlay.share_recovery_imports (LIKE public.share_recovery_imports INCLUDING ALL);
            GRANT ALL ON overlay.share_recovery_imports TO {db.AppRole};
            INSERT INTO overlay.share_recovery_imports(filehash,filename,recordcount,created) VALUES('fixture','mixed',2,now())");
        Assert.False(await recovery.HasMatchingRecoveryImportAsync(remote,"fixture","mixed",2,default,original));
        await Assert.ThrowsAsync<InvalidDataException>(()=>factory.RunTx((c,t)=>recovery.TryRegisterRecoveryImportAsync(c,t,"fixture","mixed",2,default,original)));
        var journalDir=Directory.CreateTempSubdirectory("mixed-manifest-");
        try
        {
            var cfg=new ClusterConfig {Pools=[new PoolConfig {Id="journal-beam",Template=new BeamCoinTemplate()},
                    new PoolConfig {Id="journal-btc",Template=new BitcoinTemplate()}],
                ShareRecoveryFile=Path.Combine(journalDir.FullName,"shares.txt"),
                ShareRecoveryStateDirectory=Path.Combine(journalDir.FullName,"state")};
            using var recorder=new ShareRecorder(factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),recovery,blocks,cfg,new MessageBus());
            // Reserve on the genuine ledger before redirecting the import connection.
            await db.Admin.ExecuteAsync("ALTER TABLE overlay.share_recovery_imports RENAME TO copied_manifest");
            await recorder.WriteRecoveryJournalAsync(cfg.Pools.Select(p=>new Miningcore.Blockchain.Share {
                PoolId=p.Id,BlockHeight=1,Miner="fixture",IpAddress="",Created=DateTime.UtcNow,Difficulty=1,NetworkDifficulty=1}).ToArray());
            await db.Admin.ExecuteAsync($"REVOKE INSERT ON public.share_recovery_imports FROM {db.AppRole}");
            await Assert.ThrowsAsync<PostgresException>(()=>recorder.RecoverSharesAsync(cfg.ShareRecoveryFile));
            await db.Admin.ExecuteAsync($@"GRANT INSERT ON public.share_recovery_imports TO {db.AppRole};
                ALTER TABLE overlay.copied_manifest RENAME TO share_recovery_imports");
            var importMarker=new ShareRecoveryImportState(cfg.ShareRecoveryFile,cfg.ShareRecoveryStateDirectory).TryRead();
            Assert.NotNull(importMarker);
            await db.Admin.ExecuteAsync(@"INSERT INTO overlay.share_recovery_imports VALUES(@FileHash,'shares.txt',2,now())",importMarker);
            await Assert.ThrowsAsync<InvalidDataException>(()=>recorder.RecoverSharesAsync(cfg.ShareRecoveryFile));
            await db.Admin.ExecuteAsync($@"CREATE TABLE overlay.shares (LIKE public.shares);
                CREATE TABLE overlay.beam_proof_claims (LIKE public.beam_proof_claims);
                GRANT SELECT ON overlay.shares,overlay.beam_proof_claims TO {db.AppRole}");
            Assert.NotNull(importMarker.Ledger);
            await Assert.ThrowsAsync<InvalidDataException>(()=>recorder.RecoverSharesAsync(cfg.ShareRecoveryFile));
            // Even another independently registered destination cannot authenticate the original marker.
            await db.Admin.ExecuteAsync("INSERT INTO miningcore_beam_control.ledgers VALUES('overlay','overlay.beam_proof_claims'::regclass)");
            Assert.False(await recovery.HasMatchingRecoveryImportAsync(remote,importMarker.FileHash,"shares.txt",2,default,importMarker.Ledger));
            await Assert.ThrowsAsync<InvalidDataException>(()=>recorder.RecoverSharesAsync(cfg.ShareRecoveryFile));
            Assert.True(File.Exists(cfg.ShareRecoveryFile));
            Assert.Equal(importMarker,new ShareRecoveryImportState(cfg.ShareRecoveryFile,cfg.ShareRecoveryStateDirectory).TryRead());
            Assert.False(File.Exists(importMarker.ArchiveFilename));
            await db.Admin.ExecuteAsync("DELETE FROM miningcore_beam_control.ledgers WHERE ledger='overlay'; DROP TABLE overlay.shares,overlay.beam_proof_claims");
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM public.shares WHERE poolid IN ('journal-beam','journal-btc')"));
            await db.Admin.ExecuteAsync("ALTER TABLE overlay.share_recovery_imports RENAME TO copied_manifest");
            Assert.Equal(importMarker.ArchiveFilename,await recorder.RecoverSharesAsync(cfg.ShareRecoveryFile));
            Assert.True(File.Exists(importMarker.ArchiveFilename));
            Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM public.shares WHERE poolid IN ('journal-beam','journal-btc')"));
            await db.Admin.ExecuteAsync("ALTER TABLE overlay.copied_manifest RENAME TO share_recovery_imports");
        }
        finally {journalDir.Delete(true);}
        await db.Admin.ExecuteAsync("DROP TABLE overlay.share_recovery_imports");
        foreach(var name in new[]{"beam_journal_receipts","beam_receipt_windows","beam_receipt_gate"})
        {
            await db.Admin.ExecuteAsync($"CREATE TABLE overlay.{name} (LIKE public.{name}); GRANT ALL ON overlay.{name} TO {db.AppRole}");
            await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureBeamControlPrivilegesAsync(factory));
            await Assert.ThrowsAsync<LedgerVerificationException>(()=>factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,id,"overlay","fixture",null)));
            Assert.Equal(0,await remote.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE receipt='overlay'"));
            Assert.Equal("conflicting-node-outcomes",(await blocks.GetBeamSettlementBlockerAsync(remote,null,
                new Block {PoolId=id+"-clean",BlockHeight=2},true,false,false,null))?.Reason);
            await db.Admin.ExecuteAsync($"DROP TABLE overlay.{name}");
        }
        // The held ledger supplies balances; the actual lease connection reads
        // a different, clear registered ledger for exactly the same pool ID.
        const string shared="same-pool";
        await db.Admin.ExecuteAsync($"CREATE SCHEMA liabilities; GRANT USAGE ON SCHEMA liabilities TO {db.AppRole}");
        foreach(var name in new[]{"balances","miner_settings","balance_changes","payments","payment_batches","beam_proof_claims","blocks","shares","beam_journal_receipts","beam_receipt_windows","beam_receipt_gate"})
            await db.Admin.ExecuteAsync($"CREATE TABLE liabilities.{name} (LIKE public.{name} INCLUDING DEFAULTS); GRANT SELECT ON liabilities.{name} TO {db.AppRole}");
        await db.Admin.ExecuteAsync(@"INSERT INTO miningcore_beam_control.ledgers VALUES('liabilities','liabilities.beam_proof_claims'::regclass);
            INSERT INTO miningcore_beam_control.holds VALUES('liabilities',@shared,'proof','claim');
            INSERT INTO liabilities.balances(poolid,address,amount,created,updated) VALUES(@shared,'liability-recipient',3,now(),now())",new {shared});
        var source=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString){SearchPath="liabilities,public"}.ConnectionString);
        var balances=new BalanceRepository(mapper);
        using var selected=await source.OpenConnectionAsync();
        var snapshot=await balances.GetBeamBalancesOverThresholdAsync(selected,shared,1);
        Assert.Single(snapshot.Balances);
        Assert.NotNull(snapshot.Ledger);
        Assert.NotEqual(ledger,snapshot.Ledger);
        Assert.True(await blocks.HasBeamOutcomeConflictAsync(selected,null,shared));
        Assert.False(await blocks.HasBeamOutcomeConflictAsync(remote,null,shared));
        using var services=new ContainerBuilder().Build();
        var manager=new PayoutManager(services,source,blocks,new ShareRepository(mapper),balances,
            new ClusterConfig {PaymentProcessing=new ClusterPaymentProcessingConfig()},new MessageBus(),lease,new ProcessStatus());
        var config=new PoolConfig {Id=shared,Template=new BeamCoinTemplate {Symbol="BEAM"},PaymentProcessing=new PoolPaymentProcessingConfig {MinimumPayment=1}};
        var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(config);
        var handler=Substitute.For<IPayoutHandler>();
        await Assert.ThrowsAsync<InvalidDataException>(()=>manager.PayoutPoolBalancesAsync(pool,config,handler,default));
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@shared",new {shared}));
        // Change resolution after the recorder has pinned storage but before it writes.
        using(var tx=remote.BeginTransaction())
        {
            await BlockRepository.RequireBeamStorageAsync(remote,tx);
            await db.Admin.ExecuteAsync($"CREATE TABLE overlay.beam_journal_receipts (LIKE public.beam_journal_receipts INCLUDING ALL); GRANT ALL ON overlay.beam_journal_receipts TO {db.AppRole}");
            await blocks.FenceBeamJournalAsync(remote,tx,id,"interleaved","fixture",null);
            tx.Commit();
        }
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM public.beam_journal_receipts WHERE receipt='interleaved'"));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM overlay.beam_journal_receipts"));
        await db.Admin.ExecuteAsync("DROP TABLE overlay.beam_journal_receipts");

        var boundManager=new PayoutManager(services,factory,blocks,new ShareRepository(mapper),balances,
            new ClusterConfig {PaymentProcessing=new ClusterPaymentProcessingConfig()},new MessageBus(),lease,new ProcessStatus());
        await db.Admin.ExecuteAsync($@"INSERT INTO beam_receipt_gate(poolid) VALUES(@shared) ON CONFLICT DO NOTHING;
            INSERT INTO beam_receipt_windows(poolid,height,revision,allocatedmarker) VALUES(@shared,777,1,'held');
            ALTER TABLE public.beam_receipt_windows RENAME TO witnessed_windows;
            CREATE TABLE public.beam_receipt_windows (LIKE public.witnessed_windows INCLUDING ALL);
            GRANT ALL ON public.beam_receipt_windows TO {db.AppRole}",new {shared});
        Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(shared,new string('d',64)){
            CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>boundManager.PayoutPoolBalancesAsync(pool,config,handler,default));
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@shared",new {shared}));
        await db.Admin.ExecuteAsync(@"DROP TABLE public.beam_receipt_windows; ALTER TABLE public.witnessed_windows RENAME TO beam_receipt_windows;
            DELETE FROM beam_receipt_windows WHERE poolid=@shared AND height=777",new {shared});
        await db.Admin.ExecuteAsync($@"ALTER TABLE public.balances RENAME TO original_balances;
            CREATE TABLE public.balances (LIKE public.original_balances INCLUDING ALL);
            GRANT SELECT ON public.balances TO {db.AppRole};
            INSERT INTO public.balances(poolid,address,amount,created,updated) VALUES(@shared,'stale-recipient',100,now(),now())",new {shared});
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>boundManager.PayoutPoolBalancesAsync(pool,config,handler,default));
        await handler.DidNotReceiveWithAnyArgs().PayoutAsync(default,default,default);
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@shared",new {shared}));
        await db.Admin.ExecuteAsync("DROP TABLE public.balances; ALTER TABLE public.original_balances RENAME TO balances");
        await db.Admin.ExecuteAsync($@"ALTER TABLE public.shares RENAME TO original_probe_shares;
            CREATE TABLE public.shares (LIKE public.original_probe_shares INCLUDING ALL); GRANT ALL ON public.shares TO {db.AppRole}");
        await Miningcore.Tests.Blockchain.Beam.BeamLoginReadinessTests.CheckPinnedRecoveryProbeAsync(PgConnectionFactory.ForPayout(factory),
            ()=>db.Admin.ExecuteAsync("DROP TABLE public.shares; ALTER TABLE public.original_probe_shares RENAME TO shares"));
        await db.Admin.ExecuteAsync(@"INSERT INTO public.balances(poolid,address,amount,created,updated) VALUES(@shared,'worker',3,now(),now());
            INSERT INTO public.blocks(poolid,blockheight,networkdifficulty,status,transactionconfirmationdata,created)
            VALUES(@shared,2,1,'pending','2',now())",new {shared});
        async Task ShadowBalances() => await db.Admin.ExecuteAsync($"CREATE TABLE overlay.balances (LIKE public.balances INCLUDING ALL); GRANT ALL ON overlay.balances TO {db.AppRole}");
        await ShadowBalances();
        var candidate=new Block {PoolId=shared,BlockHeight=2,Status=BlockStatus.Confirmed};
        await Assert.ThrowsAsync<LedgerVerificationException>(()=>boundManager.RunBlockUpdateTransactionAsync(config,candidate,
            (_,_)=>throw new InvalidOperationException("allocation should not start")));
        Assert.Equal("pending",await db.Admin.ExecuteScalarAsync<string>("SELECT status FROM blocks WHERE poolid=@shared",new {shared}));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM overlay.balances"));
        await db.Admin.ExecuteAsync("DROP TABLE overlay.balances");

        // A conclusive wallet receipt is not a conclusive debit. The real
        // handler must leave the batch outstanding if its new connection differs.
        var payments=new PaymentRepository(mapper);
        IPaymentRepository testedPayments=payments;
        var debitAttempts=0;
        if(renameDuringDebit || aclDuringDebit)
        {
            var proxy=Substitute.For<IPaymentRepository>();
            proxy.TryBeginPaymentBatchAsync(default,default,default,default,default).ReturnsForAnyArgs(async call=>{
                // Change only namespace metadata after binding, without touching any money.
                // Even returning to the same spelling must not hide an intervening replacement.
                debitAttempts++;
                if(renameDuringDebit)
                    await db.Admin.ExecuteAsync("ALTER SCHEMA public RENAME TO debit_ledger; ALTER SCHEMA debit_ledger RENAME TO public");
                else if(debitAttempts==1)
                    await db.Admin.ExecuteAsync($"GRANT USAGE ON SCHEMA public TO {db.OperatorRole}");
                return await payments.TryBeginPaymentBatchAsync(call.ArgAt<IDbConnection>(0),call.ArgAt<IDbTransaction>(1),
                    call.ArgAt<string>(2),call.ArgAt<string>(3),call.ArgAt<DateTime>(4));
            });
            proxy.InsertAsync(default,default,default).ReturnsForAnyArgs(call=>payments.InsertAsync(
                call.ArgAt<IDbConnection>(0),call.ArgAt<IDbTransaction>(1),call.ArgAt<Payment>(2)));
            testedPayments=proxy;
        }
        var real=new Blockchain.BeamPayoutHandlerTests.TestBeamPayoutHandler(services,factory,mapper,new ShareRepository(mapper),
            blocks,balances,testedPayments,new StandardClock(),Substitute.For<System.Net.Http.IHttpClientFactory>(),new MessageBus());
        real.Configure(config);
        if(aclDuringDebit)
            await db.Admin.ExecuteAsync("UPDATE balances SET amount=3.000000019999 WHERE poolid=@shared",new {shared});
        real.EnqueueSubmission(async (request,_)=>{
            if(aclDuringDebit) Assert.Equal(300000001UL, request.Value);
            if(!renameDuringDebit && !aclDuringDebit) await ShadowBalances();
            return new RpcResponse<SendTransactionResponse>(new SendTransactionResponse {TxId="fixture-wallet-receipt"});
        });
        var sender=Substitute.For<IPayoutHandler>();
        sender.PayoutAsync(pool,Arg.Any<Balance[]>(),Arg.Any<CancellationToken>()).Returns(c=>real.RunBalancesAsync(c.Arg<CancellationToken>(),c.Arg<Balance[]>()));
        if(aclDuringDebit)
        {
            await boundManager.PayoutPoolBalancesAsync(pool,config,sender,default);
            Assert.Equal(2,debitAttempts);
            Assert.Equal(1,real.SubmissionCalls);
            Assert.Equal(0.000000009999m,await balances.GetBalanceAsync(db.Admin,shared,"worker"));
            Assert.Equal(3.00000001m,await db.Admin.QuerySingleAsync<decimal>("SELECT amount FROM payments WHERE poolid=@shared",new {shared}));
            var digest=WalletPayoutBatch.Create(shared,[new Balance {PoolId=shared, Address="worker", Amount=3.00000001m}]).Digest;
            Assert.Equal(digest,await db.Admin.QuerySingleAsync<string>("SELECT payout_digest FROM miningcore_payout_control.batches WHERE pool_id=@shared",new {shared}));
            await boundManager.PayoutPoolBalancesAsync(pool,config,sender,default);
            Assert.Equal(1,real.SubmissionCalls);
            Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM public.payments WHERE poolid=@shared",new {shared}));
            Assert.True(await db.Admin.ExecuteScalarAsync<bool>(@"SELECT count(*)=1 AND count(completed)=1
                FROM miningcore_payout_control.batches WHERE pool_id=@shared",new {shared}));
            return;
        }
        var uncertain=await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(()=>boundManager.PayoutPoolBalancesAsync(pool,config,sender,default));
        if(renameDuringDebit) Assert.Contains("namespace changed before commit",uncertain.GetBaseException().Message);
        Assert.Equal(1,real.SubmissionCalls);
        Assert.Equal(3m,await balances.GetBalanceAsync(db.Admin,shared,"worker"));
        if(!renameDuringDebit) Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM overlay.balances"));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM public.payment_batches WHERE poolid=@shared",new {shared}));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM public.payments WHERE poolid=@shared",new {shared}));
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@shared AND completed IS NULL",new {shared}));
    }

    private static async Task CheckBeamDecisionCasesAsync(Database db,BlockRepository blocks,string resolver,PostgresPayoutManagerLease lease)
    {
        using var runtime=await db.Factory.OpenConnectionAsync();
        var ledger=await runtime.ExecuteScalarAsync<string>("SELECT "+BalanceRepository.BeamBalanceLedger);
        await Program.EnsureBeamControlPrivilegesAsync(db.Factory);
        var rounded=new PgConnectionFactory(new NpgsqlConnectionStringBuilder(db.ConnectionString){Options="-c extra_float_digits=0"}.ConnectionString);
        Assert.Contains("extra_float_digits",(await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureBeamControlPrivilegesAsync(rounded))).Message);
        await db.Admin.ExecuteAsync($"REVOKE EXECUTE ON FUNCTION {BlockRepository.BeamValidator} FROM {db.AppRole}");
        await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureBeamControlPrivilegesAsync(db.Factory));
        await db.Admin.ExecuteAsync($"GRANT EXECUTE ON FUNCTION {BlockRepository.BeamValidator} TO {db.AppRole}");
        await Program.EnsureBeamControlPrivilegesAsync(db.Factory);
        var report=(await File.ReadAllTextAsync(PostgresTestScripts.OperatorPathFor("report-beam-holds.sql"))).Replace("\\set ON_ERROR_STOP on","");
        var migration=(await File.ReadAllTextAsync(PostgresTestScripts.PathFor("add_beam_receipts.sql"))).Replace("\\set ON_ERROR_STOP on","");
        foreach(var privilege in new[]{"TRIGGER","UPDATE"})
        {
            await db.Admin.ExecuteAsync($"GRANT {privilege} ON miningcore_beam_control.decisions TO {db.AppRole}");
            var unsafeRole=await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureBeamControlPrivilegesAsync(db.Factory));
            Assert.Contains("Unsafe or missing Beam control privileges",unsafeRole.Message);
            await db.Admin.ExecuteAsync($"REVOKE {privilege} ON miningcore_beam_control.decisions FROM {db.AppRole}");
        }
        await db.Admin.ExecuteAsync("CREATE SCHEMA other_ledger; CREATE TABLE other_ledger.beam_proof_claims(id integer)");
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>runtime.ExecuteAsync(
            "INSERT INTO miningcore_beam_control.holds VALUES('other_ledger','pool','proof','claim')"))).SqlState);
        using var services=new ContainerBuilder().Build();
        async Task Mature(PoolConfig cfg, long height, IPayoutScheme scheme)
        {
            var balances=new BalanceRepository(AutoMapperFactory.CreateMapper());
            var manager=new PayoutManager(services,db.Factory,blocks,new ShareRepository(AutoMapperFactory.CreateMapper()),balances,
                new ClusterConfig {PaymentProcessing=new ClusterPaymentProcessingConfig()},new MessageBus(),lease,new ProcessStatus());
            var pool=Substitute.For<IMiningPool>(); pool.Config.Returns(cfg);
            var handler=Substitute.For<IPayoutHandler>();
            handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c=>c.Arg<double>());
            handler.UpdateBlockRewardBalancesAsync(Arg.Any<IDbConnection>(),Arg.Any<IDbTransaction>(),pool,Arg.Any<Block>(),Arg.Any<CancellationToken>())
                .Returns(c=>Task.FromResult(c.Arg<Block>().Reward));
            var block=(await blocks.GetPendingBlocksForPoolAsync(runtime,cfg.Id)).Single(b=>b.BlockHeight==(ulong)height);
            var hash=new string('a',64);
            Assert.True(await BeamPayoutHandler.ClassifyCandidateAsync(block,1000,
                new GetBlockHeaderResponse {Height=block.BlockHeight,BlockHash=hash,Pow=block.Hash+"00000000"},
                ()=>Task.FromResult(new GetBlockResponse {Height=block.BlockHeight,Hash=hash,Subsidy=100000000})));
            await manager.RunBlockUpdateTransactionAsync(cfg,block,(c,t)=>manager.ApplyConfirmedBlockAsync(c,t,pool,block,handler,scheme,default));
        }
        foreach(var statement in new[]{"UPDATE miningcore_beam_control.decisions SET resolution=2",
                    "DELETE FROM miningcore_beam_control.decisions","UPDATE miningcore_beam_control.decisions SET resolutionaudit='{}'",
                    "DELETE FROM miningcore_beam_control.holds","TRUNCATE miningcore_beam_control.holds"})
            Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>runtime.ExecuteAsync(statement))).SqlState);
        foreach(var originalFirst in new[]{true,false})
        foreach(var accepted in new[]{true,false})
        {
            var id=$"order-{originalFirst}-{accepted}";
            var cfg=new PoolConfig {Id=id,Template=new BeamCoinTemplate(),PaymentProcessing=new PoolPaymentProcessingConfig {PayoutScheme=PayoutScheme.PROP}};
            var record=new Miningcore.Blockchain.Share {PoolId=id,Miner="finder",IpAddress="",Created=DateTime.UtcNow,BlockHeight=75,
                Difficulty=2,NetworkDifficulty=4,IsBlockCandidate=true,BlockHash=new string('a',BeamConstants.NonceSize+BeamConstants.SolutionSize),
                TransactionConfirmationData="75",BlockType=BeamConstants.UncertainBlockType};
            var mapper=AutoMapperFactory.CreateMapper();
            var claim=mapper.Map<Block>(record);
            claim.TransactionConfirmationData=BeamDeferredCredit.Accepted(record.BlockHash,record.Difficulty);
            using var recorder=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),new ShareRepository(mapper),blocks,
                new ClusterConfig {Pools=[cfg]},new MessageBus());
            await db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,id,"original","original",claim));
            if(originalFirst) await recorder.PersistSharesAsync([record]);
            await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,claim,"original",true));
            await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,claim,"original",false));
            if(!originalFirst) await recorder.PersistSharesAsync([record]);
            Task<double> Weight()=>db.Admin.ExecuteScalarAsync<double>("SELECT coalesce(sum(difficulty),0) FROM shares WHERE poolid=@id AND beamproof=@proof",
                new {id,proof=BeamDeferredCredit.ProofKey(75,record.BlockHash)});
            Assert.Equal(originalFirst ? 2d : 0d,await Weight());
            // Legacy unbound conflict: exact retained proof, original already imported.
            await db.Admin.ExecuteAsync("UPDATE beam_proof_claims SET blockid=NULL WHERE poolid=@id",new {id});
            await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,status,type,transactionconfirmationdata,
                miner,reward,source,hash,created) SELECT poolid,blockheight,networkdifficulty,'quarantined','beam-submission-uncertain',
                transactionconfirmationdata,miner,0,source,hash,created FROM blocks WHERE poolid=@id",new {id});
            async Task Decide(string fault=null,bool commit=false)
            {
                await using var tx=await db.Admin.BeginTransactionAsync();
                await db.Admin.ExecuteAsync(@"SET LOCAL search_path=pg_catalog;
                    SELECT set_config('beam_case.database',current_database(),true),set_config('beam_case.pool',c.poolid,true),
                    set_config('beam_case.proof',c.proofkey,true),set_config('beam_case.claim',c.claimkey,true),
                    set_config('beam_case.block_id',b.id::text,true),set_config('beam_case.case_id',gen_random_uuid()::text,true),
                    set_config('beam_case.evidence_sha256',repeat('a',64),true),set_config('beam_case.decision',@decision,true),
                    set_config('beam_case.original_claim',@original,true),
                    set_config('beam_case.proof_hex',@raw,true),set_config('beam_case.weight_text','2',true),
                    set_config('beam_case.ledger_review','all origins, balances and wallet batches reconciled',true)
                    FROM public.beam_proof_claims c JOIN public.blocks b USING(poolid) WHERE c.poolid=@id ORDER BY b.id LIMIT 1",
                    new {id,raw=record.BlockHash,decision=accepted ? "accepted":"rejected",original=Newtonsoft.Json.JsonConvert.SerializeObject(
                        new object[]{claim.Miner,claim.Source,claim.Created.Ticks/10,claim.NetworkDifficulty,claim.TransactionConfirmationData})},tx);
                if(fault!=null) await db.Admin.ExecuteAsync(fault,new {id},tx);
                await db.Admin.ExecuteAsync(resolver,transaction:tx);
                if(commit) await tx.CommitAsync(); else await tx.RollbackAsync();
            }
            foreach(var fault in new[]{"SET LOCAL beam_case.database='other'","SET LOCAL beam_case.evidence_sha256='LOWERCASE_SHA256'",
                        "SET LOCAL beam_case.case_id='CASE_UUID'","SET LOCAL beam_case.original_claim='[]'",@"INSERT INTO miningcore_payout_control.batches
                        (batch_id,owner_id,generation,pool_id,payout_digest) VALUES(gen_random_uuid(),gen_random_uuid(),1,@id,repeat('e',64))"})
                await Assert.ThrowsAsync<PostgresException>(()=>Decide(fault));
            using(var lockTx=runtime.BeginTransaction())
            {
                await runtime.ExecuteAsync("SELECT pg_advisory_xact_lock(1111834958,hashtext(@id))",new {id},lockTx);
                await Assert.ThrowsAsync<PostgresException>(()=>Decide());
                lockTx.Rollback();
            }
            await db.Admin.ExecuteAsync(@"INSERT INTO beam_journal_receipts(poolid,receipt,record,proofkey,claimkey)
                SELECT poolid,'rival','unmaterialized',proofkey,'second claimant' FROM beam_proof_claims WHERE poolid=@id",new {id});
            await Assert.ThrowsAsync<PostgresException>(()=>Decide());
            Assert.True(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
            Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(id,new string('d',64)) { CheckBeamOutcomes=true,BeamBalanceLedger=ledger }));
            Assert.Equal(1,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE poolid=@id AND receipt='rival'",new {id}));
            await db.Admin.ExecuteAsync("DELETE FROM beam_journal_receipts WHERE poolid=@id AND receipt='rival'",new {id});
            await Assert.ThrowsAsync<PostgresException>(()=>Decide($"ALTER ROLE {db.OwnerRole} CREATEDB"));
            if(originalFirst)
            {
                foreach(var corruption in new[]{"UPDATE public.shares SET difficulty=3 WHERE poolid=@id",
                    "UPDATE public.shares SET miner='wrong' WHERE poolid=@id","INSERT INTO public.shares SELECT * FROM public.shares WHERE poolid=@id"})
                    Assert.Contains("repair not verified",(await Assert.ThrowsAsync<PostgresException>(()=>Decide(corruption))).MessageText);
            }
            else
            {
                foreach(var fault in new[]{"UPDATE public.beam_proof_claims SET blockid=(SELECT min(id) FROM public.blocks WHERE poolid=@id),withheldweight=1 WHERE poolid=@id",
                    "SET LOCAL beam_case.weight_text='1'","SET LOCAL beam_case.proof_hex='00'"})
                    await Assert.ThrowsAsync<PostgresException>(()=>Decide(fault));
                Assert.Equal(0d,await Weight());
                Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_beam_control.decisions WHERE poolid=@id",new {id}));
            }
            // In a rollback-only fixture, model DML that reports no SQL error
            // but leaves the requested repair incomplete. No privileged trigger.
            foreach(var relation in originalFirst ? new[]{"blocks"} : new[]{"blocks","shares"})
            {
                var verb=relation=="blocks" ? "DELETE" : "INSERT";
                var suppressed=await Assert.ThrowsAsync<PostgresException>(()=>Decide($@"CREATE FUNCTION pg_temp.skip_fixture_row()
                    RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$;
                    CREATE TRIGGER skip_fixture_row BEFORE {verb} ON public.{relation} FOR EACH ROW EXECUTE FUNCTION pg_temp.skip_fixture_row()"));
                Assert.Contains("repair not verified",suppressed.MessageText);
                Assert.True(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
            }
            await Assert.ThrowsAsync<PostgresException>(()=>Decide("UPDATE public.blocks SET miner='other' WHERE poolid=@id AND id=(SELECT max(id) FROM public.blocks WHERE poolid=@id)"));
            await db.Admin.ExecuteAsync(@"CREATE OR REPLACE FUNCTION public.beam_check_actor() RETURNS trigger LANGUAGE plpgsql
                AS $$ BEGIN IF current_user<>(SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid='public.shares'::regclass)
                    THEN RAISE EXCEPTION 'Unexpected reconciliation role: %',current_user; END IF; RETURN OLD; END $$;
                CREATE TRIGGER check_actor BEFORE DELETE ON public.blocks FOR EACH ROW EXECUTE FUNCTION public.beam_check_actor()");
            await db.Admin.ExecuteAsync(@"INSERT INTO beam_journal_receipts(poolid,receipt,record,proofkey,claimkey,observed,accepted)
                SELECT poolid,'unmaterialized-copy','original',proofkey,claimkey,now(),true FROM beam_proof_claims WHERE poolid=@id",new {id});
            await Decide(); // rollback includes binding and any restored weight
            Assert.Equal(originalFirst ? 2d : 0d,await Weight());
            if(originalFirst && accepted)
            {
                // Post-import state of an overturned rejection. The wallet stays
                // fenced until this unpaid orphan goes through the normal resolver.
                await db.Admin.ExecuteAsync(@"UPDATE beam_proof_claims SET blockid=(SELECT min(id) FROM blocks WHERE poolid=@id)
                    WHERE poolid=@id; UPDATE blocks SET status='orphaned' WHERE id=(SELECT min(id) FROM blocks WHERE poolid=@id)",new {id});
                Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(id,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
            }
            await Decide(commit:true);
            if(originalFirst && accepted)
            {
                var parallelSetting=await runtime.ExecuteScalarAsync<bool>("SELECT current_setting('server_version_num')::int>=160000")
                    ? "debug_parallel_query" : "force_parallel_mode";
                await runtime.ExecuteAsync("SET "+parallelSetting+"=on");
                try
                {
                    Assert.False(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
                    Assert.False(await blocks.IsBeamProofDisputedAsync(runtime,null,claim));
                    Assert.DoesNotContain(id,await runtime.QueryAsync<string>(report));
                }
                finally { await runtime.ExecuteAsync("RESET "+parallelSetting); }
            }
            await db.Admin.ExecuteAsync("DROP TRIGGER check_actor ON public.blocks");
            Assert.Equal(1,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE poolid=@id AND receipt='unmaterialized-copy'",new {id}));
            Assert.Equal(2d,await Weight());
            Assert.Equal(accepted ? "pending":"orphaned",await runtime.ExecuteScalarAsync<string>("SELECT status FROM blocks WHERE poolid=@id",new {id}));
            {
                Assert.False(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
                foreach(var corrupt in new[]{
                    "UPDATE shares SET difficulty=difficulty+1 WHERE poolid=@id",
                    "UPDATE shares SET miner='wrong-finder' WHERE poolid=@id",
                    "INSERT INTO shares SELECT s.* FROM shares s WHERE poolid=@id",
                    "UPDATE blocks SET miner='incorrect-solo-finder' WHERE poolid=@id",
                    "UPDATE blocks SET transactionconfirmationdata='beam-accepted-v1:changed' WHERE poolid=@id",
                    "UPDATE blocks SET transactionconfirmationdata='' WHERE poolid=@id"}.Concat(accepted ? Array.Empty<string>() :
                    new[]{"UPDATE blocks SET status='confirmed' WHERE poolid=@id"}))
                {
                    // The remote lease and the report must see committed fixture state.
                    const string backup="CREATE TEMP TABLE saved_credit AS TABLE public.shares WITH NO DATA";
                    await db.Admin.ExecuteAsync(backup+"; INSERT INTO saved_credit SELECT * FROM shares WHERE poolid=@id",new {id});
                    await runtime.ExecuteAsync(corrupt,new {id});
                    Assert.True(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
                    Assert.Contains(id,await runtime.QueryAsync<string>(report));
                    Assert.Equal("conflicting-node-outcomes",(await blocks.GetBeamSettlementBlockerAsync(runtime,null,claim,false,true,false,null))?.Reason);
                    Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(id,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
                    Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new {id}));
                    var invalid=await Assert.ThrowsAsync<PostgresException>(()=>db.Admin.ExecuteAsync($"SET ROLE {db.OwnerRole};\n"+migration));
                    Assert.Equal("55000",invalid.SqlState);
                    await db.Admin.ExecuteAsync("ROLLBACK; RESET ROLE");
                    await db.Admin.ExecuteAsync(@"DELETE FROM shares WHERE poolid=@id; INSERT INTO shares SELECT * FROM saved_credit;
                        DROP TABLE saved_credit; UPDATE blocks SET transactionconfirmationdata=@marker,miner=@Miner,status=@status WHERE poolid=@id",
                        new {id,marker=claim.TransactionConfirmationData,claim.Miner,status=accepted ? "pending":"orphaned"});
                }
            }
            var balances=new BalanceRepository(mapper);
            var scheme=new PROPPaymentScheme(db.Factory,new ShareRepository(mapper),blocks,balances);
            await recorder.PersistSharesAsync([record]); // normal original import, then acknowledge its inbox entry
            await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,id,"unmaterialized-copy"));
            await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,id,"original"));
            if(accepted) await Mature(cfg,75,scheme);
            var winner=new Block {PoolId=id,BlockHeight=76,Created=record.Created.AddMinutes(1),Miner=record.Miner,
                Hash=new string('b',record.BlockHash.Length),TransactionConfirmationData="76",NetworkDifficulty=4,Status=BlockStatus.Pending};
            await blocks.InsertAsync(db.Admin,null,winner);
            if(accepted) await runtime.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,created,ipaddress)
                VALUES(@PoolId,76,@Miner,2,4,@Created,'')",winner);
            await Mature(cfg,76,scheme);
            var expected=accepted ? 2m : 1m;
            Assert.True(expected==await balances.GetBalanceAsync(runtime,id,record.Miner),
                await runtime.QuerySingleAsync<string>(@"SELECT @id||': '||string_agg(blockheight||'='||status,',') FROM blocks WHERE poolid=@id",new {id}));
            Assert.Equal(0d,await Weight()); // the real PROP cursor consumed it
            if(!originalFirst)
            {
                Assert.False(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
                await runtime.ExecuteAsync("UPDATE beam_proof_claims SET ordinaryposted=false,withheldweight=2 WHERE poolid=@id",new {id});
                Assert.True(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
                Assert.Contains(id,await runtime.QueryAsync<string>(report));
                Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(id,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
                Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new {id}));
                var invalid=await Assert.ThrowsAsync<PostgresException>(()=>db.Admin.ExecuteAsync($"SET ROLE {db.OwnerRole};\n"+migration));
                Assert.Equal("55000",invalid.SqlState);
                await db.Admin.ExecuteAsync("ROLLBACK; RESET ROLE");
                await runtime.ExecuteAsync("UPDATE beam_proof_claims SET ordinaryposted=true,withheldweight=NULL WHERE poolid=@id",new {id});
                Assert.False(await blocks.HasBeamOutcomeConflictAsync(runtime,null,id));
            }
            await recorder.PersistSharesAsync([record]);
            await Assert.ThrowsAsync<PostgresException>(()=>Decide(commit:true));
            Assert.Equal(0d,await Weight());
            Assert.Equal(expected,await balances.GetBalanceAsync(runtime,id,record.Miner));
        }
        // A PPLNS window retains earlier weight. Rejecting a deferred reward
        // excludes only that proof from future allocations, not other shares
        // at the same height and not allocations that already committed.
        const string deferred="beam-deferred-resolution";
        var old=new Block {PoolId=deferred,Miner="finder",Created=DateTime.UtcNow,BlockHeight=80,
            NetworkDifficulty=4,Hash=new string('b',BeamConstants.NonceSize+BeamConstants.SolutionSize),
            Type=BeamConstants.UncertainBlockType,Status=BlockStatus.Pending,TransactionConfirmationData=BeamDeferredCredit.Encode(2)};
        await db.Factory.RunTx((c,t)=>blocks.InsertAsync(c,t,old));
        // No definitive acceptance: the first recovered reply is negative.
        var key=BeamDeferredCredit.ProofKey(old.BlockHeight,old.Hash);
        var m=AutoMapperFactory.CreateMapper();
        var bal=new BalanceRepository(m);
        var window=new PPLNSPaymentScheme(db.Factory,new ShareRepository(m),blocks,bal);
        var config=new PoolConfig {Id=deferred,Template=new BeamCoinTemplate(),PaymentProcessing=new PoolPaymentProcessingConfig
            {PayoutScheme=PayoutScheme.PPLNS,PayoutSchemeConfig=JObject.FromObject(new {factor=0.5m})}};
        // Accepted adjudication BEFORE maturity. Exercise actual PPLNS credit
        // and a second database session's wallet gate, not just valid_decision.
        var reviewed=new Block {PoolId="reviewed-deferred",Miner="finder",Created=old.Created,BlockHeight=80,
            NetworkDifficulty=4,Hash=old.Hash,Type=old.Type,Status=BlockStatus.Pending,TransactionConfirmationData=old.TransactionConfirmationData};
        var reviewedConfig=new PoolConfig {Id=reviewed.PoolId,Template=config.Template,PaymentProcessing=config.PaymentProcessing};
        await db.Factory.RunTx((c,t)=>blocks.InsertAsync(c,t,reviewed));
        foreach(var outcome in new[]{true,false})
            await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,reviewed,"test",outcome));
        await using(var tx=await db.Admin.BeginTransactionAsync())
        {
            await db.Admin.ExecuteAsync(@"SELECT set_config('beam_case.database',current_database(),true),
                set_config('beam_case.pool',poolid,true),set_config('beam_case.proof',proofkey,true),
                set_config('beam_case.claim',claimkey,true),set_config('beam_case.block_id',blockid::text,true),
                set_config('beam_case.case_id',gen_random_uuid()::text,true),set_config('beam_case.evidence_sha256',repeat('c',64),true),
                set_config('beam_case.decision','accepted',true),set_config('beam_case.proof_hex',@Hash,true),
                set_config('beam_case.original_claim',@original,true),set_config('beam_case.ledger_review','all origins, balances and wallet batches reconciled',true)
                FROM beam_proof_claims WHERE poolid=@PoolId",new {reviewed.Hash,reviewed.PoolId,original=OriginalClaim(reviewed)},tx);
            await db.Admin.ExecuteAsync(resolver,transaction:tx);
            await tx.CommitAsync();
        }
        await Mature(reviewedConfig,80,window);
        var tagParams=new {reviewed.PoolId,key,reviewed.Created};
        const string addTag=@"INSERT INTO shares(poolid,beamproof,blockheight,created,miner,difficulty,networkdifficulty,ipaddress)
            VALUES(@PoolId,@key,80,@Created,'finder',2,4,'')";
        async Task Held(decimal expected)
        {
            Assert.True(await blocks.HasBeamOutcomeConflictAsync(runtime,null,reviewed.PoolId));
            Assert.Contains(reviewed.PoolId,await runtime.QueryAsync<string>(report));
            Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(reviewed.PoolId,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
            Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@PoolId",tagParams));
            Assert.Equal(expected,await bal.GetBalanceAsync(runtime,reviewed.PoolId,"finder"));
        }
        // A decision for a deferred proof cannot authorize ordinary allocation
        // after a partial block restore, even when the proof and weight match.
        await runtime.ExecuteAsync("UPDATE blocks SET type=NULL WHERE poolid=@PoolId",tagParams);
        await Mature(reviewedConfig,80,window);
        await Held(0);
        Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId",tagParams));
        Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_receipt_windows WHERE poolid=@PoolId AND allocatedmarker IS NOT NULL",tagParams));
        await runtime.ExecuteAsync("UPDATE blocks SET type='beam-submission-uncertain',status='pending' WHERE poolid=@PoolId",tagParams);
        await runtime.ExecuteAsync(addTag,tagParams);
        await Mature(reviewedConfig,80,window);
        await Held(0);
        await runtime.ExecuteAsync("DELETE FROM shares WHERE poolid=@PoolId",tagParams);
        await Mature(reviewedConfig,80,window);
        Assert.False(await blocks.HasBeamOutcomeConflictAsync(runtime,null,reviewed.PoolId));
        Assert.Equal(1,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId",tagParams));
        await runtime.ExecuteAsync(addTag,tagParams);
        await Held(1);
        await runtime.ExecuteAsync("DELETE FROM shares WHERE poolid=@PoolId; "+addTag+"; UPDATE shares SET miner='wrong' WHERE poolid=@PoolId",tagParams);
        await Held(1);
        await runtime.ExecuteAsync("DELETE FROM shares WHERE poolid=@PoolId",tagParams);
        Assert.False(await blocks.HasBeamOutcomeConflictAsync(runtime,null,reviewed.PoolId));
        await Mature(config,80,window);
        await Mature(config,80,window);
        Assert.Equal(1m,await bal.GetBalanceAsync(runtime,deferred,"finder"));
        Assert.Equal(key,await runtime.QuerySingleAsync<string>("SELECT beamproof FROM shares WHERE poolid=@id",new {id=deferred}));
        var next=new Block {PoolId=deferred,Miner="control",Created=old.Created.AddMinutes(1),BlockHeight=81,NetworkDifficulty=4,
            Hash=new string('c',old.Hash.Length),Status=BlockStatus.Pending,TransactionConfirmationData="81"};
        await blocks.InsertAsync(db.Admin,null,next);
        await runtime.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,created,ipaddress,beamproof)
            VALUES(@PoolId,@BlockHeight,@Miner,2,4,@Created,'','another-proof')",new {next.PoolId,BlockHeight=81,next.Miner,next.Created});
        var dir=Directory.CreateTempSubdirectory("beam-negative-only-");
        try
        {
            var cluster=new ClusterConfig {Pools=[config],ShareRecoveryFile=Path.Combine(dir.FullName,"shares.txt"),
                ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
            using var recovery=new ShareRecorder(db.Factory,m,new Newtonsoft.Json.JsonSerializerSettings(),new ShareRepository(m),blocks,cluster,new MessageBus());
            var note=new Miningcore.Blockchain.Share {PoolId=deferred,Miner=old.Miner,BlockHeight=80,Created=old.Created,NetworkDifficulty=4,
                Difficulty=2,IsBlockCandidate=true,BlockOnly=true,BlockHash=old.Hash,BlockType=old.Type,
                TransactionConfirmationData=old.TransactionConfirmationData,BeamJournalOutcome=false};
            await File.WriteAllTextAsync(cluster.ShareRecoveryFile,Newtonsoft.Json.JsonConvert.SerializeObject(note)+Environment.NewLine);
            await recovery.RecoverSharesAsync(cluster.ShareRecoveryFile);
        }
        finally { dir.Delete(true); }
        Assert.Equal(2,await runtime.QuerySingleAsync<int>("SELECT outcomes FROM beam_proof_claims WHERE poolid=@id",new {id=deferred}));
        Assert.True(await blocks.HasBeamOutcomeConflictAsync(runtime,null,deferred));
        await Mature(config,81,window);
        Assert.Equal(0m,await bal.GetBalanceAsync(runtime,deferred,"control"));
        await db.Admin.ExecuteAsync("CREATE POLICY extra_visibility ON miningcore_beam_control.holds AS RESTRICTIVE FOR SELECT USING(false)");
        try
        {
            Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_beam_control.holds WHERE poolid=@id",new {id=deferred}));
            await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureBeamControlPrivilegesAsync(db.Factory));
            Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(deferred,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
            Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new {id=deferred}));
        }
        finally { await db.Admin.ExecuteAsync("DROP POLICY extra_visibility ON miningcore_beam_control.holds"); }
        var orphan=await runtime.QuerySingleAsync<long>(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,miner,created,
            status,type,reward,hash,transactionconfirmationdata) VALUES(@PoolId,80,4,@Miner,@Created,'orphaned',
            'beam-submission-uncertain',0,@Hash,@TransactionConfirmationData) RETURNING id",old);
        await runtime.ExecuteAsync(@"UPDATE beam_proof_claims SET legacysupersession=jsonb_build_object('previous',@orphan,'canonical',blockid)
            WHERE poolid=@id",new {id=deferred,orphan});
        Task<string> SnapshotOrphan()=>runtime.QuerySingleAsync<string>("SELECT to_jsonb(b)::text FROM blocks b WHERE id=@orphan",new {orphan});
        var originalOrphan=await SnapshotOrphan();
        await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,old,"replay",false));
        Assert.Equal(originalOrphan,await SnapshotOrphan());
        foreach(var fault in new[]{"wrong-binding","suppressed-delete","none"})
        {
            await using var tx=await db.Admin.BeginTransactionAsync();
            await db.Admin.ExecuteAsync(@"SET LOCAL search_path=pg_catalog;
                SELECT set_config('beam_case.database',current_database(),true),set_config('beam_case.pool',poolid,true),
                set_config('beam_case.proof',proofkey,true),set_config('beam_case.claim',claimkey,true),set_config('beam_case.block_id',blockid::text,true),
                set_config('beam_case.case_id',gen_random_uuid()::text,true),set_config('beam_case.evidence_sha256',repeat('c',64),true),
                set_config('beam_case.decision','rejected',true),set_config('beam_case.ledger_review','all origins, balances and wallet batches reconciled',true),
                set_config('beam_case.proof_hex',@raw,true),set_config('beam_case.original_claim',@original,true)
                FROM public.beam_proof_claims WHERE poolid=@id",new {id=deferred,raw=old.Hash,original=OriginalClaim(old)},tx);
            if(fault=="wrong-binding")
            {
                await db.Admin.ExecuteAsync(@"UPDATE public.blocks SET status='confirmed',blockheight=80,transactionconfirmationdata='80'
                    WHERE poolid=@id AND blockheight=81;
                    UPDATE public.beam_proof_claims SET blockid=(SELECT id FROM public.blocks WHERE poolid=@id AND miner='control') WHERE poolid=@id;
                    SELECT set_config('beam_case.block_id',blockid::text,true) FROM public.beam_proof_claims WHERE poolid=@id",new {id=deferred},tx);
                var refused=await Assert.ThrowsAsync<PostgresException>(()=>db.Admin.ExecuteAsync(resolver,transaction:tx));
                Assert.Contains("original proof and attribution",refused.MessageText);
                await tx.RollbackAsync();
                Assert.Equal(0,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_beam_control.decisions WHERE poolid=@id",new {id=deferred}));
                Assert.Equal(1,await runtime.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@id AND beamproof=@key",new {id=deferred,key}));
                Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(deferred,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
                continue;
            }
            if(fault=="suppressed-delete")
            {
                await db.Admin.ExecuteAsync(@"CREATE FUNCTION pg_temp.skip_withdrawal() RETURNS trigger LANGUAGE plpgsql
                    AS $$ BEGIN RETURN NULL; END $$; CREATE TRIGGER skip_withdrawal BEFORE DELETE ON public.shares
                    FOR EACH ROW EXECUTE FUNCTION pg_temp.skip_withdrawal()",transaction:tx);
                var refused=await Assert.ThrowsAsync<PostgresException>(()=>db.Admin.ExecuteAsync(resolver,transaction:tx));
                Assert.Contains("repair not verified",refused.MessageText);
                await tx.RollbackAsync();
                Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(deferred,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
                continue;
            }
            await db.Admin.ExecuteAsync(resolver,transaction:tx);
            await tx.CommitAsync();
        }
        Assert.Equal("another-proof",await runtime.QuerySingleAsync<string>("SELECT beamproof FROM shares WHERE poolid=@id",new {id=deferred}));
        Assert.False(await blocks.HasBeamOutcomeConflictAsync(runtime,null,deferred));
        var audit=await runtime.QuerySingleAsync<string>("SELECT resolutionaudit::text FROM miningcore_beam_control.decisions WHERE poolid=@id",new {id=deferred});
        Assert.Equal(originalOrphan,await SnapshotOrphan());
        var releasedMarker=await runtime.QuerySingleAsync<string>("SELECT transactionconfirmationdata FROM blocks WHERE poolid=@id AND status='confirmed'",new {id=deferred});
        await db.Admin.ExecuteAsync(@"INSERT INTO public.shares(poolid,blockheight,miner,difficulty,networkdifficulty,created,ipaddress,beamproof)
            VALUES(@id,80,'finder',2,4,now(),'',@key);
            ALTER TABLE public.shares ENABLE ROW LEVEL SECURITY;
            CREATE POLICY visible_control ON public.shares FOR SELECT USING (beamproof='another-proof')",new {id=deferred,key});
        const string tagged="SELECT count(*) FROM public.shares WHERE poolid=@id AND beamproof=@key";
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>(tagged,new {id=deferred,key}));
        Assert.Equal(0,await runtime.ExecuteScalarAsync<int>(tagged,new {id=deferred,key}));
        await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureBeamControlPrivilegesAsync(db.Factory));
        Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(deferred,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new {id=deferred}));
        var filtered=await Assert.ThrowsAsync<PostgresException>(()=>runtime.QueryAsync<string>(report));
        Assert.Contains("visibility",filtered.MessageText);
        await runtime.ExecuteAsync("ROLLBACK");
        await db.Admin.ExecuteAsync(@"DROP POLICY visible_control ON public.shares; ALTER TABLE public.shares DISABLE ROW LEVEL SECURITY;
            DELETE FROM public.shares WHERE poolid=@id AND beamproof=@key",new {id=deferred,key});
        foreach(var imported in new[]{false,true})
        {
            if(imported)
                await db.Admin.ExecuteAsync("UPDATE miningcore_beam_control.decisions SET resolutionaudit=resolutionaudit||jsonb_build_object('legacy','[2,{}]'::jsonb) WHERE poolid=@id",new {id=deferred});
            await runtime.ExecuteAsync(@"UPDATE blocks SET transactionconfirmationdata='80' WHERE poolid=@id AND status='confirmed';
                INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,created,ipaddress,beamproof)
                VALUES(@id,80,'finder',2,4,now(),'',@key)",new {id=deferred,key});
            Assert.True(await blocks.HasBeamOutcomeConflictAsync(runtime,null,deferred));
            await Mature(config,81,window);
            Assert.Equal(0m,await bal.GetBalanceAsync(runtime,deferred,"control"));
            Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(deferred,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
            var stale=await Assert.ThrowsAsync<PostgresException>(()=>db.Admin.ExecuteAsync($"SET ROLE {db.OwnerRole};\n"+migration));
            Assert.Equal("55000",stale.SqlState);
            await db.Admin.ExecuteAsync("ROLLBACK; RESET ROLE");
            await runtime.ExecuteAsync(@"DELETE FROM shares WHERE poolid=@id AND beamproof=@key;
                UPDATE blocks SET transactionconfirmationdata=@releasedMarker WHERE poolid=@id AND status='confirmed'",new {id=deferred,key,releasedMarker});
        }
        await db.Admin.ExecuteAsync("UPDATE miningcore_beam_control.decisions SET resolutionaudit=CAST(@audit AS jsonb) WHERE poolid=@id",new {id=deferred,audit});
        var bound=await runtime.QuerySingleAsync<long>("SELECT blockid FROM beam_proof_claims WHERE poolid=@id",new {id=deferred});
        await db.Admin.ExecuteAsync("UPDATE beam_proof_claims SET blockid=(SELECT id FROM blocks WHERE poolid=@id AND blockheight=81) WHERE poolid=@id",new {id=deferred});
        Assert.False(await lease.TryBeginWalletPayoutAsync(default,new WalletPayoutBatch(deferred,new string('d',64)){CheckBeamOutcomes=true,BeamBalanceLedger=ledger}));
        Assert.Equal(0,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id=@id",new {id=deferred}));
        await db.Admin.ExecuteAsync("UPDATE beam_proof_claims SET blockid=@bound WHERE poolid=@id",new {id=deferred,bound});
        for(var i=0;i<2;i++)
        {
            await db.Admin.ExecuteAsync($"SET ROLE {db.OwnerRole};\n"+migration+"\nRESET ROLE");
            Assert.Equal(audit,await runtime.QuerySingleAsync<string>("SELECT resolutionaudit::text FROM miningcore_beam_control.decisions WHERE poolid=@id",new {id=deferred}));
            Assert.Equal("another-proof",await runtime.QuerySingleAsync<string>("SELECT beamproof FROM shares WHERE poolid=@id",new {id=deferred}));
            Assert.Equal(1m,await bal.GetBalanceAsync(runtime,deferred,"finder"));
        }
        await Mature(config,81,window);
        Assert.Equal(1m,await bal.GetBalanceAsync(runtime,deferred,"control"));
        Assert.Equal(1m,await bal.GetBalanceAsync(runtime,deferred,"finder"));
    }

    [WalletControlFact]
    public async Task PreflightRejectsMissingDeniedIncompatibleAndUnsafeControlWithoutOwnership()
    {
        foreach(var failure in new[] { "missing", "denied", "version", "write", "operator" })
        {
            await using var db = await Database.Create(installControl: failure != "missing");
            if(failure == "denied") await db.RevokeAdmission();
            if(failure == "version") await db.Admin.ExecuteAsync("ALTER TABLE miningcore_payout_control.state DROP CONSTRAINT state_protocol_version_check; UPDATE miningcore_payout_control.state SET protocol_version=1");
            if(failure == "write") await db.Admin.ExecuteAsync($"GRANT pg_write_all_data TO {db.AppRole}");
            if(failure == "operator") await db.Admin.ExecuteAsync($"GRANT {db.OperatorRole} TO {db.AppRole}");
            await using var lease = new PostgresPayoutManagerLease(db.Factory);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => lease.ValidateWalletControlAsync(CancellationToken.None));
            Assert.Contains("preflight", error.Message);
            Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payout_manager_ownership WHERE owner_id IS NOT NULL"));
            Assert.True(lease.CanReleaseOwnership);
        }
    }

    [WalletControlFact]
    public async Task MigrationRejectsEffectiveWritePrivilegesAtomically()
    {
        await using var db = await Database.Create(installControl: false);
        foreach(var role in new[] { "pg_write_all_data", "pg_execute_server_program", "pg_read_server_files", "pg_write_server_files" })
        {
            await db.Admin.ExecuteAsync($"GRANT {role} TO {db.AppRole}");
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.InstallControl());
            Assert.Contains("unsafe effective", error.MessageText);
            await db.Admin.ExecuteAsync("ROLLBACK");
            Assert.False(await db.Admin.ExecuteScalarAsync<bool>("SELECT to_regnamespace('miningcore_payout_control') IS NOT NULL"));
            await db.Admin.ExecuteAsync($"REVOKE {role} FROM {db.AppRole}");
        }
        await db.InstallControl();
        await WalletPayoutControlState.PreflightAsync(db.Factory, CancellationToken.None);
    }

    [WalletControlFact]
    public async Task OperatorLockAndHistoricalLoad_DoNotStrandConclusiveBatches()
    {
        await using var db = await Database.Create();
        await db.SetPaused(false);
        // Review the active lookup with a substantial completed history, without
        // asserting hardware-dependent throughput or a brittle query plan.
        await db.Admin.ExecuteAsync("""
            INSERT INTO miningcore_payout_control.batches(batch_id,owner_id,generation,pool_id,payout_digest,completed,resolution)
            SELECT gen_random_uuid(),gen_random_uuid(),1,'historical',repeat('b',64),now(),'completed' FROM generate_series(1,10000)
            """);
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
        var batch = new WalletPayoutBatch("load", new string('a',64));
        var readers = Task.Run(async () => { for(var i = 0; i < 60; i++) await db.State(); });
        for(var i = 0; i < 30; i++)
        {
            Assert.True(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, batch));
            await lease.CompleteWalletPayoutAsync(CancellationToken.None);
        }
        await readers;
        Assert.True(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, batch));
        await using(var tx = await db.Operator.BeginTransactionAsync())
        {
            await db.Operator.ExecuteAsync("SELECT miningcore_payout_control.set_paused(true,2,'open incident transaction')", transaction: tx);
            // Must complete while the operator still holds its row lock.
            await lease.CompleteWalletPayoutAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, batch)); // server lock_timeout
            Assert.True(lease.CanReleaseOwnership);
            await Task.Delay(TimeSpan.FromSeconds(6)); // operator outlasts client command timeout
            await tx.CommitAsync();
        }
        Assert.Equal(0, (await db.State()).OutstandingBatches);
        await lease.DisposeAsync();
        // A different session cannot complete even with readable matching identities.
        // Same-session idempotence is covered by the session-binding regression.
        await db.Admin.ExecuteAsync("SELECT pg_advisory_lock(19779,5259609)");
        await Assert.ThrowsAsync<PostgresException>(() => db.Admin.ExecuteAsync("""
            SELECT miningcore_payout_control.finish_batch(batch_id,owner_id,generation)
            FROM miningcore_payout_control.batches WHERE pool_id='load'
            """));
        await Assert.ThrowsAsync<PostgresException>(() => db.Admin.ExecuteAsync("""
            SELECT miningcore_payout_control.finish_batch(batch_id,gen_random_uuid(),generation)
            FROM miningcore_payout_control.batches WHERE pool_id='load' LIMIT 1
            """));
        await db.Admin.ExecuteAsync("SELECT pg_advisory_unlock(19779,5259609)");
        await using var replacement = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await replacement.TryAcquireAsync(CancellationToken.None));
        // First completion returns a conclusive serialization failure; the
        // second succeeds on the same guard session, without another admission.
        await db.Admin.ExecuteAsync($"""
            ALTER FUNCTION miningcore_payout_control.finish_batch(uuid,uuid,bigint) RENAME TO finish_original;
            CREATE SEQUENCE miningcore_payout_control.completion_attempt;
            CREATE FUNCTION miningcore_payout_control.finish_batch(t uuid,o uuid,g bigint) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
            BEGIN
                IF nextval('miningcore_payout_control.completion_attempt')=1 THEN
                    RAISE EXCEPTION 'injected serialization retry' USING ERRCODE='40001';
                END IF;
                PERFORM miningcore_payout_control.finish_original(t,o,g);
            END $$;
            REVOKE ALL ON FUNCTION miningcore_payout_control.finish_batch(uuid,uuid,bigint) FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION miningcore_payout_control.finish_batch(uuid,uuid,bigint) TO {db.AppRole};
            """);
        await db.SetPaused(false);
        Assert.True(await replacement.TryBeginWalletPayoutAsync(CancellationToken.None, batch));
        await replacement.CompleteWalletPayoutAsync(CancellationToken.None);
        Assert.True(replacement.CanReleaseOwnership);
        Assert.Equal(2, await db.Admin.ExecuteScalarAsync<int>("SELECT last_value FROM miningcore_payout_control.completion_attempt"));
    }

    [IsolatedPostgresFact]
    public async Task PostgreSqlRestart_PreservesStopOutstandingBatchAndOwnership()
    {
        await using var server = new IsolatedPostgresServer();
        await server.Initialize();
        var settings = new NpgsqlConnectionStringBuilder
        { Host = "127.0.0.1", Port = server.Port, Username = "miningcore", Database = "postgres", SslMode = SslMode.Disable };
        await using var db = await Database.Create(settings.ConnectionString);
        await db.SetPaused(false);
        await using(var lease = new PostgresPayoutManagerLease(db.Factory))
        {
            Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
            Assert.True(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("lab", new string('a', 64))));
            await db.SetPaused(true);
            await server.Restart("valid");
            await db.ReconnectObservers();
            await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() => lease.CompleteWalletPayoutAsync(CancellationToken.None));
        }
        Assert.True((await db.State()).Paused);
        Assert.Equal(1, (await db.State()).OutstandingBatches);
        await using var replacement = new PostgresPayoutManagerLease(db.Factory);
        Assert.False(await replacement.TryAcquireAsync(CancellationToken.None));
        Assert.True(replacement.RequiresRecovery);
        await Assert.ThrowsAsync<PostgresException>(() => db.SetPaused(false));
    }

    [WalletControlFact]
    public async Task CompetingProcesses_PauseSurvivesCleanAndUncleanRestart()
    {
        await using var db = await Database.Create();
        await db.SetPaused(false);
        using(var first = db.StartProbe())
        {
            try
            {
                Assert.Equal("admitted", await first.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
                using var second = db.StartProbe();
                await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(1, second.ExitCode);
                await db.SetPaused(true);
                await first.StandardInput.WriteLineAsync("complete");
                await first.StandardInput.FlushAsync();
                await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(0, first.ExitCode);
            }
            finally { if(!first.HasExited) first.Kill(true); }
        }
        using(var restart = db.StartProbe())
        {
            try
            {
                Assert.Equal("paused", await restart.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
                await restart.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(0, restart.ExitCode);
            }
            finally { if(!restart.HasExited) restart.Kill(true); }
        }
        await db.SetPaused(false);
        using(var crash = db.StartProbe())
        {
            try { Assert.Equal("admitted", await crash.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20))); }
            finally { if(!crash.HasExited) crash.Kill(true); }
            await crash.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        await db.SetPaused(true);
        using var blocked = db.StartProbe();
        await blocked.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(78, blocked.ExitCode);
        Assert.Equal(1, (await db.State()).OutstandingBatches);
        await Assert.ThrowsAsync<PostgresException>(() => db.SetPaused(false));
        await db.Admin.ExecuteAsync(await File.ReadAllTextAsync(PostgresTestScripts.PathFor("add_payout_recovery_audit.sql")));
        var recovery = new PostgresPayoutOwnershipRecovery(db.AdminFactory);
        var inspected = await recovery.InspectAsync(CancellationToken.None);
        Assert.Contains("reconcile_batch before", inspected.WalletControlWarning);
        var output = new StringWriter();
        Assert.Equal(PayoutRecoveryResult.Kept, await PayoutOwnershipRecoveryAssistant.RunAsync(
            recovery, new StringReader("3\n"), output, true, CancellationToken.None));
        Assert.Contains("reconcile_batch before", output.ToString());
        await Assert.ThrowsAsync<PayoutRecoveryException>(() => recovery.ReleaseAsync(inspected, "too early", CancellationToken.None));
        await db.Operator.ExecuteAsync("SELECT pg_advisory_lock(19779,5259609)");
        var token = await db.Admin.ExecuteScalarAsync<Guid>("SELECT batch_id FROM miningcore_payout_control.batches WHERE completed IS NULL");
        await db.Operator.ExecuteAsync("SELECT miningcore_payout_control.reconcile_batch(@token,@revision,'confirmed dead; lab reconciled')",
            new { token, revision = (await db.State()).Revision });
        await db.Operator.ExecuteAsync("SELECT pg_advisory_unlock(19779,5259609)");
        inspected = await recovery.InspectAsync(CancellationToken.None);
        Assert.Null(inspected.WalletControlWarning);
        await recovery.ReleaseAsync(inspected, "reviewed crash recovery", CancellationToken.None);
        await using var recovered = new PostgresPayoutManagerLease(db.Factory);
        await recovered.ValidateWalletControlAsync(CancellationToken.None);
        Assert.True(await recovered.TryAcquireAsync(CancellationToken.None));
        Assert.False(await recovered.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("lab", new string('a',64))));
    }

    [WalletControlFact]
    public async Task RealWallet_PauseAccountingResumeAndAmbiguousOutcome_PreserveBothDurableMarkers()
    {
        await using var db = await Database.Create();
        await using var node = await Node.StartAsync(walletBroadcast: true);
        var mapper = container.Resolve<IMapper>();
        var blocks = new BlockRepository(mapper);
        var shares = new ShareRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var payments = new PaymentRepository(mapper);
        var bus = Substitute.For<IMessageBus>();
        var clock = Substitute.For<IMasterClock>();
        clock.Now.Returns(DateTime.UtcNow);
        var address = await node.GetNewAddressAsync();
        var config = new PoolConfig
        {
            Id = "emergency-stop", Template = ModuleInitializer.CoinTemplates["bitcoin"],
            Daemons = new[] { node.WalletEndpoint }, RewardRecipients = Array.Empty<RewardRecipient>(),
            PaymentProcessing = new PoolPaymentProcessingConfig
            { Enabled = true, MinimumPayment = 1, PayoutScheme = PayoutScheme.SOLO },
        };
        var cluster = new ClusterConfig { PaymentProcessing = new ClusterPaymentProcessingConfig() };
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(config);
        var handler = new ControlledHandler(container, db.Factory, mapper, shares, blocks, balances, payments, clock, bus);
        await handler.ConfigureAsync(cluster, config, CancellationToken.None);
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
        await using var competitor = new PostgresPayoutManagerLease(db.Factory);
        Assert.False(await competitor.TryAcquireAsync(CancellationToken.None));
        var manager = new PayoutManager(container, db.Factory, blocks, shares, balances, cluster, bus, lease, new ProcessStatus());
        var hash = (await node.RootRpcAsync("getblockhash", 1)).Value<string>();
        var chainBlock = await node.RootRpcAsync("getblock", hash);
        await db.Factory.RunTx((con, tx) => blocks.InsertAsync(con, tx, new Block
        {
            PoolId = config.Id, Type = "block", Hash = hash, BlockHeight = 1,
            TransactionConfirmationData = chainBlock["tx"][0].Value<string>(),
            Status = BlockStatus.Pending, Miner = address, Created = DateTime.UtcNow.AddHours(-1),
            Effort = 1, MinerEffort = 1, NetworkDifficulty = 1,
        }));
        await manager.UpdatePoolBalancesAsync(pool, config, handler, new SOLOPaymentScheme(shares, balances), CancellationToken.None);
        Assert.Equal("confirmed", await db.Admin.ExecuteScalarAsync<string>("SELECT status FROM blocks"));
        var owed = await db.Admin.ExecuteScalarAsync<decimal>("SELECT amount FROM balances");
        Assert.True(owed > 0);
        await manager.PayoutPoolBalancesAsync(pool, config, handler, CancellationToken.None);
        Assert.Equal(0, handler.Submissions);
        Assert.Equal(owed, await db.Admin.ExecuteScalarAsync<decimal>("SELECT amount FROM balances"));

        await db.SetPaused(false);
        // Admission wins the race, then pause commits before the first actual wallet request.
        handler.BeforeSend = async () =>
        {
            await db.SetPaused(true);
            Assert.Equal(1, (await db.State()).OutstandingBatches);
            await Assert.ThrowsAsync<PostgresException>(() => db.SetPaused(false));
        };
        await manager.PayoutPoolBalancesAsync(pool, config, handler, CancellationToken.None);
        Assert.Equal(1, handler.Submissions);
        Assert.Equal(0m, await db.Admin.ExecuteScalarAsync<decimal>("SELECT amount FROM balances"));
        Assert.Equal(owed, await db.Admin.ExecuteScalarAsync<decimal>("SELECT amount FROM payments"));
        Assert.Equal(1, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payment_batches"));
        Assert.Equal(0, (await db.State()).OutstandingBatches);
        Assert.True((await db.State()).Paused);

        await lease.DisposeAsync();
        await using var restarted = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await restarted.TryAcquireAsync(CancellationToken.None));
        Assert.False(await restarted.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("lab", new string('a', 64))));
        await db.SetPaused(false);
        await db.Factory.RunTx((con, tx) => balances.AddAmountAsync(con, tx, config.Id, address, 1m, "test credit"));
        var restartedManager = new PayoutManager(container, db.Factory, blocks, shares, balances, cluster, bus, restarted, new ProcessStatus());
        handler.BeforeSend = null;
        handler.LoseResponse = true;
        await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() =>
            restartedManager.PayoutPoolBalancesAsync(pool, config, handler, CancellationToken.None));
        Assert.Equal(2, handler.Submissions);
        Assert.NotNull(await node.WalletRpcAsync("gettransaction", handler.LastTransaction));
        Assert.Equal(1m, await db.Admin.ExecuteScalarAsync<decimal>("SELECT amount FROM balances"));
        Assert.Equal(1, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM payments"));
        Assert.False(restarted.CanReleaseOwnership);
        await db.SetPaused(true);
        await Assert.ThrowsAsync<PostgresException>(() => db.SetPaused(false));
        await restarted.DisposeAsync();
        await using var replacement = new PostgresPayoutManagerLease(db.Factory);
        Assert.False(await replacement.TryAcquireAsync(CancellationToken.None));
        Assert.True(replacement.RequiresRecovery);
        Assert.Equal(1, (await db.State()).OutstandingBatches);
        // Reconciliation is separate, explicit, and cannot clear payout ownership.
        await db.Operator.ExecuteAsync("SELECT pg_advisory_lock(19779,5259609)");
        var token = await db.Admin.ExecuteScalarAsync<Guid>("SELECT batch_id FROM miningcore_payout_control.batches WHERE completed IS NULL");
        await db.Operator.ExecuteAsync("SELECT miningcore_payout_control.reconcile_batch(@token,@revision,'lab wallet/accounting reconciled')",
            new { token, revision = (await db.State()).Revision });
        await db.Operator.ExecuteAsync("SELECT pg_advisory_unlock(19779,5259609)");
        Assert.True(await db.Admin.ExecuteScalarAsync<bool>("SELECT owner_id IS NOT NULL FROM payout_manager_ownership"));
        Assert.Equal(0, (await db.State()).OutstandingBatches);
        Assert.Equal("reconcile", await db.Admin.ExecuteScalarAsync<string>("SELECT action FROM miningcore_payout_control.events ORDER BY revision DESC LIMIT 1"));
    }

    [WalletControlFact]
    public async Task PauseWinsAdmissionRace_AndConcurrentOperatorsUseRevisionCompareAndSwap()
    {
        await using var db = await Database.Create();
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
        await db.SetPaused(false);
        var revision = (await db.State()).Revision;
        await using var transaction = await db.Operator.BeginTransactionAsync();
        await db.Operator.ExecuteAsync("SELECT miningcore_payout_control.set_paused(true,@revision,'race')", new { revision }, transaction);
        var admission = lease.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("lab", new string('a', 64)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while(!await db.Admin.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND query LIKE '%begin_batch%')",
            cancellationToken: timeout.Token)))
            await Task.Delay(20, timeout.Token);
        Assert.False(admission.IsCompleted);
        await transaction.CommitAsync();
        Assert.False(await admission);
        Assert.True(lease.CanReleaseOwnership);
        Assert.Equal(0, (await db.State()).OutstandingBatches);
        await Assert.ThrowsAsync<PostgresException>(() => db.Operator.ExecuteAsync(
            "SELECT miningcore_payout_control.set_paused(false,@revision,'stale resume')", new { revision }));
        Assert.True((await db.State()).Paused);
    }

    [WalletControlFact]
    public async Task DatabaseSessionLossBeforeAndAfterAdmission_FailsClosedAcrossRestart()
    {
        await using var db = await Database.Create();
        await db.SetPaused(false);
        await using(var lease = new PostgresPayoutManagerLease(db.Factory))
        {
            Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
            Assert.True(await lease.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("lab", new string('a', 64))));
            await db.KillGuard();
            await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() => lease.CompleteWalletPayoutAsync(CancellationToken.None));
            Assert.False(lease.CanReleaseOwnership);
        }
        Assert.Equal(1, (await db.State()).OutstandingBatches);
        await using var restart = new PostgresPayoutManagerLease(db.Factory);
        Assert.False(await restart.TryAcquireAsync(CancellationToken.None));
        Assert.True(restart.RequiresRecovery);

        await using var second = await Database.Create();
        await second.SetPaused(false);
        await using(var lease = new PostgresPayoutManagerLease(second.Factory))
        {
            Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
            await second.KillGuard();
            await Assert.ThrowsAsync<InvalidOperationException>(() => lease.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("lab", new string('a', 64))));
        }
        Assert.Equal(0, (await second.State()).OutstandingBatches);
        Assert.True(await second.Admin.ExecuteScalarAsync<bool>("SELECT owner_id IS NOT NULL FROM payout_manager_ownership"));
    }

    [WalletControlFact]
    public async Task PermissionsAuditRollbackAndMissingState_CannotOpenTheGate()
    {
        await using var db = await Database.Create();
        using var app = await db.Factory.OpenConnectionAsync();
        foreach(var sql in new[]
        {
            "SELECT miningcore_payout_control.set_paused(false,1,'unauthorized')",
            "SELECT miningcore_payout_control.reconcile_batch(gen_random_uuid(),1,'unauthorized')",
            "UPDATE miningcore_payout_control.state SET paused=false",
            "DELETE FROM miningcore_payout_control.batches",
            "INSERT INTO miningcore_payout_control.events(revision,action,incident) VALUES(2,'resume','forged')",
            "ALTER TABLE miningcore_payout_control.events DISABLE TRIGGER ALL",
            "DROP SCHEMA miningcore_payout_control CASCADE",
            "CREATE FUNCTION miningcore_payout_control.evil() RETURNS int LANGUAGE sql AS 'SELECT 1'",
        })
            await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteAsync(sql));
        await Assert.ThrowsAsync<PostgresException>(() => db.Operator.ExecuteAsync("UPDATE miningcore_payout_control.state SET paused=false"));
        await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteAsync("SELECT miningcore_payout_control.begin_batch(gen_random_uuid(),gen_random_uuid(),1,'lab',repeat('a',64))"));
        await db.SetPaused(false);
        Assert.Equal(db.OperatorRole, await db.Admin.ExecuteScalarAsync<string>("SELECT database_role FROM miningcore_payout_control.events WHERE revision=2"));
        await db.Admin.ExecuteAsync("""
            CREATE FUNCTION reject_control_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$;
            CREATE TRIGGER reject_control_audit BEFORE INSERT ON miningcore_payout_control.events FOR EACH ROW EXECUTE FUNCTION reject_control_audit();
            """);
        await Assert.ThrowsAsync<PostgresException>(() => db.SetPaused(true));
        Assert.False((await db.State()).Paused);
        Assert.Equal(2, (await db.State()).Revision);
        await db.Admin.ExecuteAsync("DROP TRIGGER reject_control_audit ON miningcore_payout_control.events");
        await using var lease = new PostgresPayoutManagerLease(db.Factory);
        Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
        await db.Admin.ExecuteAsync("DELETE FROM miningcore_payout_control.state");
        await Assert.ThrowsAsync<InvalidOperationException>(() => lease.TryBeginWalletPayoutAsync(CancellationToken.None, new WalletPayoutBatch("lab", new string('a', 64))));
        Assert.True(lease.CanReleaseOwnership);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.State());
        var recovery = new PostgresPayoutOwnershipRecovery(db.AdminFactory);
        Assert.Contains("could not be read", (await recovery.InspectAsync(CancellationToken.None)).WalletControlWarning);
        Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
    }

    [WalletControlFact]
    public async Task MissingDeniedOrIncompatibleProtocol_AndCancelledAdmission_FailClosed()
    {
        foreach(var failure in new[] { "missing", "denied", "version", "cancelled" })
        {
            await using var db = await Database.Create();
            await db.SetPaused(false);
            await using var lease = new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await lease.TryAcquireAsync(CancellationToken.None));
            if(failure == "missing")
                await db.Admin.ExecuteAsync("ALTER SCHEMA miningcore_payout_control RENAME TO unavailable_control");
            else if(failure == "denied")
                await db.RevokeAdmission();
            else if(failure == "version")
                await db.Admin.ExecuteAsync("ALTER TABLE miningcore_payout_control.state DROP CONSTRAINT state_protocol_version_check; UPDATE miningcore_payout_control.state SET protocol_version=1");
            else
            {
                // Hold admission at the database boundary until its command is cancelled.
                await db.Admin.ExecuteAsync("BEGIN; SELECT * FROM miningcore_payout_control.state FOR UPDATE");
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var admission = () => lease.TryBeginWalletPayoutAsync(
                failure == "cancelled" ? deadline.Token : CancellationToken.None, new WalletPayoutBatch("lab", new string('a', 64)));
            if(failure == "cancelled") await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(admission);
            else await Assert.ThrowsAsync<InvalidOperationException>(admission);
            Assert.Equal(failure != "cancelled", lease.CanReleaseOwnership);
            if(failure == "cancelled") await db.Admin.ExecuteAsync("ROLLBACK");
            if(failure != "missing")
                Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM miningcore_payout_control.batches"));
            await lease.DisposeAsync();
            Assert.Equal(failure == "cancelled", await db.Admin.ExecuteScalarAsync<bool>("SELECT owner_id IS NOT NULL FROM payout_manager_ownership"));
            await using var restart = new PostgresPayoutManagerLease(db.Factory);
            Assert.Equal(failure != "cancelled", await restart.TryAcquireAsync(CancellationToken.None));
        }
    }

    private sealed class ControlledHandler(IComponentContext context, PgConnectionFactory factory, IMapper mapper,
        ShareRepository shares, BlockRepository blocks, BalanceRepository balances, PaymentRepository payments,
        IMasterClock clock, IMessageBus bus) : BitcoinPayoutHandler(context, factory, mapper, shares, blocks, balances,
            payments, clock, bus, new ActiveBlockGracePeriodTracker())
    {
        public Func<Task> BeforeSend { get; set; }
        public bool LoseResponse { get; set; }
        public int Submissions { get; private set; }
        public string LastTransaction { get; private set; }
        protected override async Task<RpcResponse<string>> SendManyAsync(object[] args, CancellationToken ct)
        {
            if(BeforeSend != null) await BeforeSend();
            var result = await base.SendManyAsync(args, ct);
            Assert.Null(result.Error);
            LastTransaction = result.Response;
            Submissions++;
            return LoseResponse ? new RpcResponse<string>(null, new JsonRpcError(-500,"lost response",null)) : result;
        }
    }

    internal sealed class Database : IAsyncDisposable
    {
        private readonly string name = "wallet_control_" + Guid.NewGuid().ToString("N");
        public string AppRole => name + "_app";
        internal string OwnerRole => name + "_owner";
        public string OperatorRole => name + "_op";
        public string ControlOwnerRole => name + "_control";
        private NpgsqlConnection root;
        public NpgsqlConnection Admin { get; private set; }
        public NpgsqlConnection Operator { get; private set; }
        public PgConnectionFactory Factory { get; private set; }
        public PgConnectionFactory AdminFactory { get; private set; }
        private string appConnectionString;
        internal string ConnectionString => appConnectionString;
        public Process StartProbe()
        {
            var start = new ProcessStartInfo("dotnet")
            { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Miningcore.Tests.ProcessHost.dll"));
            start.ArgumentList.Add("wallet-control-probe");
            start.Environment["MININGCORE_TEST_POSTGRES"] = appConnectionString;
            return Process.Start(start);
        }
        public async Task ReconnectObservers()
        {
            foreach(var connection in new[] { root, Admin, Operator })
            {
                await connection.CloseAsync();
                await connection.OpenAsync();
            }
        }
        public static async Task<Database> Create(string connectionString = null, bool installControl = true)
        {
            var db = new Database();
            try
            {
                var settings = new NpgsqlConnectionStringBuilder(connectionString ?? Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES"))
                { Pooling = false, SearchPath = "public", CommandTimeout = 15 };
                db.root = new NpgsqlConnection(settings.ConnectionString);
                await db.root.OpenAsync();
                var password = Guid.NewGuid().ToString("N");
                await db.root.ExecuteAsync($"CREATE ROLE {db.AppRole} LOGIN PASSWORD '{password}'; CREATE ROLE {db.OperatorRole} LOGIN PASSWORD '{password}'; CREATE ROLE {db.OwnerRole}");
                await db.root.ExecuteAsync($"CREATE DATABASE {db.name} OWNER {db.OwnerRole}");
                settings.Database = db.name;
                db.AdminFactory = new PgConnectionFactory(settings.ConnectionString);
                db.Admin = new NpgsqlConnection(settings.ConnectionString);
                await db.Admin.OpenAsync();
                var schema = await File.ReadAllTextAsync(PostgresTestScripts.PathFor("createdb.sql"));
                await db.Admin.ExecuteAsync(schema.Replace("SET ROLE miningcore;", $"SET ROLE {db.OwnerRole};"));
                await db.Admin.ExecuteAsync("RESET ROLE");
                await db.Admin.ExecuteAsync($"GRANT USAGE ON SCHEMA public TO {db.AppRole}; GRANT SELECT,INSERT,UPDATE,DELETE ON ALL TABLES IN SCHEMA public TO {db.AppRole}; GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO {db.AppRole}");
                // Match createdb.sql's administrative PPS boundary for the distinct
                // runtime login too. The general accounting grants must not make
                // arithmetic cutover evidence writable by a service process.
                await db.Admin.ExecuteAsync($"REVOKE ALL ON pps_arithmetic_transitions FROM {db.AppRole}; GRANT SELECT ON pps_arithmetic_transitions TO {db.AppRole}");
                await db.Admin.ExecuteAsync($"GRANT USAGE ON SCHEMA miningcore_beam_control TO {db.AppRole}; GRANT SELECT ON miningcore_beam_control.decisions TO {db.AppRole}; GRANT INSERT,SELECT ON miningcore_beam_control.holds TO {db.AppRole}; GRANT EXECUTE ON FUNCTION {BlockRepository.BeamValidator} TO {db.AppRole}");
                if(installControl) await db.InstallControl();
                settings.Username = db.AppRole; settings.Password = password;
                db.appConnectionString = settings.ConnectionString;
                db.Factory = new PgConnectionFactory(settings.ConnectionString);
                settings.Username = db.OperatorRole;
                db.Operator = new NpgsqlConnection(settings.ConnectionString);
                await db.Operator.OpenAsync();
                return db;
            }
            catch { await db.DisposeAsync(); throw; }
        }
        public Task<WalletPayoutControlState> State() => WalletPayoutControlState.ReadAsync(Factory, CancellationToken.None);
        public async Task<NpgsqlConnection> CreateControlOwner()
        {
            var password = Guid.NewGuid().ToString("N");
            await Admin.ExecuteAsync($"CREATE ROLE {ControlOwnerRole} LOGIN PASSWORD '{password}'; GRANT CREATE ON DATABASE {name} TO {ControlOwnerRole}");
            var settings = new NpgsqlConnectionStringBuilder(appConnectionString)
                { Username = ControlOwnerRole, Password = password };
            var owner = new NpgsqlConnection(settings.ConnectionString);
            try { await owner.OpenAsync(); return owner; }
            catch { await owner.DisposeAsync(); throw; }
        }
        public async Task InstallControl()
        {
            await Admin.ExecuteAsync("SELECT set_config('miningcore.wallet_control_app_role',@role,false)", new { role = AppRole });
            await Admin.ExecuteAsync(await File.ReadAllTextAsync(PostgresTestScripts.PathFor("add_wallet_payout_control.sql")));
            await Admin.ExecuteAsync($"""
                GRANT USAGE ON SCHEMA miningcore_payout_control TO {OperatorRole};
                GRANT SELECT ON ALL TABLES IN SCHEMA miningcore_payout_control TO {OperatorRole};
                GRANT EXECUTE ON FUNCTION miningcore_payout_control.set_paused(boolean,bigint,text),
                    miningcore_payout_control.reconcile_batch(uuid,bigint,text) TO {OperatorRole};
                """);
        }
        public async Task SetPaused(bool paused) => await Operator.ExecuteAsync(
            "SELECT miningcore_payout_control.set_paused(@paused,@revision,'integration incident')",
            new { paused, revision = (await State()).Revision });
        public Task KillGuard() => Admin.ExecuteAsync("""
            SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype='advisory'
            AND database=(SELECT oid FROM pg_database WHERE datname=current_database())
            AND classid=19779 AND objid=5259609 AND granted
            """);
        public Task RevokeAdmission() => Admin.ExecuteAsync($"REVOKE EXECUTE ON FUNCTION miningcore_payout_control.begin_batch(uuid,uuid,bigint,text,text) FROM {AppRole}");
        public async ValueTask DisposeAsync()
        {
            if(Operator != null) await Operator.DisposeAsync();
            if(Admin != null) await Admin.DisposeAsync();
            if(root != null)
            {
                await root.ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
                await root.ExecuteAsync($"DROP ROLE IF EXISTS {AppRole}; DROP ROLE IF EXISTS {OperatorRole}; DROP ROLE IF EXISTS {OwnerRole}; DROP ROLE IF EXISTS {ControlOwnerRole}");
                await root.DisposeAsync();
            }
        }
    }
}

public sealed class WalletControlFactAttribute : FactAttribute
{
    public WalletControlFactAttribute()
    {
        if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES")) ||
           string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MININGCORE_TEST_BITCOIND")))
            Skip = "Requires the isolated PostgreSQL and Bitcoin Core test lab";
    }
}
