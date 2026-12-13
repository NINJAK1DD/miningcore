using System;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Dapper;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Tests.Blockchain.BitcoinBlake2b;
using Miningcore.Tests.Persistence.Postgres;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamSettlementTests
{
    private static async Task MixedJournal_RechecksOrdinaryTablesOnManifestTransactionAndResume()
    {
        await using var db=await BitcoinBlake2bLedgerProbe.CreateAsync(fullSchema:true);
        await db.Observer.ExecuteAsync(@"ALTER TABLE shares RENAME TO regular_shares;
            CREATE TABLE shares (LIKE regular_shares INCLUDING DEFAULTS) PARTITION BY LIST(poolid);
            CREATE TABLE imported_leaf PARTITION OF shares FOR VALUES IN ('ordinary','beam');
            CREATE TABLE next_leaf (LIKE shares INCLUDING DEFAULTS)");
        var mapper=AutoMapperFactory.CreateMapper();
        var repo=new ShareRepository(mapper);
        var lease=await db.Factory.RunTx((c,t)=>WalletLedger.CaptureAsync(c,t,default));
        var ordinary=new Miningcore.Blockchain.Share {PoolId="ordinary",BlockHeight=7,Miner="ordinary",IpAddress="",
            Difficulty=1,NetworkDifficulty=1,Created=DateTime.UtcNow,RecoveryOriginLedger=RecoveryJournalOrigins.Stamp(lease.JournalOrigin,'i',lease.Intake)};
        var beam=ordinary.SnapshotForBeamReceipt();
        beam.PoolId="beam"; beam.RecoveryOriginLedger=null;
        var dir=Directory.CreateTempSubdirectory("mixed-manifest-");
        try
        {
            var cfg=new ClusterConfig {Pools=[new(){Id="ordinary"},new(){Id="beam",Template=new BeamCoinTemplate()}],
                PaymentProcessing=new(),ShareRecoveryFile=Path.Combine(dir.FullName,"active.txt"),ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
            var path=Path.Combine(dir.FullName,"mixed.txt");
            var lines=new[]{ordinary,beam}.Select(s=>Newtonsoft.Json.JsonConvert.SerializeObject(s)).ToArray();
            await File.WriteAllLinesAsync(path,lines);
            var route=Substitute.For<IConnectionFactory>();
            var checkouts=0;
            async Task<IDbConnection> Open()
            {
                var con=await db.Factory.OpenConnectionAsync();
                // Preflight sees the original; only the import transaction is redirected.
                // Its shares, manifest and Beam claims still resolve to the original OIDs.
                if(++checkouts==2)
                    await con.ExecuteAsync("CREATE TEMP TABLE blocks (LIKE blocks)");
                return con;
            }
            route.OpenConnectionAsync().Returns(_=>Open());
            using var refused=new ShareRecorder(route,mapper,new(),repo,new BlockRepository(mapper),cfg,new MessageBus());
            await Assert.ThrowsAsync<InvalidDataException>(()=>refused.RecoverSharesAsync(path));
            Assert.Equal(2,checkouts);
            Assert.Equal(lines,await File.ReadAllLinesAsync(path));
            Assert.Equal((0L,0L),await db.Observer.QuerySingleAsync<(long,long)>("SELECT (SELECT count(*) FROM shares),(SELECT count(*) FROM share_recovery_imports)"));
            using var restored=new ShareRecorder(db.Factory,mapper,new(),repo,new BlockRepository(mapper),cfg,new MessageBus());
            var pending=new ShareRecoveryImportState(path,cfg.ShareRecoveryStateDirectory).TryRead();
            await db.Observer.ExecuteAsync(@"CREATE TABLE inherited_import () INHERITS(share_recovery_imports);
                INSERT INTO inherited_import(filehash,filename,recordcount,created) VALUES(@FileHash,'mixed.txt',@RecordCount,now())",pending);
            await Assert.ThrowsAsync<InvalidDataException>(()=>restored.RecoverSharesAsync(path));
            Assert.Equal(lines,await File.ReadAllLinesAsync(path));
            Assert.Equal(pending.Phase,new ShareRecoveryImportState(path,cfg.ShareRecoveryStateDirectory).TryRead().Phase);
            Assert.False(File.Exists(pending.ArchiveFilename));
            await db.Observer.ExecuteAsync("DROP TABLE inherited_import");
            restored.RecoveryArchiveMoveCheckpoint=()=>throw new IOException("interrupted after Beam import");
            await Assert.ThrowsAsync<IOException>(()=>restored.RecoverSharesAsync(path));
            var stateAfterImport=new ShareRecoveryImportState(path,cfg.ShareRecoveryStateDirectory);
            var committed=stateAfterImport.TryRead();
            Assert.Equal(ShareRecoveryImportState.ImportPhase.Committed,committed.Phase);
            Assert.StartsWith("bi:",committed.Origins); // Both the original ordinary stamp and the derived Beam obligation.
            foreach(var table in new[]{"beam_journal_receipts","beam_receipt_gate","beam_receipt_windows"})
            {
                await db.Observer.ExecuteAsync($"ALTER TABLE {table} RENAME TO pre_restore; CREATE TABLE {table} (LIKE pre_restore INCLUDING ALL)");
                await Assert.ThrowsAsync<InvalidDataException>(()=>restored.RecoverSharesAsync(path));
                Assert.Equal(committed,stateAfterImport.TryRead());
                Assert.Equal(lines,await File.ReadAllLinesAsync(path));
                Assert.False(File.Exists(committed.ArchiveFilename));
                await db.Observer.ExecuteAsync($"DROP TABLE {table}; ALTER TABLE pre_restore RENAME TO {table}");
            }
            var attachBlocked=false;
            restored.RecoveryArchiveMoveCheckpoint=()=>{
                using var ddl=db.Observer.BeginTransaction();
                db.Observer.Execute("SET LOCAL lock_timeout='150ms'",transaction:ddl);
                var ex=Assert.Throws<Npgsql.PostgresException>(()=>db.Observer.Execute(
                    "ALTER TABLE shares ATTACH PARTITION next_leaf FOR VALUES IN ('next')",transaction:ddl));
                Assert.Equal("55P03",ex.SqlState);
                ddl.Rollback();
                attachBlocked=true;
            };
            await restored.RecoverSharesAsync(path);
            Assert.True(attachBlocked);
            await File.WriteAllLinesAsync(path,lines);
            await restored.RecoverSharesAsync(path);
            Assert.Equal((2L,1L),await db.Observer.QuerySingleAsync<(long,long)>("SELECT (SELECT count(*) FROM shares),(SELECT count(*) FROM share_recovery_imports)"));
            await db.Observer.ExecuteAsync("ALTER TABLE shares ATTACH PARTITION next_leaf FOR VALUES IN ('next')");
            foreach(var root in new[]{null,lease.JournalOrigin})
            {
            ordinary.RecoveryOriginLedger=root;
            var legacy=Path.Combine(dir.FullName,root==null?"unstamped.txt":"root-only.txt");
            var content=Newtonsoft.Json.JsonConvert.SerializeObject(ordinary);
            await File.WriteAllLinesAsync(legacy,[content]);
            restored.RecoveryArchiveMoveCheckpoint=()=>throw new IOException("simulated stop before archive rename");
            await Assert.ThrowsAsync<IOException>(()=>restored.RecoverSharesAsync(legacy));
            restored.RecoveryArchiveMoveCheckpoint=()=>{};
            var state=new ShareRecoveryImportState(legacy,cfg.ShareRecoveryStateDirectory);
            var marker=state.TryRead();
            Assert.Equal(ShareRecoveryImportState.ImportPhase.Committed,marker.Phase);
            Assert.StartsWith(root==null?"r:":"lr:",marker.Origins);
            await db.Observer.ExecuteAsync("ALTER TABLE shares DETACH PARTITION imported_leaf");
            await Assert.ThrowsAsync<InvalidDataException>(()=>restored.RecoverSharesAsync(legacy));
            Assert.Equal(new[]{content},await File.ReadAllLinesAsync(legacy));
            Assert.Equal(marker.Origins,state.TryRead().Origins);
            Assert.False(File.Exists(marker.ArchiveFilename));
            await db.Observer.ExecuteAsync("ALTER TABLE shares ATTACH PARTITION imported_leaf FOR VALUES IN ('ordinary','beam')");
            Assert.True(File.Exists(await restored.RecoverSharesAsync(legacy)));
            Assert.Equal(root==null?3:4,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares"));
            }
        }
        finally {dir.Delete(true);}
    }

    private static async Task CheckManifestLossAfterLoginAsync()
    {
        await using var db=await BitcoinBlake2bLedgerProbe.CreateAsync(fullSchema:true);
        var folder=Directory.CreateTempSubdirectory("beam-native-retry-");
        try
        {
            var cfg=new ClusterConfig { Pools=[new(){Id="beam-first-login",Template=new BeamCoinTemplate()}],
                PaymentProcessing=new(),ShareRecoveryFile=Path.Combine(folder.FullName,"shares.txt") };
            var bus=new MessageBus();
            var mapper=AutoMapperFactory.CreateMapper();
            using var recorder=new ShareRecorder(db.Factory,mapper,new(),new ShareRepository(mapper),new BlockRepository(mapper),cfg,bus);
            await recorder.StartAsync(default);
            try
            {
                using var input=typeof(BeamSettlementTests).Assembly.GetManifestResourceStream("Miningcore.Tests.Fixtures.Beam.gpu-beamhash3.json");
                using var reader=new StreamReader(input);
                var proof=Newtonsoft.Json.Linq.JObject.Parse(await reader.ReadToEndAsync())["proofs"][0];
                await BeamLoginReadinessTests.CheckCandidate(1,(string)proof["nonce"],(string)proof["solution"],db.Factory,
                    s=>bus.SendMessage(s), visible=>db.Observer.ExecuteAsync(visible ? "DROP TABLE inherited_manifest" :
                        "CREATE TABLE inherited_manifest () INHERITS (share_recovery_imports)"));
                Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid='beam-first-login'"));
            }
            finally { await recorder.StopAsync(default); }
        }
        finally { folder.Delete(true); }
    }

    [PostgresIntegrationFact]
    public async Task KnownNodeOutcomeSurvivesDatabaseOutageAndRestart()
    {
        await MixedJournal_RechecksOrdinaryTablesOnManifestTransactionAndResume();
        if(OperatingSystem.IsLinux()) await CheckManifestLossAfterLoginAsync();
        await using var db=await BitcoinBlake2bLedgerProbe.CreateAsync(fullSchema:true);
        await BeamLoginReadinessTests.CheckRecoveryProbeAsync(db.Factory);
        await CheckMultiHeightImportAsync(db);
        await CheckRelayRecoveryBoundaryAsync(db);
        Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_receipt_gate WHERE poolid='beam-first-login'"));
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        await CheckHistoricalWindowsAsync(db,blocks);
        await CheckUnknownOutcomeLedgerAsync(db,blocks,shares);
        foreach(var accepted in new[]{true,false})
        foreach(var (successfulWrites, redirected) in new[]{(1,false),(2,false),(2,true)})
        {
            var dir=Directory.CreateTempSubdirectory("beam-outcome-");
            try
            {
                var pool=new PoolConfig {Id=$"outcome-{accepted}-{successfulWrites}-{redirected}",Template=new BeamCoinTemplate(),
                    PaymentProcessing=new PoolPaymentProcessingConfig {PayoutScheme=PayoutScheme.SOLO}};
                var cfg=new ClusterConfig {Pools=[pool],PaymentProcessing=new ClusterPaymentProcessingConfig(),ShareRecoveryFile=Path.Combine(dir.FullName,"shares.txt"),
                    ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
                var bus=new MessageBus();
                var notifications=0;
                using var subscription=bus.Listen<BlockFoundNotification>().Subscribe(_=>Interlocked.Increment(ref notifications));
                var online=Substitute.For<IConnectionFactory>();
                int opens=0;
                async Task<IDbConnection> Open()
                {
                    if(Interlocked.Increment(ref opens)<=successfulWrites)
                        return await db.Factory.OpenConnectionAsync();
                    if(!redirected) throw new TimeoutException("outage after reservation");
                    var con=await db.Factory.OpenConnectionAsync();
                    await con.ExecuteAsync("CREATE TEMP TABLE shares (LIKE shares); SET search_path TO pg_temp,"+
                        await db.Observer.ExecuteScalarAsync<string>("SELECT quote_ident(current_schema())"));
                    return con;
                }
                online.OpenConnectionAsync().Returns(_=>Open());
                using(var origin=new ShareRecorder(online,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cfg,bus))
                {
                    await origin.StartAsync(default);
                    var share=new Miningcore.Blockchain.Share {PoolId=pool.Id,BlockHeight=250,Miner="finder",IpAddress="",
                        IsBlockCandidate=true,Difficulty=1,NetworkDifficulty=2,Created=DateTime.UtcNow};
                    await BeamDeferredCredit.PersistCurrentAsync(bus,share,new string('0',BeamConstants.NonceSize),new string('a',BeamConstants.SolutionSize));
                    await share.RecordBeamOutcome(accepted);
                    if(successfulWrites==2)
                    {
                        var pending=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,pool.Id));
                        var hold=await db.Factory.RunTx((c,t)=>blocks.GetBeamSettlementBlockerAsync(c,t,pending,false,true,false,pending.Hash));
                        Assert.Equal("journal-awaiting-import",hold.Reason);
                        var unrelated=new Block {PoolId=pool.Id,BlockHeight=251,Miner="other",Created=pending.Created.AddMinutes(1)};
                        Assert.Null(await db.Factory.RunTx((c,t)=>blocks.GetBeamSettlementBlockerAsync(c,t,unrelated,false,true,false,null)));
                        Assert.NotNull(await db.Factory.RunTx((c,t)=>blocks.GetBeamSettlementBlockerAsync(c,t,unrelated,true,false,false,null)));
                        var hash=new string('b',64);
                        Assert.True(await BeamPayoutHandler.ClassifyCandidateAsync(pending,1000,new GetBlockHeaderResponse {
                            Height=250,BlockHash=hash,Pow=pending.Hash+"00000000"},
                            ()=>Task.FromResult(new GetBlockResponse {Height=250,Hash=hash,Subsidy=100000000})));
                        using var services=new ContainerBuilder().Build();
                        var balances=new BalanceRepository(mapper);
                        var writer=new PayoutManager(services,db.Factory,blocks,shares,balances,cfg,bus,
                            Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
                        var livePool=Substitute.For<IMiningPool>();
                        livePool.Config.Returns(pool);
                        var handler=Substitute.For<IPayoutHandler>();
                        handler.UpdateBlockRewardBalancesAsync(Arg.Any<IDbConnection>(),Arg.Any<IDbTransaction>(),
                            livePool,Arg.Any<Block>(),Arg.Any<CancellationToken>()).Returns(Task.FromResult(1m));
                        await writer.RunBlockUpdateTransactionAsync(pool,pending,(c,t)=>writer.ApplyConfirmedBlockAsync(c,t,livePool,
                            pending,handler,new SOLOPaymentScheme(shares,balances),default));
                        Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",pool));
                        Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",pool));
                    }
                    Assert.Equal(0,notifications);
                    await origin.StopAsync(default);
                }
                var duplicate=Path.Combine(Directory.CreateDirectory(Path.Combine(dir.FullName,"copy")).FullName,"shares.txt");
                File.Copy(cfg.ShareRecoveryFile,duplicate);
                var outcomeOnly=Path.Combine(Directory.CreateDirectory(Path.Combine(dir.FullName,"outcome-only")).FullName,"shares.txt");
                // Same node result, different file manifest: exercise the database
                // transition guard, not just the whole-file recovery receipt.
                var note=File.ReadLines(duplicate).Single(line=>line.StartsWith("{",StringComparison.Ordinal) &&
                    Newtonsoft.Json.Linq.JObject.Parse(line).Properties().Any(p=>p.Name.Equals("BeamJournalOutcome",StringComparison.OrdinalIgnoreCase)));
                await File.WriteAllTextAsync(outcomeOnly,note+Environment.NewLine);
                using var recovery=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cfg,bus);
                if(successfulWrites==2 && !redirected)
                {
                    // This file spans two origins. The outcome refers to the already
                    // posted share; the other record has never been imported.
                    var mixed=Path.Combine(dir.FullName,"mixed-rebind.txt");
                    var extra=new Miningcore.Blockchain.Share {PoolId=pool.Id,BlockHeight=1,Miner="extra",IpAddress="",
                        Created=DateTime.UtcNow,Difficulty=1,NetworkDifficulty=1,RecoveryOriginLedger="unverified"};
                    await File.WriteAllLinesAsync(mixed,[note,Newtonsoft.Json.JsonConvert.SerializeObject(extra)]);
                    await Assert.ThrowsAsync<InvalidDataException>(()=>recovery.RecoverSharesAsync(mixed));
                    var pending=new ShareRecoveryImportState(mixed,cfg.ShareRecoveryStateDirectory).TryRead();
                    await db.Observer.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,ipaddress,created)
                        SELECT poolid,blockheight,miner,difficulty,networkdifficulty,'',created FROM shares WHERE poolid=@Id",pool);
                    await Assert.ThrowsAsync<InvalidDataException>(()=>recovery.RecoverSharesAsync(mixed,rebind:"inspect"));
                    await db.Observer.ExecuteAsync("DELETE FROM shares WHERE poolid=@Id AND beamproof IS NULL",pool);
                    await recovery.RecoverSharesAsync(mixed,rebind:"inspect");
                    var dest=await RecoveryJournalOrigins.DestinationAsync(shares,db.Observer,null,pending.Origins,['i']);
                    var token=RecoveryJournalOrigins.Hash(string.Join("\n",ShareRecoveryFatalState.ComputeRecoveryPathHash(mixed),
                        pending.FileHash,pending.RecordCount,pending.Phase,pending.Ledger,pending.Ledger,"manifest-absent",pending.Origins,dest));
                    await recovery.RecoverSharesAsync(mixed,rebind:token);
                    await recovery.RecoverSharesAsync(mixed);
                    Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id AND miner='extra'",pool));
                    await db.Observer.ExecuteAsync("DELETE FROM shares WHERE poolid=@Id AND miner='extra'",pool);
                }
                await recovery.RecoverSharesAsync(cfg.ShareRecoveryFile);
                Assert.Equal(accepted ? "pending" : "orphaned",await db.Observer.QuerySingleAsync<string>(
                    "SELECT status FROM blocks WHERE poolid=@Id",pool));
                Assert.Equal(accepted,await db.Observer.QuerySingleAsync<bool>("SELECT type IS NULL FROM blocks WHERE poolid=@Id",pool));
                Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",pool));
                Assert.Equal(accepted ? 1 : 0,notifications);
                Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE poolid=@Id",pool));
                await recovery.RecoverSharesAsync(duplicate);
                await recovery.RecoverSharesAsync(outcomeOnly);
                Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",pool));
                Assert.Equal(accepted ? 1 : 0,notifications);
                var opposite=Newtonsoft.Json.Linq.JObject.Parse(note);
                opposite.Properties().Single(p=>p.Name.Equals("BeamJournalOutcome",StringComparison.OrdinalIgnoreCase)).Value=!accepted;
                var conflictFile=Path.Combine(Directory.CreateDirectory(Path.Combine(dir.FullName,"conflict")).FullName,"shares.txt");
                await File.WriteAllLinesAsync(conflictFile,successfulWrites==1
                    ? new[]{note,opposite.ToString(Newtonsoft.Json.Formatting.None)}
                    : new[]{opposite.ToString(Newtonsoft.Json.Formatting.None)});
                await recovery.RecoverSharesAsync(conflictFile);
                Assert.Equal(3,await db.Observer.QuerySingleAsync<int>("SELECT outcomes FROM beam_proof_claims WHERE poolid=@Id",pool));
                Assert.Equal("quarantined",await db.Observer.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid=@Id",pool));
                var future=new Block {PoolId=pool.Id,BlockHeight=251,Created=DateTime.UtcNow.AddMinutes(1),Miner="unrelated"};
                var conflict=await db.Factory.RunTx((c,t)=>blocks.GetBeamSettlementBlockerAsync(c,t,future,false,true,false,null));
                Assert.Equal("conflicting-node-outcomes",conflict.Reason);
            }
            finally { dir.Delete(true); }
        }
    }

    private static async Task CheckUnknownOutcomeLedgerAsync(BitcoinBlake2bLedgerProbe db,BlockRepository blocks,ShareRepository shares)
    {
        var dir=Directory.CreateTempSubdirectory("beam-unknown-ledger-");
        try
        {
            var pool=new PoolConfig {Id="unknown-ledger",Template=new BeamCoinTemplate()};
            var cfg=new ClusterConfig {Pools=[pool],PaymentProcessing=new(),ShareRecoveryFile=Path.Combine(dir.FullName,"shares.txt"),
                ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
            var mapper=AutoMapperFactory.CreateMapper();
            var bus=new MessageBus();
            var online=Substitute.For<IConnectionFactory>();
            var share=new Miningcore.Blockchain.Share {PoolId=pool.Id,BlockHeight=250,Miner="finder",IpAddress="",
                IsBlockCandidate=true,Difficulty=1,NetworkDifficulty=2,Created=DateTime.UtcNow};
            var nonce=new string('0',BeamConstants.NonceSize);
            var solution=new string('a',BeamConstants.SolutionSize);
            var proof=solution+nonce;
            var opens=0;
            async Task<IDbConnection> Open()
            {
                var call=Interlocked.Increment(ref opens);
                if(call==2) throw new TimeoutException("before materialization");
                var con=await db.Factory.OpenConnectionAsync();
                if(call==3)
                    await con.ExecuteAsync(@"CREATE TEMP TABLE blocks AS SELECT * FROM blocks WITH NO DATA;
                        INSERT INTO pg_temp.blocks(poolid,blockheight,miner,created,networkdifficulty,hash,transactionconfirmationdata)
                        VALUES(@PoolId,@BlockHeight,@Miner,@Created,@NetworkDifficulty,@proof,@marker)",
                        new {share.PoolId,share.BlockHeight,share.Miner,share.Created,share.NetworkDifficulty,proof,
                            marker=BeamDeferredCredit.Accepted(proof,share.Difficulty)});
                return con;
            }
            online.OpenConnectionAsync().Returns(_=>Open());
            using(var origin=new ShareRecorder(online,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cfg,bus))
            {
                await origin.StartAsync(default);
                await BeamDeferredCredit.PersistCurrentAsync(bus,share,nonce,solution);
                await share.RecordBeamOutcome(null);
                Assert.Equal(3,opens);
                Assert.True(await db.Observer.QuerySingleAsync<bool>("SELECT outcomepending FROM beam_journal_receipts WHERE poolid=@Id",pool));
                Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id",pool));
                var next=new Block {PoolId=pool.Id,BlockHeight=251,Miner="other",Created=share.Created.AddMinutes(1)};
                var hold=await db.Factory.RunTx((c,t)=>blocks.GetBeamSettlementBlockerAsync(c,t,next,false,true,false,null));
                Assert.NotNull(hold);
                await origin.StopAsync(default);
            }
            using var recovery=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cfg,bus);
            await recovery.RecoverSharesAsync(cfg.ShareRecoveryFile);
            Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id",pool));
            Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",pool));
            using var live=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cfg,bus);
            await live.StartAsync(default);
            var later=share.SnapshotForBeamReceipt();
            later.BlockHeight++;
            later.Created=DateTime.UtcNow;
            await BeamDeferredCredit.PersistCurrentAsync(bus,later,nonce,solution);
            await db.Observer.ExecuteAsync(@"CREATE TEMP TABLE saved_credit AS SELECT * FROM shares WHERE poolid=@PoolId AND blockheight=@BlockHeight;
                DELETE FROM shares WHERE poolid=@PoolId AND blockheight=@BlockHeight",later);
            await later.RecordBeamOutcome(null);
            var laterRound=new Block {PoolId=pool.Id,BlockHeight=252,Miner="other",Created=later.Created.AddMinutes(1)};
            Assert.NotNull(await db.Factory.RunTx((c,t)=>blocks.GetBeamSettlementBlockerAsync(c,t,laterRound,false,true,false,null)));
            Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM beam_journal_receipts WHERE poolid=@PoolId AND height=@BlockHeight AND observed IS NULL",later));
            await db.Observer.ExecuteAsync("INSERT INTO shares SELECT * FROM saved_credit");
            await later.RecordBeamOutcome(null);
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM beam_journal_receipts WHERE poolid=@PoolId AND height=@BlockHeight",later));
            await live.StopAsync(default);
        }
        finally { dir.Delete(true); }
    }

    private static async Task CheckHistoricalWindowsAsync(BitcoinBlake2bLedgerProbe db,BlockRepository blocks)
    {
        const string id="history-probe";
        var epoch=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        await db.Observer.ExecuteAsync(@"INSERT INTO beam_receipt_gate VALUES(@id,100000);
            INSERT INTO beam_receipt_windows(poolid,height,earliest,revision)
            SELECT @id,i,@epoch + i * interval '1 minute',i FROM generate_series(1,100000) i;
            INSERT INTO blocks(poolid,blockheight,created,status,transactionconfirmationdata,networkdifficulty,hash)
                SELECT @id,height,earliest,'confirmed',height::text,1,repeat('a',64) FROM beam_receipt_windows WHERE poolid=@id;
            UPDATE beam_receipt_windows w SET allocatedmarker=jsonb_build_array('ordinary-v1',b.id,lower(b.hash),b.transactionconfirmationdata)::text
                FROM blocks b WHERE w.poolid=@id AND b.poolid=w.poolid AND b.blockheight=w.height;
            ANALYZE blocks; ANALYZE beam_receipt_windows",new {id,epoch});
        Assert.False(await blocks.HasBeamOutcomeConflictAsync(db.Observer,null,id));
        var admission=await db.Observer.QueryAsync<string>("EXPLAIN (ANALYZE, BUFFERS) "+BlockRepository.BeamConflictSql,new {poolId=id});
        Console.WriteLine("Beam admission with 100,000 matching allocations:\n"+string.Join("\n",admission));
        var b=new Block {PoolId=id,BlockHeight=99500,Created=epoch.AddMinutes(99500)};
        var baseline=await db.Factory.RunTx((c,t)=>blocks.BeamRevisionAsync(c,t,b,false));
        Assert.Equal(99500L,baseline);
        await db.Factory.RunTx((c,t)=>blocks.FenceBeamShareBatchAsync(c,t,new Block {
            PoolId=id,BlockHeight=100001,Created=epoch.AddMinutes(16)}));
        var plan=string.Join("\n",await db.Observer.QueryAsync<string>("EXPLAIN (ANALYZE, BUFFERS) "+BlockRepository.BeamWindowRevisionSql,
            new {b.PoolId,height=(long)b.BlockHeight,b.Created,solo=false}));
        Console.WriteLine(plan);
        Assert.Contains("idx_beam_windows_revision",plan);
        using var tx=db.Observer.BeginTransaction();
        var sw=Stopwatch.StartNew();
        Assert.Equal(100001L,await blocks.BeamRevisionAsync(db.Observer,tx,b,true));
        tx.Commit();
        Console.WriteLine($"100,001 Beam heights, final seal through commit: {sw.Elapsed.TotalMilliseconds:F3} ms");
    }

    private static async Task CheckRelayRecoveryBoundaryAsync(BitcoinBlake2bLedgerProbe db)
    {
        var dir=Directory.CreateTempSubdirectory("relay-journal-boundary-");
        var bus=new MessageBus();
        var pool=new PoolConfig {Id="relay-boundary"};
        var cfg=new ClusterConfig {Pools=[pool],ShareRelays=[new ShareRelayEndpointConfig {Url="tcp://127.0.0.1:1"}],
            ShareRecoveryFile=Path.Combine(dir.FullName,"shares.txt"),ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
        using var receiver=new ShareReceiver(cfg,new Miningcore.Tests.Util.MockMasterClock {CurrentTime=DateTime.UtcNow},bus,
            TimeSpan.FromMilliseconds(20),TimeSpan.FromMilliseconds(50));
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var seen=new System.Collections.Generic.List<Miningcore.Blockchain.Share>();
        using var listen=bus.Listen<Miningcore.Blockchain.Share>().Subscribe(seen.Add);
        try
        {
            await receiver.StartAsync(deadline.Token);
            var miningPool=Substitute.For<IMiningPool>();
            miningPool.Config.Returns(pool);
            bus.SendMessage(new PoolStatusNotification {Pool=miningPool,Status=PoolStatus.Online});
            while(receiver.AttachedPoolCount==0) await Task.Delay(10,deadline.Token);
            foreach(var outcome in new bool?[]{false,null})
            {
                var sample=new Miningcore.Blockchain.Share {PoolId=pool.Id,Miner=outcome.HasValue ? "invalid" : "valid",
                    IpAddress="",Difficulty=1,NetworkDifficulty=2,BlockHeight=1,BeamJournalOutcome=outcome};
                using var msg=new ZeroMQ.ZMessage {new ZeroMQ.ZFrame(pool.Id),new ZeroMQ.ZFrame((uint)ShareRelay.WireFormat.Json),
                    new ZeroMQ.ZFrame(Newtonsoft.Json.JsonConvert.SerializeObject(sample))};
                foreach(var frame in msg) frame.Position=0; // socket delivery starts frames at offset zero
                await receiver.ProcessMessageAsync("fixture",msg);
            }
            Assert.Equal("valid",Assert.Single(seen).Miner);
            var mapper=AutoMapperFactory.CreateMapper();
            using var recorder=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                new ShareRepository(mapper),new BlockRepository(mapper),cfg,bus);
            await recorder.WriteRecoveryJournalAsync(seen);
            await recorder.RecoverSharesAsync(cfg.ShareRecoveryFile);
            Assert.Equal("valid",await db.Observer.QuerySingleAsync<string>("SELECT miner FROM shares WHERE poolid=@Id",pool));
        }
        finally { await receiver.StopAsync(default); dir.Delete(true); }
    }

    private static async Task CheckMultiHeightImportAsync(BitcoinBlake2bLedgerProbe db)
    {
        var pool=new PoolConfig {Id="many-heights",Template=new BeamCoinTemplate()};
        var mapper=AutoMapperFactory.CreateMapper();
        var dir=Directory.CreateTempSubdirectory("beam-import-locks-");
        try
        {
            await db.Observer.ExecuteAsync(@"CREATE TABLE lock_samples(n integer);
                CREATE FUNCTION sample_import_locks() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN INSERT INTO lock_samples SELECT count(*) FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory';
                RETURN NEW; END $$;
                CREATE TRIGGER sample AFTER INSERT ON blocks FOR EACH ROW
                    WHEN (NEW.poolid='many-heights') EXECUTE FUNCTION sample_import_locks()");
            var cfg=new ClusterConfig {Pools=[pool],ShareRecoveryFile=Path.Combine(dir.FullName,"active.txt"),
                ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
            using var recorder=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                new ShareRepository(mapper),new BlockRepository(mapper),cfg,new MessageBus());
            var start=DateTime.UtcNow.AddDays(-6);
            var records=Enumerable.Range(1,128).Select(i=>Newtonsoft.Json.JsonConvert.SerializeObject(new Miningcore.Blockchain.Share {
                PoolId=pool.Id,BlockHeight=i*60,Miner="finder",IpAddress="",IsBlockCandidate=true,Difficulty=1,NetworkDifficulty=2,
                Created=start.AddHours(i),BlockHash=new string('a',BeamConstants.SolutionSize+BeamConstants.NonceSize),
                TransactionConfirmationData=(i*60).ToString(System.Globalization.CultureInfo.InvariantCulture)})).ToArray();
            foreach(var name in new[]{"first","replay"})
            {
                var path=Path.Combine(Directory.CreateDirectory(Path.Combine(dir.FullName,name)).FullName,"shares.txt");
                await File.WriteAllLinesAsync(path,records);
                await recorder.RecoverSharesAsync(path);
                Assert.Equal(records.Length,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",pool));
                Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",pool));
            }
            Assert.Equal(records.Length,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM lock_samples"));
            var peak=await db.Observer.ExecuteScalarAsync<int>("SELECT max(n) FROM lock_samples");
            Console.WriteLine($"Beam recovery: {records.Length} heights; peak {peak} transaction advisory locks");
            Assert.InRange(peak,1,6);
        }
        finally { dir.Delete(true); }
    }

    private static async Task ImportCrashReceiptAsync(BitcoinBlake2bLedgerProbe db, PoolConfig pool, AutoMapper.IMapper mapper,
        ShareRepository shares, BlockRepository blocks, IMessageBus bus)
    {
        var records=await db.Observer.QueryAsync<string>("SELECT record FROM beam_journal_receipts WHERE poolid=@Id",pool);
        var dir=Directory.CreateTempSubdirectory("beam-crash-import-");
        try
        {
            var cfg=new ClusterConfig {Pools=[pool],ShareRecoveryFile=Path.Combine(dir.FullName,"active.txt"),
                ShareRecoveryStateDirectory=Path.Combine(dir.FullName,"state")};
            Assert.NotEmpty(records);
            using var recorder=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cfg,bus);
            foreach(var explicitReview in new[]{false,true})
            {
                var path=Path.Combine(Directory.CreateDirectory(Path.Combine(dir.FullName,explicitReview.ToString())).FullName,"shares.txt");
                await File.WriteAllLinesAsync(path,records);
                await recorder.RecoverSharesAsync(path,reconcileLostBeamReplies:explicitReview);
                Assert.Equal(!explicitReview,await db.Observer.ExecuteScalarAsync<bool>(
                    "SELECT EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@Id AND outcomepending)",pool));
            }
        }
        finally { dir.Delete(true); }
    }

    private static async Task CrashAfterFrameAsync(BitcoinBlake2bLedgerProbe db, Miningcore.Blockchain.Share evidence)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var node = new TcpListener(IPAddress.Loopback,0);
        node.Start();
        var dir = Directory.CreateTempSubdirectory("beam-intent-");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute=false, CreateNoWindow=true };
        foreach(var arg in new[]{Path.Combine(AppContext.BaseDirectory,"Miningcore.Tests.ProcessHost.dll"),"beam-intent",
            ((IPEndPoint)node.LocalEndpoint).Port.ToString(),dir.FullName}) start.ArgumentList.Add(arg);
        start.Environment["MININGCORE_TEST_POSTGRES"] = new Npgsql.NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES")) {
            SearchPath = await db.Observer.QuerySingleAsync<string>("SELECT current_schema()") + ",public" }.ConnectionString;
        start.Environment["MININGCORE_TEST_BEAM_RECEIPT"] = Newtonsoft.Json.JsonConvert.SerializeObject(evidence);
        using var child = Process.Start(start);
        try
        {
            using var peer = await node.AcceptTcpClientAsync(limit.Token);
            using var reader = new StreamReader(peer.GetStream());
            Assert.NotNull(await reader.ReadLineAsync(limit.Token));
            await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes("{\"method\":\"result\",\"id\":\"login\",\"code\":0}\n{\"method\":\"job\",\"id\":\"work\"}\n"),limit.Token);
            var frame = Newtonsoft.Json.Linq.JObject.Parse(await reader.ReadLineAsync(limit.Token));
            Assert.Equal(evidence.BlockHash,(string)frame["output"] + (string)frame["nonce"]);
            child.Kill();
            await child.WaitForExitAsync(limit.Token);
            Assert.False(node.Pending());
        }
        finally
        {
            if(!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
            dir.Delete(true);
        }
    }

    [PostgresIntegrationFact]
    public async Task MissingFirstProofRetainsBothRoundsUntilOrderedSettlement()
    {
        await using var db = await BitcoinBlake2bLedgerProbe.CreateAsync(fullSchema: true);
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var shares = new ShareRepository(mapper);
        var balances = new BalanceRepository(mapper);
        using var services = new ContainerBuilder().Build();
        var cluster = new ClusterConfig { PaymentProcessing = new ClusterPaymentProcessingConfig() };
        var bus = Substitute.For<IMessageBus>();
        var notices = new ManualTimeProvider();
        var lease = Substitute.For<IPayoutManagerLease>();
        lease.TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(),Arg.Any<WalletPayoutBatch>()).Returns(true);
        var manager = new PayoutManager(services, db.Factory, blocks, shares, balances, cluster,
            bus, lease, new ProcessStatus()) { BeamHoldClock = notices };
        var pool = Substitute.For<IMiningPool>();
        var config = new PoolConfig { Id = "beam", Template = new BeamCoinTemplate(),
            PaymentProcessing = new PoolPaymentProcessingConfig { PayoutScheme = PayoutScheme.PROP } };
        pool.Config.Returns(config);
        var handler = Substitute.For<IPayoutHandler>();
        handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c => c.Arg<double>());
        handler.UpdateBlockRewardBalancesAsync(Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            pool, Arg.Any<Block>(), Arg.Any<CancellationToken>()).Returns(c => Task.FromResult(c.Arg<Block>().Reward));
        IPayoutScheme scheme = new PROPPaymentScheme(db.Factory, shares, blocks, balances);
        var ct = CancellationToken.None;
        var start = DateTime.UtcNow.AddHours(-2);
        async Task<Block> Insert(int i, char digit, int? height = null, int? minute = null, string recipient = null)
        {
            var b = new Block { PoolId = config.Id, BlockHeight = (ulong)(height ?? (100 + i)), Miner = recipient ?? "miner-" + i,
                Hash = new string(digit, BeamConstants.SolutionSize + BeamConstants.NonceSize), Status = BlockStatus.Pending,
                Type = BeamConstants.UncertainBlockType, TransactionConfirmationData = i.ToString(),
                NetworkDifficulty = 1, Created = start.AddMinutes(minute ?? i) };
            Assert.True(await blocks.InsertAsync(db.Observer, null, b));
            var id = await db.Observer.QuerySingleAsync<long>("SELECT id FROM blocks WHERE poolid=@PoolId AND transactionconfirmationdata=@TransactionConfirmationData", b);
            return await db.Factory.RunTx((c,t) => blocks.GetBlockByIdForUpdateAsync(c,t,id));
        }
        async Task<bool> Classify(Block b, bool available)
        {
            var hash = new string('1', 64);
            return await BeamPayoutHandler.ClassifyCandidateAsync(b, 1000, available ?
                new GetBlockHeaderResponse { Height = b.BlockHeight, BlockHash = hash, Pow = b.Hash + "00000000" } : null,
                () => Task.FromResult(new GetBlockResponse { Height = b.BlockHeight, Hash = hash, Subsidy = 100000000 }));
        }
        Task Settle(Block b) => manager.RunBlockUpdateTransactionAsync(config, b,
            (c,t) => manager.ApplyConfirmedBlockAsync(c,t,pool,b,handler,scheme,ct));
        Task<int> CountShares() => db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares");
        Task<decimal> Balance(Block b) => balances.GetBalanceAsync(db.Observer,b.PoolId,b.Miner);

        config.Id="beam-rejection-between-passes";
        var stagingDir=Directory.CreateTempSubdirectory("beam-staged-negative-");
        try
        {
            var cfg=new ClusterConfig { Pools=[config], PaymentProcessing=new ClusterPaymentProcessingConfig(),
                ShareRecoveryFile=Path.Combine(stagingDir.FullName,"shares.txt"),
                ShareRecoveryStateDirectory=Path.Combine(stagingDir.FullName,"state") };
            var observationBus=new MessageBus();
            int found=0;
            using var observer=observationBus.Listen<BlockFoundNotification>().Subscribe(_=>found++);
            int rejectionAlerts=0;
            using var adminObserver=observationBus.Listen<AdminNotification>().Subscribe(n=>{
                if(n.Importance==AdminNotificationImportance.FinancialOrSecurity && n.Message.Contains("node-rejected"))
                    rejectionAlerts++;
            });
            using var recovery=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                shares,blocks,cfg,observationBus);
            var receipt=new Miningcore.Blockchain.Share {PoolId=config.Id,Miner="finder",IpAddress="",Created=start,
                BlockHeight=250,IsBlockCandidate=true,BlockOnly=true,Difficulty=2,NetworkDifficulty=4,
                BlockHash=new string('a',BeamConstants.NonceSize+BeamConstants.SolutionSize),
                BlockType=BeamConstants.UncertainBlockType,TransactionConfirmationData=BeamDeferredCredit.Encode(2)};
            await recovery.PersistSharesAsync([receipt]);
            var pending=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
            Assert.True(await Classify(pending,true));
            await Settle(pending);
            var ready=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
            Assert.StartsWith(BeamDeferredCredit.ReadyPrefix,ready.TransactionConfirmationData);
            Assert.True(await Classify(ready,true));
            // Pre-claims development deployments can have only the staged block.
            await db.Observer.ExecuteAsync("DELETE FROM beam_proof_claims WHERE poolid=@Id",config);
            var negative=receipt.SnapshotForBeamReceipt();
            negative.BeamJournalOutcome=false;
            await File.WriteAllTextAsync(cfg.ShareRecoveryFile,Newtonsoft.Json.JsonConvert.SerializeObject(negative)+Environment.NewLine);
            await recovery.RecoverSharesAsync(cfg.ShareRecoveryFile);
            Assert.Equal("pending",await db.Observer.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid=@Id",config));
            var restarted=new PayoutManager(services,db.Factory,blocks,shares,balances,cfg,observationBus,lease,new ProcessStatus());
            Task Retry() => restarted.RunBlockUpdateTransactionAsync(config,ready,
                (c,t)=>restarted.ApplyConfirmedBlockAsync(c,t,pool,ready,handler,scheme,ct));
            await Retry();
            Assert.Equal(1,rejectionAlerts);
            await Retry();
            Assert.Equal(1,rejectionAlerts); // stale classification did not transition again
            Assert.Equal("orphaned",await db.Observer.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid=@Id",config));
            var secondReceipt=receipt.SnapshotForBeamReceipt();
            secondReceipt.BlockHeight++; secondReceipt.Created=start.AddMinutes(1);
            await recovery.PersistSharesAsync([secondReceipt]);
            var secondPending=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
            Assert.True(await Classify(secondPending,true));
            await Settle(secondPending);
            ready=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
            Assert.True(await Classify(ready,true));
            await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,mapper.Map<Block>(secondReceipt),"second",false));
            await Retry();
            Assert.Equal(2,rejectionAlerts);
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",config));
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",config));
            Assert.Equal(0,found);
        }
        finally { stagingDir.Delete(true); }

        foreach(var sent in new[]{true,false})
        {
            config.Id="late-negative-"+sent;
            var originBus=new MessageBus();
            var noticesSeen=0;
            using var subscription=originBus.Listen<BlockFoundNotification>().Subscribe(_=>noticesSeen++);
            using var recorder=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                shares,blocks,new ClusterConfig {Pools=[config]},originBus);
            await recorder.StartAsync(ct);
            var candidate=new Miningcore.Blockchain.Share {PoolId=config.Id,Miner="late",Created=start,BlockHeight=250,
                IsBlockCandidate=true,Difficulty=1,NetworkDifficulty=2,IpAddress=""};
            await BeamLoginReadinessTests.ExerciseLateNegativeAsync(candidate,originBus,sent,async()=>{
                var b=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
                Assert.True(await Classify(b,true));
                await Settle(b);
                Assert.Equal(0m,await Balance(b));
            });
            var id=await db.Observer.QuerySingleAsync<long>("SELECT id FROM blocks WHERE poolid=@Id",config);
            var stale=await db.Factory.RunTx((c,t)=>blocks.GetBlockByIdForUpdateAsync(c,t,id));
            Assert.Equal(BlockStatus.Orphaned,stale.Status);
            stale.Status=BlockStatus.Pending; // remote writer's stale snapshot before the local negative
            Assert.True(await Classify(stale,true));
            await Settle(stale);
            await Settle(stale);
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",config));
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",config));
            Assert.Equal(0,noticesSeen);
            await recorder.StopAsync(ct);
        }
        config.Id="beam";

        var first = await Insert(1, 'a');
        var second = await Insert(2, 'b');
        await shares.BatchInsertAsync(db.Observer, null, new[] { first, second }.Select(b => new Miningcore.Persistence.Model.Share {
            PoolId = b.PoolId, BlockHeight = b.BlockHeight, Miner = b.Miner, IpAddress = "127.0.0.1",
            Created = b.Created, Difficulty = 1, NetworkDifficulty = 1 }).ToArray(), ct);
        Assert.False(await Classify(first, false));
        Assert.True(await Classify(second, true));
        second.BeamObservedTip = first.BlockHeight + 299;
        foreach(var shared in new[] { PayoutScheme.PPLNS, PayoutScheme.PPLNSBF, PayoutScheme.PROP })
        {
            config.PaymentProcessing.PayoutScheme = shared;
            await Settle(second);
            Assert.Equal(2, await CountShares());
        }
        Assert.Equal(2, await CountShares());
        Assert.Equal(0m, await Balance(first));
        Assert.Equal(0m, await Balance(second));
        void CheckEarlierAlerts(int count) => bus.Received(count).SendMessage(Arg.Is<AdminNotification>(n =>
            n.PoolId == "beam" && n.Message.Contains("earlier-pending")));
        CheckEarlierAlerts(0);
        second.BeamObservedTip++;
        await Settle(second);
        CheckEarlierAlerts(1);
        Assert.True(await Classify(first, true));
        await Settle(first);
        Assert.Equal(1, await CountShares());
        Assert.Equal(1m, await Balance(first));
        Assert.Equal(0m, await Balance(second));
        await Settle(second);
        await Settle(second); // retry must not pay twice
        Assert.Equal(0, await CountShares());
        Assert.Equal(1m, await Balance(first));
        Assert.Equal(1m, await Balance(second));

        // Historical settlement already pruned the shares: do not reconstruct an allocation.
        var missed = await Insert(0, 'c');
        var original = missed.Hash;
        Assert.True(await Classify(missed, true));
        await Settle(missed);
        var held = await db.Factory.RunTx((c,t) => blocks.GetBlockByIdForUpdateAsync(c,t,missed.Id));
        Assert.Equal(BlockStatus.Quarantined, held.Status);
        Assert.Equal(original, held.Hash);
        Assert.Equal(0m, await Balance(missed));
        var waiting = await Insert(3, 'd');
        Assert.True(await Classify(waiting, true));
        await Settle(waiting);
        await Settle(waiting);
        void CheckReminders(int count) => bus.Received(count).SendMessage(Arg.Is<AdminNotification>(n =>
            n.PoolId == "beam" && n.Importance == AdminNotificationImportance.FinancialOrSecurity &&
            n.Message.Contains("earlier-quarantined") && n.Message.Contains($"blocking row {missed.Id},")));
        CheckReminders(1);
        notices.AdvanceMonotonic(TimeSpan.FromMinutes(15));
        await Settle(waiting);
        CheckReminders(2);
        async Task AddShare(Block b) => await shares.BatchInsertAsync(db.Observer, null, new[] {
            new Miningcore.Persistence.Model.Share { PoolId = b.PoolId, BlockHeight = b.BlockHeight, Miner = b.Miner,
                IpAddress = "127.0.0.1", Created = b.Created, Difficulty = 1, NetworkDifficulty = 1 } }, ct);
        foreach(var mode in new[] { PayoutScheme.PROP, PayoutScheme.SOLO })
        {
            config.Id = "beam-duplicate-" + mode;
            config.PaymentProcessing.PayoutScheme = mode;
            if(mode == PayoutScheme.SOLO) scheme = new SOLOPaymentScheme(shares, balances);
            var one = await Insert(3, 'a', 200);
            var duplicate = await Insert(4, 'a', 200, recipient: mode == PayoutScheme.SOLO ? one.Miner : null);
            Assert.NotEqual(one.Id, duplicate.Id);
            await AddShare(one);
            await AddShare(duplicate);
            Assert.True(await Classify(one, true));
            Assert.True(await Classify(duplicate, true));
            await Task.WhenAll(Settle(one), Settle(duplicate));
            // A shared writer may have deferred while its predecessor was pending.
            await Settle(duplicate);
            var states = await db.Observer.QueryAsync<string>("SELECT status FROM blocks WHERE poolid=@Id ORDER BY status", config);
            Assert.Equal(new[] { "confirmed", "quarantined" }, states);
            Assert.Equal(1m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances WHERE poolid=@Id", config));
            Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            var expectedRemaining = mode==PayoutScheme.SOLO
                ? await db.Observer.ExecuteScalarAsync<int>(@"SELECT count(*) FROM blocks b WHERE b.poolid=@Id AND b.created>
                    (SELECT created FROM blocks WHERE poolid=@Id AND status='confirmed')",config) : 1;
            Assert.Equal(expectedRemaining, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id", config));
            if(mode == PayoutScheme.SOLO)
                Assert.Equal(1m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT amount FROM balances WHERE poolid=@PoolId AND address=@Miner", one));
        }
        foreach(var reverse in new[] {false, true})
        {
            config.Id = "beam-disputed-" + reverse;
            var a = await Insert(3, 'a', 200);
            var b = await Insert(4, 'a', 200);
            await AddShare(a);
            await AddShare(b);
            Assert.True(await Classify(a, true));
            Assert.True(await Classify(b, true));
            var ordered = reverse ? new[]{b,a} : new[]{a,b};
            foreach(var claim in ordered) await Settle(claim);
            await Task.WhenAll(Settle(a), Settle(b));
            foreach(var claim in ordered)
            {
                Assert.Equal(0m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT coalesce(sum(amount),0) FROM balances WHERE poolid=@PoolId AND address=@Miner", claim));
                Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId AND miner=@Miner", claim));
                Assert.Equal("pending", await db.Observer.QuerySingleAsync<string>("SELECT status FROM blocks WHERE id=@Id", claim));
            }
            Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            bus.Received(1).SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == config.Id &&
                n.Message.Contains("conflicting-solo-recipient") && n.Message.Contains($"row {ordered[0].Id} at") &&
                n.Message.Contains($"blocking row {ordered[1].Id},")));
            var later = await Insert(5, 'c', 201, recipient: a.Miner);
            foreach(var h in new[] {197,198,199})
                await shares.BatchInsertAsync(db.Observer, null, new[] {new Miningcore.Persistence.Model.Share {
                    PoolId = a.PoolId, Miner = a.Miner, BlockHeight = (ulong)h, Created = a.Created.AddSeconds(h-200),
                    IpAddress = "127.0.0.1", Difficulty = 1, NetworkDifficulty = 1 }}, ct);
            Task<double?> Effort() => shares.GetMinerShareDifficultyBetweenAsync(db.Observer, a.PoolId,
                a.Miner, a.Created.AddMinutes(-1), a.Created, ct);
            var before = await Effort();
            Assert.Equal(4d, before);
            await AddShare(later);
            Assert.True(await Classify(later, true));
            await Settle(later);
            await Settle(later);
            Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            Assert.Equal(1m, await db.Observer.QuerySingleAsync<decimal>("SELECT amount FROM balances WHERE poolid=@PoolId AND address=@Miner", a));
            foreach(var claim in ordered)
                Assert.Equal(claim.Id == a.Id ? new long[] {197,198,199,200} : new long[] {200},
                    await db.Observer.QueryAsync<long>("SELECT blockheight FROM shares WHERE poolid=@PoolId AND miner=@Miner ORDER BY blockheight", claim));
            Assert.Equal(before, await Effort());
        }
        config.Id = "beam-consecutive-solo";
        var outstanding = await Insert(0, 'a', 500, recipient: "frequent");
        await AddShare(outstanding);
        for(var i = 1; i <= 16; i++)
        {
            var next = await Insert(i, 'b', 500 + i, recipient: "frequent");
            await AddShare(next);
            Assert.True(await Classify(outstanding, true));
            await Settle(outstanding);
            await Settle(outstanding);
            Assert.Equal(new[]{(long)next.BlockHeight}, await db.Observer.QueryAsync<long>(
                "SELECT blockheight FROM shares WHERE poolid=@Id", config));
            Assert.Equal(1d, await shares.GetMinerShareDifficultyBetweenAsync(db.Observer, config.Id,
                "frequent", outstanding.Created, next.Created, ct));
            Assert.Equal(i, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            outstanding = next;
        }

        foreach(var mode in new[]{ PayoutScheme.PROP, PayoutScheme.PPLNS, PayoutScheme.PPLNSBF, PayoutScheme.SOLO })
        foreach(var matches in new[]{ false, true })
        {
            config.Id = $"beam-deferred-{mode}-{matches}";
            config.PaymentProcessing.PayoutScheme = mode;
            config.PaymentProcessing.PayoutSchemeConfig = Newtonsoft.Json.Linq.JObject.FromObject(new { factor = 0.5m, blockFinderPercentage = 5m });
            scheme = mode switch {
                PayoutScheme.PPLNS => new PPLNSPaymentScheme(db.Factory, shares, blocks, balances),
                PayoutScheme.PPLNSBF => new PPLNSBFPaymentScheme(db.Factory, shares, blocks, balances),
                PayoutScheme.PROP => new PROPPaymentScheme(db.Factory, shares, blocks, balances),
                _ => new SOLOPaymentScheme(shares, balances) };
            cluster.Pools = new[] {config};
            using var recorder = new ShareRecorder(db.Factory, mapper, new Newtonsoft.Json.JsonSerializerSettings(),
                shares, blocks, cluster, bus);
            var proof = new string('a', BeamConstants.SolutionSize + BeamConstants.NonceSize);
            var evidence = new Miningcore.Blockchain.Share { PoolId = config.Id, BlockHeight = 250, Miner = "winner",
                Difficulty = 2, NetworkDifficulty = 4, Created = start, BlockOnly = true, IsBlockCandidate = true,
                BlockHash = proof, BlockType = BeamConstants.UncertainBlockType, TransactionConfirmationData = BeamDeferredCredit.Encode(2) };
            if(mode == PayoutScheme.SOLO)
            {
                await CrashAfterFrameAsync(db,evidence);
                await ImportCrashReceiptAsync(db,config,mapper,shares,blocks,bus);
            }
            else await recorder.PersistSharesAsync(new[]{evidence});
            Task<int> CreditRows() => db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id", config);
            async Task<Block> Load() => Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer, config.Id));
            var pending = await Load();
            Assert.Equal(BeamConstants.UncertainBlockType, pending.Type);
            Assert.Equal(0, await CreditRows());
            async Task Observe(Block block) => Assert.True(await BeamPayoutHandler.ClassifyCandidateAsync(block, 600,
                new GetBlockHeaderResponse {Height=250, BlockHash=new string('a',64), Pow=(matches ? proof : new string('b',proof.Length))+"00000000"},
                () => Task.FromResult(new GetBlockResponse {Height=250, Hash=new string('a',64), Subsidy=100000000})));
            await Observe(pending);
            if(!matches)
            {
                Assert.Equal(BlockStatus.Orphaned, pending.Status);
                await manager.RunBlockUpdateTransactionAsync(config, pending, (c,t) => blocks.UpdateBlockAsync(c,t,pending));
                Assert.Equal(0, await CreditRows());
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
                continue;
            }
            // External accounting does not start a financial writer: even mature
            // evidence stays pending while pool payments are disabled.
            config.Enabled = true;
            config.PaymentProcessing.Enabled = false;
            manager.AttachPool(pool);
            await manager.ProcessPoolsAsync(ct);
            Assert.Equal(0, await CreditRows());
            Assert.Equal(evidence.TransactionConfirmationData, (await Load()).TransactionConfirmationData);
            await Task.WhenAll(recorder.PersistSharesAsync(new[]{evidence}), recorder.PersistSharesAsync(new[]{evidence}));
            Assert.Equal(pending.Id, (await Load()).Id);
            // A pre-upgrade writer could already have appended an identical pending row.
            await db.Observer.ExecuteAsync(@"INSERT INTO blocks (poolid,blockheight,networkdifficulty,status,type,
                transactionconfirmationdata,miner,reward,source,hash,created)
                SELECT poolid,blockheight,networkdifficulty,status,type,transactionconfirmationdata,miner,reward,source,hash,created
                FROM blocks WHERE id=@Id", pending);
            var replayed = (await blocks.GetPendingBlocksForPoolAsync(db.Observer, config.Id)).Single(b => b.Id != pending.Id);
            if(mode==PayoutScheme.PPLNS)
            {
                Assert.True(pending.Id<replayed.Id);
                var newer=(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id)).Single(b=>b.Id==replayed.Id);
                await Observe(newer);
                // Pause intake after it owns the lower id. Concurrent settlement
                // must yield before taking the higher id or deleting its sibling.
                using var intake=db.Observer.BeginTransaction();
                await db.Observer.ExecuteAsync("SELECT id FROM blocks WHERE id=@Id FOR UPDATE",pending,intake);
                await Settle(newer).WaitAsync(TimeSpan.FromSeconds(3));
                await blocks.RecordBeamOutcomeAsync(db.Observer,intake,mapper.Map<Block>(evidence),"duplicate-rejection",false);
                Assert.Equal(2,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id AND status='orphaned'",config,intake));
                intake.Rollback();
                using var claimFirst=db.Observer.BeginTransaction();
                var origin=mapper.Map<Block>(evidence);
                await blocks.RecordBeamOutcomeAsync(db.Observer,claimFirst,origin,"duplicate-acceptance",true);
                await Settle(newer).WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(2,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id",config,claimFirst));
                await blocks.RecordBeamOutcomeAsync(db.Observer,claimFirst,origin,"duplicate-rejection",false);
                Assert.Equal(2,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id AND status='quarantined'",config,claimFirst));
                claimFirst.Rollback();
            }
            // Exercise the ordering in which the pre-upgrade duplicate wins.
            // Settlement must carry the original receipt binding to the survivor.
            if(mode==PayoutScheme.SOLO)
            {
                await db.Factory.RunTx(async(c,t)=>{
                    await blocks.LockBeamSettlementAsync(c,t,config.Id);
                    await blocks.CollapsePendingBeamReplaysAsync(c,t,replayed);
                });
                Assert.Equal(replayed.Id,await db.Observer.QuerySingleAsync<long>("SELECT blockid FROM beam_proof_claims WHERE poolid=@Id",new {config.Id}));
            }
            await Observe(replayed);
            await Task.WhenAll(Settle(pending), Settle(replayed));
            Assert.Equal(0, await CreditRows()); // provisional weight is not public
            await recorder.PersistSharesAsync(new[]{evidence}); // restart after private observation
            var row = await Load();
            Assert.StartsWith(BeamDeferredCredit.ReadyPrefix, row.TransactionConfirmationData);
            if(mode==PayoutScheme.PPLNS)
            {
                await db.Observer.ExecuteAsync("UPDATE blocks SET type=NULL WHERE id=@Id",row);
                var malformed=await Load();
                await Observe(malformed);
                await Settle(malformed);
                Assert.True(await blocks.HasBeamOutcomeConflictAsync(db.Observer,null,config.Id));
                Assert.Equal(0,await CreditRows());
                Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@Id",config));
                Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_receipt_windows WHERE poolid=@Id AND allocatedmarker IS NOT NULL",config));
                await db.Observer.ExecuteAsync("UPDATE blocks SET type='beam-submission-uncertain',status='pending' WHERE id=@Id",row);
            }
            await Observe(row);
            // Inside the financial transaction the share exists; an external exporter
            // still sees none. A failed allocation rolls back the share and marker together.
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunBlockUpdateTransactionAsync(config,row,async (c,t) =>
            {
                Assert.Equal(2d, await c.QuerySingleAsync<double>("SELECT difficulty FROM shares WHERE poolid=@Id",config,t));
                Assert.Equal(BeamDeferredCredit.ProofKey(250,proof),await c.QuerySingleAsync<string>(
                    "SELECT beamproof FROM shares WHERE poolid=@Id",config,t));
                Assert.Equal(0,await CreditRows());
                return false;
            }));
            await Settle(row);
            await Settle(row);
            await recorder.PersistSharesAsync(new[]{evidence}); // replay after reward and cleanup
            Assert.Empty(await blocks.GetPendingBlocksForPoolAsync(db.Observer, config.Id));
            Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            Assert.Equal(1m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances WHERE poolid=@Id", config));
            if(mode==PayoutScheme.SOLO)
            {
                Assert.Equal(0,await CreditRows());
                var canonical=await db.Observer.QuerySingleAsync<(string Hash,string Marker)>(
                    "SELECT hash,transactionconfirmationdata FROM blocks WHERE poolid=@Id AND status='confirmed'",config);
                await db.Observer.ExecuteAsync(@"UPDATE blocks SET status='pending',type='beam-submission-uncertain',
                    hash=@proof,transactionconfirmationdata=@ready WHERE poolid=@Id",
                    new {config.Id,proof,ready=BeamDeferredCredit.Ready(evidence.TransactionConfirmationData)});
                var rolledBackBlock=await Load();
                await Observe(rolledBackBlock);
                await Settle(rolledBackBlock);
                Assert.True(await blocks.HasBeamOutcomeConflictAsync(db.Observer,null,config.Id));
                Assert.Equal(0,await CreditRows());
                Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",config));
                Assert.Equal(1m,await Balance(rolledBackBlock));
                await db.Observer.ExecuteAsync(@"UPDATE blocks SET status='confirmed',type=NULL,hash=@Hash,
                    transactionconfirmationdata=@Marker WHERE poolid=@Id",new {config.Id,canonical.Hash,canonical.Marker});
            }
            if(mode is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF)
            {
                var rival=evidence.SnapshotForBeamReceipt();
                rival.Miner="late-rival"; rival.Created=start.AddMinutes(5);
                var claim=mapper.Map<Block>(rival);
                await db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,config.Id,"rival","fixture",claim));
                Assert.Equal(0,await CreditRows());
                await recorder.PersistSharesAsync(new[]{rival});
                await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,config.Id,"rival"));
            }
            var next = await Insert(3,'b',251,recipient:"next");
            var ordinaryProof=next.Hash;
            var ordinaryMarker=BeamDeferredCredit.Accepted(ordinaryProof,1);
            await db.Observer.ExecuteAsync("UPDATE blocks SET transactionconfirmationdata=@ordinaryMarker WHERE id=@Id",new {next.Id,ordinaryMarker});
            next.TransactionConfirmationData=ordinaryMarker;
            await AddShare(next);
            Assert.True(await Classify(next,true));
            await Settle(next);
            await Settle(next);
            Assert.Equal(2m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances WHERE poolid=@Id", config));
            Assert.Equal(2, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id AND status='confirmed'", config));
            if(mode==PayoutScheme.SOLO)
            {
                Assert.False(await blocks.HasBeamOutcomeConflictAsync(db.Observer,null,config.Id));
                await db.Observer.ExecuteAsync(@"UPDATE blocks SET status='pending',type='beam-submission-uncertain',
                    hash=@ordinaryProof WHERE id=@Id", new {next.Id,ordinaryProof});
                var rewound=await Load();
                Assert.True(await Classify(rewound,true));
                await Settle(rewound);
                Assert.True(await blocks.HasBeamOutcomeConflictAsync(db.Observer,null,config.Id));
                Assert.Equal(1m,await Balance(next));
                Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@PoolId AND address=@Miner",next));
            }
            if(mode is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF)
            {
                Assert.Equal(1m,await balances.GetBalanceAsync(db.Observer,config.Id,evidence.Miner));
                var distinct=evidence.SnapshotForBeamReceipt();
                distinct.BlockOnly=false; distinct.BlockType=null; distinct.BlockHash=new string('d',proof.Length);
                distinct.TransactionConfirmationData="250"; distinct.Miner="new-finder"; distinct.IpAddress="";
                await recorder.PersistSharesAsync(new[]{distinct,distinct});
                Assert.Equal(1,await db.Observer.QuerySingleAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId AND miner=@Miner",distinct));
            }

            foreach(var reverse in new[]{false,true})
            {
                config.Id = $"conflict-{mode}-{reverse}";
                evidence.PoolId = config.Id;
                await recorder.PersistSharesAsync(new[]{evidence});
                var provisional = await Load();
                await Observe(provisional);
                await Settle(provisional);
                Assert.Equal(0, await CreditRows());
                var competitor = await Insert(3,'a',250,minute:reverse ? -1 : 1,recipient:"other");
                var deferred = (await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id)).Single(b => b.Id != competitor.Id);
                await Observe(deferred);
                await Observe(competitor);
                await Task.WhenAll(Settle(deferred), Settle(competitor));
                await Task.WhenAll(Settle(competitor), Settle(deferred));
                Assert.Equal(0, await CreditRows());
                Assert.Equal(2, (await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id)).Length);
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            }
            config.Id = "weight-dispute-" + mode;
            evidence.PoolId = config.Id;
            await recorder.PersistSharesAsync(new[]{evidence});
            evidence.TransactionConfirmationData = BeamDeferredCredit.Encode(1);
            await recorder.PersistSharesAsync(new[]{evidence});
            var weights = await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id);
            Assert.Equal(2, weights.Length);
            foreach(var b in weights) await Observe(b);
            await Task.WhenAll(weights.Select(Settle));
            Assert.Equal(0, await CreditRows());
            Assert.Equal(2, (await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id)).Length);
            config.Id = "ordinary-replay-" + mode;
            evidence.PoolId = config.Id;
            evidence.BlockOnly = false;
            evidence.BlockType = null;
            evidence.IpAddress = "127.0.0.1";
            evidence.TransactionConfirmationData = "250";
            var recovery = Directory.CreateTempSubdirectory("beam-receipt-recovery-");
            var recoveryConfig = new ClusterConfig { Pools = [config], ShareRecoveryFile = Path.Combine(recovery.FullName,"shares.txt"),
                ShareRecoveryStateDirectory = Path.Combine(recovery.FullName,"state") };
            using var ordinaryRecorder = new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                shares,blocks,recoveryConfig,bus);
            try
            {
                await db.Factory.RunTx(async (c,t) =>
                {
                    await blocks.LockBeamSettlementAsync(c,t,config.Id);
                    if(mode == PayoutScheme.SOLO)
                    {
                        await CrashAfterFrameAsync(db,evidence);
                        // No parent replay is allowed to manufacture evidence for a lost child commit.
                        var fromCrash = await Load();
                        Assert.Equal(evidence.BlockHash, fromCrash.Hash);
                        Assert.Equal(evidence.Miner, fromCrash.Miner);
                        Assert.Equal(1, await CreditRows());
                        Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>(@"SELECT count(*) FROM shares
                            WHERE poolid=@PoolId AND miner=@Miner AND difficulty=@Difficulty AND beamproof=@key",
                            new { evidence.PoolId,evidence.Miner,evidence.Difficulty,key=BeamDeferredCredit.ProofKey(checked((ulong)evidence.BlockHeight),evidence.BlockHash) }));
                    }
                    var other = evidence.SnapshotForBeamReceipt();
                    other.PoolId = config.Id + "-unrelated";
                    other.IsBlockCandidate = false;
                    await ordinaryRecorder.PersistSharesAsync(new[]{evidence,other,evidence}).WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(1,await db.Observer.QuerySingleAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId",other));
                    Assert.False(File.Exists(recoveryConfig.ShareRecoveryFile));
                });
                await ordinaryRecorder.WriteRecoveryJournalAsync(new[]{evidence});
                var journalHeld = await Load();
                await Observe(journalHeld);
                await Settle(journalHeld);
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@Id",config));
                Assert.True(File.Exists(await ordinaryRecorder.RecoverSharesAsync(recoveryConfig.ShareRecoveryFile)));
                if(mode==PayoutScheme.SOLO && await db.Observer.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@Id)",config))
                    await ImportCrashReceiptAsync(db,config,mapper,shares,blocks,bus);
                var replayDir = Directory.CreateDirectory(Path.Combine(recovery.FullName,"replay"));
                var replayPath = Path.Combine(replayDir.FullName,"shares.txt");
                using var replayRecorder = new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                    shares,blocks,new ClusterConfig { Pools=[config], ShareRecoveryFile=replayPath,
                        ShareRecoveryStateDirectory=Path.Combine(replayDir.FullName,"state") },bus);
                await replayRecorder.WriteRecoveryJournalAsync(new[]{evidence});
                await replayRecorder.RecoverSharesAsync(replayPath);
                Assert.Equal(0,await db.Observer.QuerySingleAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE poolid=@Id",config));
            }
            finally { recovery.Delete(true); }
            Assert.Equal(1,await CreditRows());
            var ordinary = await Load();
            await Observe(ordinary);
            await Settle(ordinary);
            await ordinaryRecorder.PersistSharesAsync(new[]{evidence});
            Assert.Empty(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
            var following = await Insert(3,'b',251,recipient:"next");
            await AddShare(following);
            Assert.True(await Classify(following,true));
            await Settle(following);
            Assert.Equal(2m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances WHERE poolid=@Id",config));
            Assert.Equal("250",mapper.Map<Miningcore.Api.Responses.Block>(ordinary).TransactionConfirmationData);
            // Removing the original weight/proof commitment simulates a promoted
            // legacy row. Its overlapping recovery record cannot safely be credited.
            await db.Observer.ExecuteAsync("UPDATE blocks SET transactionconfirmationdata='250' WHERE id=@Id",ordinary);
            var beforeLegacyReplay = await CreditRows();
            await Assert.ThrowsAsync<InvalidDataException>(() => ordinaryRecorder.PersistSharesAsync(new[]{evidence}));
            Assert.Equal(beforeLegacyReplay,await CreditRows());
            // RC.3 cleared the hash on orphan classification; the historical
            // weight may already have contributed to another settled round.
            await db.Observer.ExecuteAsync("UPDATE blocks SET status='orphaned',hash=NULL WHERE id=@Id",ordinary);
            await Assert.ThrowsAsync<InvalidDataException>(() => ordinaryRecorder.PersistSharesAsync(new[]{evidence}));
            var rivalReplay=evidence.SnapshotForBeamReceipt();
            rivalReplay.Miner="different-finder";
            await Assert.ThrowsAsync<InvalidDataException>(() => ordinaryRecorder.PersistSharesAsync(new[]{rivalReplay}));
            Assert.Equal(beforeLegacyReplay,await CreditRows());

            config.Id = "journal-first-" + mode;
            evidence.PoolId = config.Id;
            var spool = Directory.CreateTempSubdirectory("beam-journal-first-");
            try
            {
                var path = Path.Combine(spool.FullName,"shares.txt");
                using var recovering = new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                    shares,blocks,new ClusterConfig { Pools=[config], ShareRecoveryFile=path,
                        ShareRecoveryStateDirectory=Path.Combine(spool.FullName,"state") },bus);
                var later = await Insert(3,'b',251,recipient:"next");
                await AddShare(later);
                Assert.True(await Classify(later,true));
                // First occurrence arrives after allocation has already modified
                // balances in the uncommitted writer transaction.
                await manager.RunBlockUpdateTransactionAsync(config,later,async (c,t) =>
                {
                    var applied = await manager.ApplyConfirmedBlockAsync(c,t,pool,later,handler,scheme,ct);
                    Assert.True(applied);
                    await recovering.WriteRecoveryJournalAsync(new[]{evidence});
                    return applied;
                });
                Assert.Equal(1,await CreditRows());
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@Id",config));
                await Settle(later);
                Assert.Equal(1,await CreditRows());
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@Id",config));
                await recovering.RecoverSharesAsync(path);
                var earlier = (await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id)).Single(b => b.BlockHeight==250);
                await Observe(earlier);
                await Settle(earlier);
                await Settle(later);
                Assert.Equal(2m, await db.Observer.ExecuteScalarAsync<decimal>("SELECT sum(amount) FROM balances WHERE poolid=@Id",config));

                config.Id = "ordinary-contested-" + mode;
                evidence.PoolId=config.Id;
                var contestPath=Path.Combine(spool.FullName,"contest.txt");
                using var disputed = new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                    shares,blocks,new ClusterConfig { Pools=[config], ShareRecoveryFile=contestPath,
                        ShareRecoveryStateDirectory=Path.Combine(spool.FullName,"contest-state") },bus);
                await disputed.PersistSharesAsync(new[]{evidence});
                Assert.Equal(1,await CreditRows());
                var rival=evidence.SnapshotForBeamReceipt();
                if(mode is PayoutScheme.SOLO or PayoutScheme.PPLNSBF) rival.Miner="other";
                else rival.Difficulty=1;
                await disputed.WriteRecoveryJournalAsync(new[]{rival});
                Assert.Equal(0,await CreditRows()); // even before import, exporters see no disputed proof
                var contestedOriginal = await Load();
                await Observe(contestedOriginal);
                await Settle(contestedOriginal);
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",config));
                await disputed.RecoverSharesAsync(contestPath);
                var claims=await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id);
                Assert.Equal(2,claims.Length);
                foreach(var claim in claims) { await Observe(claim); await Settle(claim); }
                Assert.Equal(0,await CreditRows());
                Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@Id",config));
                foreach(var reverseFinder in new[]{false,true})
                {
                    config.Id=$"remote-orphan-{mode}-{reverseFinder}";
                    evidence.PoolId=config.Id;
                    evidence.Miner=reverseFinder ? "second" : "first";
                    using var remote = new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
                        shares,blocks,new ClusterConfig { Pools=[config], ShareRecoveryFile=Path.Combine(spool.FullName,"remote.txt") },bus);
                    await remote.PersistSharesAsync(new[]{evidence});
                    var rejectedReceipt=await Load();
                    Assert.True(await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,rejectedReceipt,"absent",false)));
                    Assert.Equal(1,await CreditRows());
                    var late=evidence.SnapshotForBeamReceipt();
                    late.Created=evidence.Created.AddMinutes(10);
                    late.Miner=reverseFinder ? "first" : "second";
                    var round=await Insert(3,'b',251,recipient:evidence.Miner);
                    await AddShare(round);
                    Assert.True(await Classify(round,true));
                    var claim=mapper.Map<Block>(late);
                    claim.TransactionConfirmationData=BeamDeferredCredit.Accepted(claim.Hash,late.Difficulty);
                    await db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,config.Id,"rival","fixture",claim));
                    Assert.Equal(1,await CreditRows()); // only the undisputed winner's row remains
                    await Settle(round);
                    Assert.Equal(0m,await Balance(round));
                    await remote.PersistSharesAsync(new[]{late});
                    await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,config.Id,"rival"));
                    var competingWinner=(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id)).Single(b=>b.BlockHeight==250);
                    await Observe(competingWinner);
                    await Settle(competingWinner);
                    Assert.Equal(0m,await Balance(competingWinner));
                    Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",config));
                }
            }
            finally { spool.Delete(true); }
        }
        config.PaymentProcessing.PayoutScheme = PayoutScheme.PPLNSBF;
        scheme = new PPLNSBFPaymentScheme(db.Factory, shares, blocks, balances);
        foreach(var reverse in new[]{false,true})
        {
            config.Id = "beam-finder-dispute-" + reverse;
            var one = await Insert(3,'a',250,minute:reverse ? 4 : 3);
            var two = await Insert(4,'a',250,minute:reverse ? 3 : 4);
            foreach(var b in new[]{one,two}) { await AddShare(b); Assert.True(await Classify(b,true)); }
            await Task.WhenAll(Settle(one),Settle(two));
            await Task.WhenAll(Settle(two),Settle(one));
            Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@Id",config));
            Assert.Equal(2, (await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id)).Length);
        }

        config.Id = "invalid-deferred-marker";
        var invalid = await Insert(0,'b',190);
        invalid.TransactionConfirmationData = BeamDeferredCredit.Prefix + "NaN";
        await blocks.UpdateBlockAsync(db.Observer,null,invalid);
        Assert.True(await Classify(invalid,true));
        await Settle(invalid);
        var preserved = await db.Factory.RunTx((c,t) => blocks.GetBlockByIdForUpdateAsync(c,t,invalid.Id));
        Assert.Equal(BlockStatus.Quarantined,preserved.Status);
        Assert.Equal(BeamDeferredCredit.Prefix + "NaN",preserved.TransactionConfirmationData);
        bus.Received(1).SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == config.Id &&
            n.Message.Contains("invalid-deferred-weight") && n.Message.Contains($"row {invalid.Id} at")));
        var laterGood = await Insert(1,'c',191);
        await AddShare(laterGood);
        Assert.True(await Classify(laterGood,true));
        await Settle(laterGood);
        Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balances WHERE poolid=@Id",config));
        await db.Factory.RunTx((c,t) => balances.AddAmountAsync(c,t,config.Id,"previously-earned",1m,"earlier round"));
        await manager.PayoutPoolBalancesAsync(pool,config,handler,ct);
        await handler.Received(1).PayoutAsync(pool,Arg.Is<Balance[]>(bs => bs.Length==1 && bs[0].Address=="previously-earned"),ct);
        config.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
        scheme = new SOLOPaymentScheme(shares, balances);
        await Settle(laterGood);
        Assert.Equal(1m, await Balance(laterGood));
        config.Id = "beam-distinct-proofs";
        var known = await Insert(3, 'a', 200);
        var unrelated = await Insert(4, 'b', 200);
        await AddShare(known);
        await AddShare(unrelated);
        Assert.True(await Classify(known, true));
        await Settle(known);
        Assert.Equal(1m, await db.Observer.QuerySingleAsync<decimal>("SELECT amount FROM balances WHERE poolid=@PoolId AND address=@Miner", known));
        Assert.Equal(1, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId AND miner=@Miner", unrelated));
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(known.BeamWinningProof[..BeamConstants.SolutionSize])));
        foreach(var missing in new string[] { null, "" })
        foreach(var evidence in new[] {digest, new string('0',64), "unresolved"})
        {
            config.Id = $"legacy-{missing == null}-{evidence}";
            var winner = await Insert(3, 'a', 200);
            var legacy = await Insert(4, 'b', 200);
            await db.Observer.ExecuteAsync("UPDATE blocks SET hash=@missing, transactionconfirmationdata=@evidence WHERE id=@Id",
                new {missing, evidence, legacy.Id});
            await AddShare(winner);
            await AddShare(legacy);
            Assert.True(await Classify(winner,true));
            await Settle(winner);
            var distinct = evidence == new string('0',64);
            Assert.Equal(distinct ? 1 : 0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
            if(distinct)
                bus.DidNotReceive().SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == config.Id && n.Message.Contains("conflicting-solo-recipient")));
        }
        config.Id = "beam-equal-rounds";
        config.PaymentProcessing.PayoutScheme = PayoutScheme.PROP;
        scheme = new PROPPaymentScheme(db.Factory, shares, blocks, balances);
        var tied = new[] { await Insert(5, 'a'), await Insert(6, 'b', minute:5), await Insert(7, 'c') };
        foreach(var b in tied) { await AddShare(b); Assert.True(await Classify(b, true)); await Settle(b); }
        Assert.Equal(3, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE poolid=@Id AND status='pending'", config));
        Assert.Equal(3, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id", config));
        Assert.Equal(0, await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id", config));
        bus.Received(1).SendMessage(Arg.Is<AdminNotification>(n => n.PoolId == "beam-equal-rounds" &&
            n.Importance == AdminNotificationImportance.FinancialOrSecurity && n.Message.Contains("equal-round-time") &&
            n.Message.Contains($"blocking row {tied[1].Id},")));

        config.Id = "prop-concurrent-intake";
        var prop = await Insert(3,'a');
        await AddShare(prop);
        await db.Factory.RunTx(async (c,t) =>
        {
            var cursor = Guid.NewGuid();
            await shares.OpenPropRewardCursorAsync(c,t,cursor,config.Id,prop.Created,ct);
            await db.Observer.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,difficulty,networkdifficulty,miner,ipaddress,created)
                VALUES(@PoolId,1,1,1,'late','',@Created)",prop);
            Assert.Equal(prop.Miner,Assert.Single(await shares.ReadRewardPageAsync(c,t,cursor,config.Id,prop.Created,false,10,ct)).Miner);
        });
        Assert.Equal("late",Assert.Single(await db.Observer.QueryAsync<string>("SELECT miner FROM shares WHERE poolid=@Id",config)));

        var sourceDir=Directory.CreateTempSubdirectory("beam-source-intake-");
        try
        {
            config.Id="beam-durable-outcomes";
            var sourceConfig=new ClusterConfig { Pools=[config],ShareRecoveryFile=Path.Combine(sourceDir.FullName,"shares.txt"),
                ShareRecoveryStateDirectory=Path.Combine(sourceDir.FullName,"state") };
            var sourceBus=new MessageBus();
            using var source=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,sourceConfig,sourceBus);
            await source.StartAsync(ct);
            try
            {
                var settling=await Insert(1,'b');
                await db.Observer.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,ipaddress,created)
                    SELECT @Id,100,'prior',1,1,'',@start FROM generate_series(1,10000)",new {config.Id,start});
                Assert.True(await Classify(settling,true));
                await manager.RunBlockUpdateTransactionAsync(config,settling,async(c,t)=>
                {
                    Assert.True(await manager.ApplyConfirmedBlockAsync(c,t,pool,settling,handler,scheme,ct));
                    var elapsed=Stopwatch.StartNew();
                    var work=Enumerable.Range(0,100).Select(_=>new Miningcore.Blockchain.Share {
                        PoolId=config.Id,Miner="burst",BlockHeight=200,Difficulty=1,NetworkDifficulty=2,
                        Created=settling.Created.AddMinutes(1),IpAddress="",BeamOriginReceipt=true }).ToArray();
                    foreach(var item in work) sourceBus.SendMessage(item);
                    await Task.WhenAll(work.Select(s=>s.PersistenceAdmission)).WaitAsync(TimeSpan.FromSeconds(10));
                    Console.WriteLine($"100 ordinary Beam acknowledgements during open 10,000-share PROP settlement: {elapsed.ElapsedMilliseconds} ms");
                    Assert.Equal(100,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id AND miner='burst'",config));
                    var crossPool=new Miningcore.Blockchain.Share {PoolId=config.Id+"-independent",BlockHeight=201,Miner="finder",IpAddress="",
                        IsBlockCandidate=true,Difficulty=1,NetworkDifficulty=2,Created=start,TransactionConfirmationData="201",
                        BlockHash=new string('a',BeamConstants.SolutionSize+BeamConstants.NonceSize)};
                    await CrashAfterFrameAsync(db,crossPool); // real peer sees the frame before the other payout commits
                    Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@PoolId",crossPool));
                    return true;
                });
                var height=200;
                foreach(var outcome in new[]{BeamDaemonSession.Outcome.Accepted,BeamDaemonSession.Outcome.Rejected,
                    BeamDaemonSession.Outcome.NotSent,BeamDaemonSession.Outcome.Unknown})
                {
                    var receipt=new Miningcore.Blockchain.Share {PoolId=config.Id,BlockHeight=++height,Miner="finder",IpAddress="",
                        IsBlockCandidate=true,Difficulty=1,NetworkDifficulty=2,Created=start};
                    await BeamDeferredCredit.PersistCurrentAsync(sourceBus,receipt,new string('0',BeamConstants.NonceSize),
                        new string('1',BeamConstants.SolutionSize));
                    await receipt.RecordBeamOutcome(outcome==BeamDaemonSession.Outcome.Unknown ? null : outcome==BeamDaemonSession.Outcome.Accepted);
                    var expectedStatus=outcome is BeamDaemonSession.Outcome.Rejected or BeamDaemonSession.Outcome.NotSent ? "orphaned" : "pending";
                    Assert.Equal(expectedStatus,await db.Observer.QuerySingleAsync<string>("SELECT status FROM blocks WHERE poolid=@Id AND blockheight=@height",new {config.Id,height}));
                    Assert.Equal(outcome==BeamDaemonSession.Outcome.Accepted,await db.Observer.QuerySingleAsync<bool>(
                        "SELECT type IS NULL FROM blocks WHERE poolid=@Id AND blockheight=@height",new {config.Id,height}));
                    Assert.Equal(1,await db.Observer.QuerySingleAsync<int>(
                        "SELECT count(*) FROM shares WHERE poolid=@Id AND blockheight=@height AND miner='finder'",new {config.Id,height}));
                }
                var privateRecord=new Miningcore.Blockchain.Share {PoolId=config.Id,BlockHeight=300,Miner="ordinary",IpAddress="",
                    Difficulty=1,NetworkDifficulty=2,Created=start};
                await source.WriteRecoveryJournalAsync(new[]{privateRecord}); // legacy ordinary spool
                Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE poolid=@Id",config));
                config.Template=null; // simulate best-effort template loading on a recovery host
                await source.RecoverSharesAsync(sourceConfig.ShareRecoveryFile);
                Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_journal_receipts WHERE poolid=@Id",config));
                Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id AND miner='ordinary'",config));
            }
            finally { config.Template=new BeamCoinTemplate(); await source.StopAsync(ct); }
        }
        finally { sourceDir.Delete(true); }

        config.Id="beam-crash-only";
        config.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        scheme=new SOLOPaymentScheme(shares,balances);
        var lostReply=new Miningcore.Blockchain.Share {PoolId=config.Id,BlockHeight=250,Miner="crash-finder",IpAddress="127.0.0.1",
            IsBlockCandidate=true,Difficulty=1,NetworkDifficulty=2,Created=start,TransactionConfirmationData="250",
            BlockHash=new string('a',BeamConstants.SolutionSize+BeamConstants.NonceSize)};
        await CrashAfterFrameAsync(db,lostReply);
        var recovered=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
        Assert.True(await Classify(recovered,true));
        await Settle(recovered);
        Assert.Equal(0m,await Balance(recovered)); // the crashed origin cannot report its outcome
        var independentSolo=await Insert(1,'b',251,recipient:"independent-solo");
        await AddShare(independentSolo);
        Assert.True(await Classify(independentSolo,true));
        await Settle(independentSolo);
        Assert.Equal(1m,await Balance(independentSolo));
        Assert.Equal(0m,await Balance(recovered)); // unrelated SOLO cleanup cannot spend the held claim
        await ImportCrashReceiptAsync(db,config,mapper,shares,blocks,bus);
        await Settle(recovered);
        Assert.Equal(1m,await balances.GetBalanceAsync(db.Observer,config.Id,"crash-finder"));
        Assert.Equal(2,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes WHERE poolid=@Id",config));
        config.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        scheme=new PROPPaymentScheme(db.Factory,shares,blocks,balances);

        config.Id="beam-legacy-cutover";
        var oldCandidate=await Insert(1,'a');
        await AddShare(oldCandidate);
        foreach(var legacy in new[]{oldCandidate.BlockHeight.ToString(), new string('a',64)})
        {
            await db.Observer.ExecuteAsync("UPDATE blocks SET hash=NULL, transactionconfirmationdata=@legacy WHERE id=@Id",
                new {oldCandidate.Id,legacy});
            Assert.True(await blocks.HasAmbiguousLegacyBeamWeightAsync(db.Observer,config.Id));
            Assert.False(await blocks.HasAmbiguousLegacyBeamWeightAsync(db.Observer,"unrelated"));
        }
        await db.Observer.ExecuteAsync("UPDATE shares SET miner='another' WHERE poolid=@Id",config);
        Assert.False(await blocks.HasAmbiguousLegacyBeamWeightAsync(db.Observer,config.Id));
        await db.Observer.ExecuteAsync("UPDATE blocks SET status='confirmed' WHERE poolid=@Id",config);
        await AddShare(oldCandidate);
        Assert.False(await blocks.HasAmbiguousLegacyBeamWeightAsync(db.Observer,config.Id));
        await db.Observer.ExecuteAsync("UPDATE blocks SET transactionconfirmationdata=@released WHERE id=@Id",
            new {oldCandidate.Id,released=BeamDeferredCredit.Released(oldCandidate.Hash,BeamDeferredCredit.Encode(1))});
        Assert.True(await blocks.HasAmbiguousLegacyBeamWeightAsync(db.Observer,config.Id));
        using(var importer=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),
            shares,blocks,new ClusterConfig {Pools=[config]},bus))
        {
            var replay=new Miningcore.Blockchain.Share {PoolId=config.Id,Miner=oldCandidate.Miner,IpAddress="",
                BlockHeight=checked((long)oldCandidate.BlockHeight),Created=oldCandidate.Created,NetworkDifficulty=1,Difficulty=1,
                BlockOnly=true,IsBlockCandidate=true,BlockHash=oldCandidate.Hash,BlockType=BeamConstants.UncertainBlockType,
                TransactionConfirmationData=BeamDeferredCredit.Encode(1)};
            await Assert.ThrowsAsync<InvalidDataException>(()=>importer.PersistSharesAsync([replay]));
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM beam_proof_claims WHERE poolid=@Id",config));
            // A consumed untagged share leaves nothing to join. A released
            // canonical block without a proof binding still fences another finder.
            await using var oldTx=await db.Observer.BeginTransactionAsync();
            await db.Observer.ExecuteAsync("DELETE FROM shares WHERE poolid=@Id; UPDATE blocks SET hash=repeat('0',64) WHERE poolid=@Id",new {config.Id},oldTx);
            var other=mapper.Map<Block>(replay);
            other.Miner="second-finder";
            await Assert.ThrowsAsync<InvalidDataException>(()=>blocks.InsertAsync(db.Observer,oldTx,other));
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",new {config.Id},oldTx));
            await oldTx.RollbackAsync();
        }
        await db.Observer.ExecuteAsync("UPDATE shares SET beamproof='independently-reconciled' WHERE poolid=@Id AND miner=@Miner",
            new {config.Id,oldCandidate.Miner});
        Assert.False(await blocks.HasAmbiguousLegacyBeamWeightAsync(db.Observer,config.Id));

        config.Id="beam-solo-late-lower-height";
        config.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
        scheme=new SOLOPaymentScheme(shares,balances);
        var soloWinner=await Insert(3,'a',251,recipient:"solo");
        await AddShare(soloWinner);
        var lower=new Block {PoolId=config.Id,Miner=soloWinner.Miner,BlockHeight=250,
            Created=soloWinner.Created.AddMinutes(1),Hash=new string('b',BeamConstants.SolutionSize+BeamConstants.NonceSize),
            TransactionConfirmationData=BeamDeferredCredit.Encode(1),NetworkDifficulty=1};
        await AddShare(lower);
        Assert.True(await Classify(soloWinner,true));
        await db.Factory.RunTx(async(c,t)=>
        {
            await blocks.FenceBeamJournalAsync(c,t,config.Id,"lower","fixture",lower);
            await db.Factory.RunTx(async(other,tx)=>Assert.Equal(-1L,await blocks.BeamRevisionAsync(other,tx,soloWinner,true,true)));
        });
        await Settle(soloWinner);
        Assert.Equal(0m,await Balance(soloWinner));
        Assert.Equal(2,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id",config));
        lower.Status=BlockStatus.Pending;
        lower.Type=BeamConstants.UncertainBlockType;
        await db.Factory.RunTx(async(c,t)=>{
            Assert.True(await blocks.InsertAsync(c,t,lower));
            await blocks.ClearBeamJournalAsync(c,t,config.Id,"lower");
        });
        await Settle(soloWinner);
        Assert.Equal(1m,await Balance(soloWinner));
        Assert.Equal(1,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id AND blockheight=250",config));
        foreach(var importFirst in new[]{false,true})
        {
            config.Id="solo-order-"+importFirst;
            var winner=await Insert(1,'a',251,recipient:"solo");
            await AddShare(winner);
            var future=new Block {PoolId=config.Id,Miner=winner.Miner,BlockHeight=252,Created=winner.Created.AddMinutes(2),
                Status=BlockStatus.Pending,Type=BeamConstants.UncertainBlockType,NetworkDifficulty=2,
                Hash=new string('b',BeamConstants.SolutionSize+BeamConstants.NonceSize),TransactionConfirmationData=BeamDeferredCredit.Encode(1)};
            await AddShare(new Block {PoolId=config.Id,Miner=winner.Miner,BlockHeight=250,Created=winner.Created.AddMinutes(1)});
            await db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,config.Id,"future","fixture",future));
            Task Import() => db.Factory.RunTx(async(c,t)=>{
                Assert.True(await blocks.InsertAsync(c,t,future));
                await blocks.ClearBeamJournalAsync(c,t,config.Id,"future");
            });
            if(importFirst) await Import();
            Assert.True(await Classify(winner,true));
            await Settle(winner);
            if(!importFirst) await Import();
            Assert.Equal(1m,await Balance(winner));
            Assert.Equal(new long[]{250},await db.Observer.QueryAsync<long>("SELECT blockheight FROM shares WHERE poolid=@Id",config));
        }
        config.Id="spent-height-unspent-proof";
        config.PaymentProcessing.PayoutScheme=PayoutScheme.PPLNS;
        config.PaymentProcessing.PayoutSchemeConfig=Newtonsoft.Json.Linq.JObject.FromObject(new {factor=4m});
        scheme=new PPLNSPaymentScheme(db.Factory,shares,blocks,balances);
        using(var rec=new ShareRecorder(db.Factory,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,
            new ClusterConfig {Pools=[config]},bus))
        {
            var candidate=new Miningcore.Blockchain.Share {PoolId=config.Id,Miner="old-finder",Created=start,BlockHeight=250,
                IsBlockCandidate=true,IpAddress="",Difficulty=1,NetworkDifficulty=2,TransactionConfirmationData="250",
                BlockHash=new string('a',BeamConstants.SolutionSize+BeamConstants.NonceSize)};
            await rec.PersistSharesAsync(new[]{candidate});
            var rejected=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
            Assert.True(await db.Factory.RunTx((c,t)=>blocks.RecordBeamOutcomeAsync(c,t,rejected,"none",false)));
            var other=await Insert(1,'b',250,recipient:"undisputed");
            await AddShare(other);
            Assert.True(await Classify(other,true));
            await Settle(other);
            var previous=await balances.GetBalanceAsync(db.Observer,config.Id,candidate.Miner);
            var rival=candidate.SnapshotForBeamReceipt();
            rival.Miner="rival"; rival.Created=start.AddMinutes(2);
            var rivalClaim=mapper.Map<Block>(rival);
            rivalClaim.TransactionConfirmationData=BeamDeferredCredit.Accepted(rival.BlockHash,rival.Difficulty);
            await db.Factory.RunTx((c,t)=>blocks.FenceBeamJournalAsync(c,t,config.Id,"rival","fixture",rivalClaim));
            Assert.Equal(0,await db.Observer.ExecuteScalarAsync<int>("SELECT count(*) FROM shares WHERE poolid=@Id AND beamproof IS NOT NULL",config));
            await rec.PersistSharesAsync(new[]{rival});
            await db.Factory.RunTx((c,t)=>blocks.ClearBeamJournalAsync(c,t,config.Id,"rival"));
            var orphan=Assert.Single(await blocks.GetPendingBlocksForPoolAsync(db.Observer,config.Id));
            Assert.True(await BeamPayoutHandler.ClassifyCandidateAsync(orphan,1000,new GetBlockHeaderResponse {
                Height=250,BlockHash=new string('1',64),Pow=new string('b',candidate.BlockHash.Length)+"00000000"},
                ()=>Task.FromResult(new GetBlockResponse {Height=250,Hash=new string('1',64),Subsidy=100000000})));
            await manager.RunBlockUpdateTransactionAsync(config,orphan,(c,t)=>blocks.UpdateBlockAsync(c,t,orphan));
            var next=await Insert(3,'c',251,recipient:"next");
            await AddShare(next);
            Assert.True(await Classify(next,true));
            await Settle(next);
            Assert.True(await Balance(next)>0);
            Assert.Equal(previous,await balances.GetBalanceAsync(db.Observer,config.Id,candidate.Miner));
        }
        config.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        scheme=new PROPPaymentScheme(db.Factory,shares,blocks,balances);

        config.Id="beam-revision-scope";
        var mature = await Insert(3,'a');
        await AddShare(mature);
        Assert.True(await Classify(mature,true));
        await manager.RunBlockUpdateTransactionAsync(config,mature,async (c,t) =>
        {
            Assert.True(await manager.ApplyConfirmedBlockAsync(c,t,pool,mature,handler,scheme,ct));
            foreach(var delta in new[]{1,2})
            {
                var future = new Block { PoolId=config.Id, BlockHeight=mature.BlockHeight+(ulong)delta,
                    Created=mature.Created.AddMinutes(delta), Miner="later", Hash=new string('b',BeamConstants.SolutionSize+BeamConstants.NonceSize),
                    NetworkDifficulty=1,TransactionConfirmationData=BeamDeferredCredit.Encode(1) };
                await db.Factory.RunTx((other,otherTx) => blocks.FenceBeamJournalAsync(other,otherTx,config.Id,$"future-{delta}","fixture",future));
            }
            return true;
        });
        Assert.Equal(1m,await balances.GetBalanceAsync(db.Observer,config.Id,mature.Miner));

        // A remote holder of the intake lock prevents a financial seal without
        // waiting while the writer holds row locks, even before its claim commits.
        foreach(var (height,usec,blocksSeal) in new[]{ (1,1,false),(1,0,true),(2,-1,true),(0,1,true) })
            await db.Factory.RunTx(async (c,t) =>
            {
                var arriving = new Block { PoolId=config.Id, BlockHeight=mature.BlockHeight+(ulong)height,
                    Created=mature.Created.AddTicks(usec*10), Miner="racer", Hash=new string('b',BeamConstants.SolutionSize+BeamConstants.NonceSize),
                    NetworkDifficulty=1,TransactionConfirmationData=BeamDeferredCredit.Encode(1) };
                await blocks.FenceBeamJournalAsync(c,t,config.Id,$"racing-{height}-{usec}","fixture",arriving);
                await db.Factory.RunTx(async (other,otherTx) =>
                    Assert.Equal(blocksSeal,await blocks.BeamRevisionAsync(other,otherTx,mature,true)==-1));
            });

        foreach(var mode in new[]{PayoutScheme.PROP,PayoutScheme.PPLNS,PayoutScheme.PPLNSBF})
        {
            config.Id = "inverted-" + mode;
            var count = mode == PayoutScheme.PROP ? 100002 : 50002;
            config.PaymentProcessing.PayoutScheme = mode;
            config.PaymentProcessing.PayoutSchemeConfig = Newtonsoft.Json.Linq.JObject.FromObject(new { factor=1, blockFinderPercentage=0 });
            scheme = mode switch {
                PayoutScheme.PROP => new PROPPaymentScheme(db.Factory,shares,blocks,balances),
                PayoutScheme.PPLNS => new PPLNSPaymentScheme(db.Factory,shares,blocks,balances),
                _ => new PPLNSBFPaymentScheme(db.Factory,shares,blocks,balances) };
            // The higher height arrived first. Even a classification batch that
            // omits the missing proof must respect the persisted lower height.
            var lowerRound = await Insert(101,'a',101,2);
            var upperRound = await Insert(102,'b',102,1);
            await AddShare(upperRound);
            await AddShare(lowerRound);
            Assert.True(await Classify(upperRound,true));
            await Settle(upperRound);
            Assert.True(await Classify(lowerRound,true));
            await Settle(lowerRound);
            Assert.Equal((2L,2L,0L,0L),await db.Observer.QuerySingleAsync<(long,long,long,long)>(@"SELECT
                (SELECT count(*) FROM blocks WHERE poolid=@Id AND status='pending'),
                (SELECT count(*) FROM shares WHERE poolid=@Id),
                (SELECT count(*) FROM balance_changes WHERE poolid=@Id),
                (SELECT count(*) FROM beam_receipt_windows WHERE poolid=@Id AND allocatedmarker IS NOT NULL)",new {config.Id}));
            lowerRound.Status = BlockStatus.Orphaned;
            lowerRound.Reward = 0;
            await manager.RunBlockUpdateTransactionAsync(config,lowerRound,(c,t)=>blocks.UpdateBlockAsync(c,t,lowerRound));
            await Settle(upperRound);
            Assert.Equal(1m,await Balance(upperRound));
            var lateWinner = await Insert(99,'c',99,3);
            Assert.True(await Classify(lateWinner,true));
            await Settle(lateWinner);
            Assert.Equal("quarantined",await db.Observer.QuerySingleAsync<string>("SELECT status FROM blocks WHERE id=@Id",lateWinner));
            Assert.True(await db.Observer.ExecuteScalarAsync<bool>("SELECT false"+BlockRepository.BeamRoundWalletHold,new {poolId=config.Id}));

            config.Id = "lower-receipt-" + mode;
            var winner = await Insert(111,'d',111,1);
            await AddShare(winner);
            Assert.True(await Classify(winner,true));
            var delayed = new Block { PoolId=config.Id, BlockHeight=110, Miner="late", Created=winner.Created.AddMinutes(1),
                Hash=new string('a',BeamConstants.SolutionSize+BeamConstants.NonceSize), NetworkDifficulty=1,
                TransactionConfirmationData=BeamDeferredCredit.Encode(1) };
            var attempted = false;
            await manager.RunBlockUpdateTransactionAsync(config,winner,async(c,t)=>{
                Assert.True(await manager.ApplyConfirmedBlockAsync(c,t,pool,winner,handler,scheme,ct));
                attempted = true;
                await db.Factory.RunTx((other,tx)=>blocks.FenceBeamJournalAsync(other,tx,config.Id,"lower","fixture",delayed));
                return true;
            });
            Assert.True(attempted);
            await Settle(winner);
            Assert.Equal((1L,0L,0L),await db.Observer.QuerySingleAsync<(long,long,long)>(@"SELECT
                (SELECT count(*) FROM shares WHERE poolid=@Id),
                (SELECT count(*) FROM balance_changes WHERE poolid=@Id),
                (SELECT count(*) FROM beam_receipt_windows WHERE poolid=@Id AND allocatedmarker IS NOT NULL)",new {config.Id}));

            config.Id = "paged-" + mode;
            config.PaymentProcessing.PayoutSchemeConfig = Newtonsoft.Json.Linq.JObject.FromObject(new { factor=count, blockFinderPercentage=0 });
            await db.Observer.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,ipaddress,created)
                SELECT @Id,250,CASE WHEN n%2=0 THEN 'even' ELSE 'odd' END,1,1,'',@start FROM generate_series(1,@count) n",
                new {config.Id,start,count});
            var payoutBlock=new Block {PoolId=config.Id, BlockHeight=250, Created=start, Miner="even"};
            await db.Factory.RunTx((c,t) => scheme.UpdateBalancesAsync(c,t,pool,handler,payoutBlock,count,ct));
            Assert.Equal(count/2m,await balances.GetBalanceAsync(db.Observer,config.Id,"even"));
            Assert.Equal(count/2m,await balances.GetBalanceAsync(db.Observer,config.Id,"odd"));
            if(mode != PayoutScheme.PROP)
            {
                config.PaymentProcessing.PayoutSchemeConfig = Newtonsoft.Json.Linq.JObject.FromObject(new { factor=1, blockFinderPercentage=0 });
                foreach(var reverseOrder in new[]{true,false})
                {
                    config.Id=$"tied-cutoff-{mode}-{reverseOrder}";
                    foreach(var miner in reverseOrder ? new[]{"z","a"} : new[]{"a","z"})
                        await db.Observer.ExecuteAsync(@"INSERT INTO shares(poolid,blockheight,miner,difficulty,networkdifficulty,ipaddress,created)
                            VALUES(@Id,250,@miner,1,1,'',@start)",new {config.Id,miner,start});
                    payoutBlock.PoolId=config.Id;
                    await db.Factory.RunTx((c,t) => scheme.UpdateBalancesAsync(c,t,pool,handler,payoutBlock,1,ct));
                    Assert.Equal(1m,await balances.GetBalanceAsync(db.Observer,config.Id,"a"));
                    Assert.Equal(0m,await balances.GetBalanceAsync(db.Observer,config.Id,"z"));
                }
            }
        }
    }
}
