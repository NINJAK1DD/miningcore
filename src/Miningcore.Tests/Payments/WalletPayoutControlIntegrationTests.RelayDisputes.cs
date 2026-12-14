using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Autofac;
using Dapper;
using Miningcore.Api.Controllers;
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
using Miningcore.Tests.Persistence.Postgres;
using Miningcore.Time;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;
using ZeroMQ;
using Share = Miningcore.Blockchain.Share;

using Database = Miningcore.Tests.Util.Postgres.WalletControlTestDatabase;

namespace Miningcore.Tests.Payments;

public partial class WalletPayoutControlIntegrationTests
{
    private static ClusterConfig RelayReviewConfig(int count)
    {
        var config = new ClusterConfig
        {
            Pools = Enumerable.Range(0, count).Select(i => new PoolConfig
            {
                Id = $"review-{i}", Enabled = true, Coin = "bitcoin", Template = ModuleInitializer.CoinTemplates["bitcoin"],
                Address = "pool", RewardRecipients = [],
                PaymentProcessing = new() { Enabled = true, PayoutScheme = PayoutScheme.SOLO }
            }).ToArray(),
            PaymentProcessing = new() { Enabled = true },
            ShareRelays = Enumerable.Range(0, count).Select(_ => new ShareRelayEndpointConfig
                { Url = RelayUrl(), SharedEncryptionKey = RelayTestKey }).ToArray()
        };
        OrdinaryRewardPolicy.Install(config);
        return config;
    }

    private static ZMessage DisputeFrame(PoolConfig pool, int height, bool candidate = true)
    {
        var share = new Share
        {
            PoolId = pool.Id, BlockHeight = height, Miner = "finder", IpAddress = "127.0.0.1",
            Difficulty = 10, NetworkDifficulty = 100, Created = DateTime.UtcNow.AddMinutes(-2),
            IsBlockCandidate = candidate, BlockHash = height.ToString("x64"),
            TransactionConfirmationData = new string(height == 101 ? 'b' : 'a',64), BlockReward = 10
        };
        using var reader = new ZSocket(ZSocketType.PAIR) { ReceiveTimeout = TimeSpan.FromSeconds(5) };
        using var writer = new ZSocket(ZSocketType.PAIR) { SendTimeout = TimeSpan.FromSeconds(5) };
        var address = "inproc://review-" + Guid.NewGuid().ToString("N");
        reader.Bind(address);
        writer.Connect(address);
        using var frame = new ZMessage { new ZFrame(pool.Id), new ZFrame((uint)ShareRelay.WireFormat.Json),
            new ZFrame(JsonConvert.SerializeObject(share)) };
        writer.SendMessage(frame);
        return reader.ReceiveMessage() ?? throw new IOException("Missing review frame");
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RelayFailureIsolation()
    {
        var trust = RelayReviewConfig(2);
        trust.ShareRelays[0].SharedEncryptionKey = null;
        foreach(var pool in trust.Pools)
        {
            pool.PaymentProcessing.Enabled = false;
            OrdinaryRewardPolicy.Install(trust);
            Assert.Throws<PoolStartupException>(() => ShareRelaySecurity.Validate(trust));
        }
        trust.ShareRelays[0].SharedEncryptionKey = RelayTestKey;
        ShareRelaySecurity.Validate(trust);
        trust.ShareRelay = new() { PublishUrl=RelayUrl(), Connect=true, SharedEncryptionKey=RelayTestKey };
        Assert.Throws<PoolStartupException>(() => ShareRelaySecurity.Validate(trust));
        trust.ShareRelay.Connect = false;
        ShareRelaySecurity.Validate(trust);

        foreach(var fail in new[] { 0, 1, 2, -1 })
        {
            await using var db = await Database.Create();
            var config = RelayReviewConfig(3);
            var urls = config.ShareRelays.Select(x => x.Url).ToArray();
            if(fail >= 0) urls[1] = urls[0];
            await using var lab = new AccountingLab(db, config);
            if(fail == 0) await VerifyInterruptedRelayBatch(Path.GetDirectoryName(config.ShareRecoveryFile)!);
            using var rx = new ShareReceiver(config, new StandardClock(), lab.Bus, lab.Recorder, db.Factory);
            var alerts = new List<string>();
            using var notifications = lab.Bus.Listen<AdminNotification>().Subscribe(n => alerts.Add(n.PoolId));
            var threw = false;
            using var broken = lab.Bus.Listen<AdminNotification>().Subscribe(n =>
            {
                if(threw) return;
                threw = true;
                throw new InvalidOperationException("subscriber failed");
            });
            var buffer = new BufferBlock<(string Url, ZMessage Message)>();
            for(var i=1; i<3; i++)
                Assert.True(await buffer.SendAsync((urls[i], DisputeFrame(config.Pools[i], 100+i))));
            await db.SetPaused(false);
            await using var owner = new PostgresPayoutManagerLease(db.Factory);
            Assert.True(await owner.TryAcquireAsync(default));
            Task Dispatch() => rx.ProcessReadyFramesAsync((urls[0], DisputeFrame(config.Pools[0],100)), buffer);
            async Task AssertFenced(int index)
            {
                var pool = config.Pools[index];
                Assert.False(await owner.TryBeginWalletPayoutAsync(default, WalletPayoutBatch.Create(pool.Id,
                    [new Balance {Address="finder",Amount=10}]) with { OrdinaryRewardPolicy=pool.OrdinaryRewardPolicy }));
            }

            if(fail >= 0)
            {
                var id = config.Pools[fail].Id;
                if(fail != 2)
                    await db.Admin.ExecuteAsync($@"CREATE FUNCTION reject_hold() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN IF NEW.poolid='{id}' THEN RAISE EXCEPTION 'injected failure'; END IF; RETURN NEW; END $$;
                    CREATE TRIGGER reject_review BEFORE INSERT ON blocks FOR EACH ROW EXECUTE FUNCTION reject_hold()");
                using var other = await db.AdminFactory.OpenConnectionAsync();
                using var gate = other.BeginTransaction();
                await other.ExecuteAsync("SELECT pg_advisory_xact_lock(" + BlockRepository.RoundGate + ")", new { poolid=id }, gate);
                using var shutdown = new System.Threading.CancellationTokenSource();
                if(fail == 2)
                    Assert.True(await buffer.SendAsync((urls[0],DisputeFrame(config.Pools[0],100))));
                var dispatch = fail == 2 ? rx.ProcessMessages(buffer,shutdown.Token) : Dispatch();
                await Until(async () => await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks") == 2, 10);
                shutdown.Cancel();
                foreach(var index in Enumerable.Range(0,3).Where(i => i != fail))
                    await AssertFenced(index);
                if(fail == 2)
                {
                    // Leave the gate locked until after the whole stop and restart
                    // check. No dependency on a remote lock holder releasing it.
                    var staged = ShareRecoveryFatalState.PendingRelayPath(config.ShareRecoveryFile);
                    var receipts = await File.ReadAllTextAsync(staged);
                    for(var i=0;i<3;i++) Assert.Contains((100+i).ToString("x64"),receipts);
                    await using var cold = new AccountingLab(db,config,reuseDirectory:true);
                    Assert.Contains("Interrupted relay dispute",
                        Assert.Throws<PoolStartupException>(cold.Fatal.EnsureStartupAllowed).Message);
                    await dispatch.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.True(lab.Coordinator.IsFailStopRequested);
                }
                else
                {
                    gate.Rollback();
                    var error = await Assert.ThrowsAsync<LedgerVerificationException>(() => dispatch.WaitAsync(TimeSpan.FromSeconds(15)));
                    Assert.Contains(id, error.Message);
                }
                Assert.True(lab.Coordinator.IsFailStopRequested);
                await using var restarted = new AccountingLab(db, config, reuseDirectory:true);
                Assert.Throws<PoolStartupException>(restarted.Fatal.EnsureStartupAllowed);
                Assert.Empty(alerts);
            }
            else
            {
                await Dispatch();
                Assert.False(File.Exists(ShareRecoveryFatalState.PendingRelayPath(config.ShareRecoveryFile)));
                Assert.True(threw);
                Assert.Equal(config.Pools.Select(x => x.Id), alerts);
                Assert.False(lab.Coordinator.IsFailStopRequested);
                for(var i=0; i<3; i++) await AssertFenced(i);
                var delivered = new List<Share>();
                using var sub = lab.Bus.Listen<Share>().Subscribe(delivered.Add);
                using var ordinary = DisputeFrame(config.Pools[0], 105, false);
                await rx.ProcessMessageAsync(urls[0], ordinary);
                Assert.Equal("finder", Assert.Single(delivered).Miner);
                var dir = ShareRecorder.RelayInbox(config.ShareRecoveryFile,urls[0]);
                await File.WriteAllTextAsync(Path.Combine(dir,"admission.paused"),"");
                using var another = DisputeFrame(config.Pools[0],106);
                await Assert.ThrowsAsync<LedgerVerificationException>(() => rx.ProcessMessageAsync(urls[0],another));
                Assert.True(lab.Coordinator.IsFailStopRequested);
                await AssertFenced(0);
            }
            for(var i=0; i<3; i++)
            {
                var text = await File.ReadAllTextAsync(ShareRecorder.RewardConflictPath(config.ShareRecoveryFile, urls[i]));
                Assert.Contains((100+i).ToString("x64"), text);
            }
            Assert.Equal(0, await db.Admin.ExecuteScalarAsync<int>(@"SELECT (SELECT count(*) FROM balances)
                + (SELECT count(*) FROM shares) + (SELECT count(*) FROM miningcore_payout_control.batches)"));
        }
    }

    private static async Task VerifyInterruptedRelayBatch(string root)
    {
        var config = new ClusterConfig { ShareRecoveryFile=Path.Combine(root,"interrupted.json"),
            ShareRecoveryStateDirectory=Path.Combine(root,"state") };
        var start = new ProcessStartInfo("dotnet") { UseShellExecute=false, RedirectStandardOutput=true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"Miningcore.Tests.ProcessHost.dll"));
        start.ArgumentList.Add("relay-stage");
        start.ArgumentList.Add(config.ShareRecoveryFile);
        using var child = Process.Start(start);
        try
        {
            Assert.Equal("staged", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
        }
        finally
        {
            if(!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        var fatal = new ShareRecoveryFatalState(config,new ProcessStatus());
        Assert.Contains("Interrupted relay dispute",Assert.Throws<PoolStartupException>(fatal.EnsureStartupAllowed).Message);
        var batch = await File.ReadAllTextAsync(ShareRecoveryFatalState.PendingRelayPath(config.ShareRecoveryFile));
        for(var i=1;i<=3;i++)
        {
            Assert.Contains(i.ToString("x64"),batch);
            Assert.Contains(ShareRecorder.RelayEndpointId("lab-" + i),batch);
        }
    }

    [PostgresIntegrationFact]
    public async Task CustodialPolicy_RelayReviewAndPublicHistory()
    {
        await using var db = await Database.Create();
        var config = RelayReviewConfig(1);
        var pool = config.Pools.Single();
        var id = pool.Id;
        var url = config.ShareRelays.Single().Url;
        await using var lab = new AccountingLab(db, config);
        using var receiver = new ShareReceiver(config, new StandardClock(), lab.Bus, lab.Recorder, db.Factory);
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var shares = new ShareRepository(mapper);
        var b = new ContainerBuilder();
        b.RegisterModule(new AutofacModule());
        b.RegisterInstance(config);
        b.RegisterInstance(db.Factory).As<IConnectionFactory>();
        b.RegisterInstance(mapper).As<AutoMapper.IMapper>();
        b.RegisterInstance(new ConcurrentDictionary<string,IMiningPool>());
        b.RegisterInstance(balances).AsImplementedInterfaces();
        b.RegisterInstance(blocks).AsImplementedInterfaces();
        b.RegisterInstance(shares).AsImplementedInterfaces();
        b.RegisterInstance(new MinerRepository(mapper)).AsImplementedInterfaces();
        b.RegisterInstance(new PaymentRepository(mapper)).AsImplementedInterfaces();
        b.RegisterInstance(new StandardClock()).As<IMasterClock>();
        b.RegisterInstance(new StatsRepository(mapper,new StandardClock())).AsImplementedInterfaces();
        using var services = b.Build();
        var api = new PoolApiController(services,null) { ControllerContext = new()
            { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };
        var policy = pool.OrdinaryRewardPolicy;
        var hash = 100.ToString("x64");
        var proof = new string('a',64);
        var created = DateTime.UtcNow.Date.AddHours(-2);
        var candidate = await db.Admin.ExecuteScalarAsync<long>(@"INSERT INTO blocks
            (poolid,blockheight,networkdifficulty,miner,hash,status,transactionconfirmationdata,created,ordinaryrewardpolicy)
            VALUES(@id,100,100,'finder',@hash,'pending',@proof,@created,@policy) RETURNING id",
            new {id,hash,proof,created,policy});
        await db.Admin.ExecuteAsync(@"INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
            VALUES(@id,'finder','',101,25,100,@created + interval '1 minute')",new {id,created});

        async Task PublicHistory()
        {
            Assert.Single(await api.PagePoolBlocksAsync(id,0));
            Assert.Single(await api.PageMinerBlocksAsync(id,"finder",0));
            var all = await api.PagePoolBlocksV2Async(id,0);
            var miner = await api.PageMinerBlocksV2Async(id,"finder",0);
            Assert.Equal(1u,all.ItemCount);
            Assert.Equal(1u,miner.ItemCount);
            Assert.Equal(100UL,Assert.Single(all.Result).BlockHeight);
            Assert.Equal(100UL,Assert.Single(miner.Result).BlockHeight);
            Assert.Equal(1u,await blocks.GetPoolBlockCountAsync(db.Admin,id,default));
            Assert.Equal(1u,await blocks.GetMinerBlockCountAsync(db.Admin,id,"finder",default));
            Assert.Equal(created,await blocks.GetLastMinerBlockTimeAsync(db.Admin,id,"finder",default));
            var start = await blocks.GetLastPoolBlockTimeAsync(db.Admin,id,default);
            Assert.Equal(created,start);
            Assert.Equal(created,(await blocks.GetBlockBeforeAsync(db.Admin,id,
                [BlockStatus.Pending,BlockStatus.Quarantined,BlockStatus.Orphaned],DateTime.UtcNow.AddDays(1))).Created);
            Assert.Equal(0.25,await shares.GetMinerEffortBetweenCreatedAsync(db.Admin,id,"finder",start.Value,DateTime.UtcNow,default));
        }

        async Task Dispute(int height)
        {
            using var msg = DisputeFrame(pool,height);
            await receiver.ProcessMessageAsync(url,msg);
        }
        await db.Admin.ExecuteAsync("SET TIME ZONE 'UTC'; SET DateStyle='ISO, YMD'; SET extra_float_digits=3");
        await db.SetPaused(true);
        var script = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Ops","resolve-relay-reward-hold.sql")))
            .Replace(":'review'","@document").Replace(":'approved_sha256'","@digest");
        async Task<string> Review(string decision)
        {
            var evidence = await File.ReadAllBytesAsync(ShareRecorder.RewardConflictPath(config.ShareRecoveryFile,url));
            return await db.Admin.QuerySingleAsync<string>(@"SELECT jsonb_build_object(
                'database',current_database(), 'system',(SELECT system_identifier::text FROM pg_control_system()),
                'database_oid',(SELECT oid::text FROM pg_database WHERE datname=current_database()),
                'blocks_oid','public.blocks'::regclass::oid::text, 'original',to_jsonb(b),
                'evidence_sha256',@digest::text, 'inventory','all endpoints reconciled',
                'approved_by','lab-reviewer', 'reason','verified in lab', 'decision',@decision::text)
                || CASE @decision::text
                    WHEN 'duplicate' THEN jsonb_build_object('coinbase_txid',@proof::text,
                        'candidate_id',@candidate::bigint,'policy',@policy::text)
                    WHEN 'restore-solo' THEN jsonb_build_object('coinbase_txid',@proof::text,
                        'received_utc',@created::text,'policy',@policy::text)
                    ELSE '{}'::jsonb END
                FROM blocks b WHERE status='quarantined' AND poolid=@id",
                new {id, digest=Convert.ToHexStringLower(SHA256.HashData(evidence)), decision, proof,
                    created=created.AddMinutes(2).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",System.Globalization.CultureInfo.InvariantCulture),
                    candidate, policy});
        }
        async Task Resolve(string document, bool invalid = false)
        {
            var digest = invalid ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document)));
            using var tx = db.Admin.BeginTransaction();
            await db.Admin.ExecuteAsync(script,new {document,digest},tx);
            tx.Commit();
        }
        await PublicHistory();
        await Dispute(100);
        await PublicHistory();
        Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        var stale = await Review("duplicate");
        await Dispute(100);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(stale));
        var wrong = await Review("restore-solo");
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(wrong));
        await db.Admin.ExecuteAsync("UPDATE blocks SET type=NULL,source=NULL WHERE status='quarantined'");
        await PublicHistory(); // Preview marker without a type
        var duplicate = await Review("duplicate");
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(duplicate,true));
        await Resolve(duplicate);
        await PublicHistory();
        Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        await Dispute(101);
        // Even a new height cannot reuse the previous coinbase.
        var reused = await Review("restore-solo");
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(reused));
        proof = new string('b',64);
        var restore = await Review("restore-solo");
        await Resolve(restore);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(restore));
        await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,policy,default);
        Assert.Equal(2,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM blocks WHERE status='orphaned' AND transactionconfirmationdata LIKE 'relay-resolved:%lab-reviewer%'"));
        var pending = await blocks.GetPendingBlocksForPoolAsync(db.Admin,id);
        Assert.Equal(2,pending.Length);
        var winner = pending.Single(x => x.BlockHeight==101);
        var mining = Substitute.For<IMiningPool>();
        mining.Config.Returns(pool);
        var handler = Substitute.For<IPayoutHandler>();
        handler.UpdateBlockRewardBalancesAsync(default,default,default,default,default).ReturnsForAnyArgs(10m);
        var manager = new PayoutManager(services,db.Factory,blocks,shares,balances,config,lab.Bus,
            Substitute.For<IPayoutManagerLease>(),new ProcessStatus());
        winner.Status = BlockStatus.Confirmed;
        winner.ConfirmationProgress = 1;
        winner.Reward = 10;
        await manager.RunBlockUpdateTransactionAsync(pool,winner,(c,t) => manager.ApplyConfirmedBlockAsync(
            c,t,mining,winner,handler,new SOLOPaymentScheme(shares,balances),default));
        await manager.RunBlockUpdateTransactionAsync(pool,winner,(_,_) => throw new InvalidOperationException("Duplicate reward"));
        Assert.Equal(10m,await balances.GetBalanceAsync(db.Admin,id,"finder"));
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes"));
        Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        // The real settlement may change classification and reward, not the
        // original receipt. A repeat delivery may link it but never pay it again.
        await Dispute(101);
        candidate = await db.Admin.ExecuteScalarAsync<long>("SELECT id FROM blocks WHERE status='confirmed'");
        var repeat = JsonNode.Parse(await Review("duplicate"))!;
        var restoreId = JsonNode.Parse(restore)!["original"]!["id"]!.ToString();
        repeat["prior_resolutions"] = new JsonObject
        {
            [restoreId] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(restore)))
        };
        var approved = repeat.ToJsonString();
        await db.Admin.ExecuteAsync("UPDATE blocks SET confirmationprogress=0.5 WHERE id=@candidate",new {candidate});
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(approved));
        Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        Assert.Equal(10m,await balances.GetBalanceAsync(db.Admin,id,"finder"));
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes"));
        await db.Admin.ExecuteAsync("UPDATE blocks SET confirmationprogress=1 WHERE id=@candidate",new {candidate});
        await db.Admin.ExecuteAsync("UPDATE blocks SET created=created+interval '1 microsecond' WHERE id=@candidate",new {candidate});
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(approved));
        Assert.True(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        await db.Admin.ExecuteAsync("UPDATE blocks SET created=created-interval '1 microsecond' WHERE id=@candidate",new {candidate});
        await Resolve(approved);
        Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        Assert.Equal(1,await db.Admin.ExecuteScalarAsync<int>("SELECT count(*) FROM balance_changes"));
        await OrdinaryRewardPolicy.VerifyAsync(db.Admin,id,policy,default);
        await Dispute(103);
        var noAward = await Review("no-entitlement");
        await db.SetPaused(false);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Resolve(noAward));
        await db.SetPaused(true);
        await Resolve(noAward);
        Assert.False(await BlockRepository.HasMergedWalletHoldAsync(db.Admin,null,id,default));
        Assert.Equal(10m,await balances.GetBalanceAsync(db.Admin,id,"finder"));
        await db.Admin.ExecuteAsync(@"INSERT INTO blocks(poolid,blockheight,networkdifficulty,miner,status,transactionconfirmationdata,created)
            VALUES(@id,102,100,'finder','quarantined','actual observation',now())",new {id});
        Assert.Single(await api.PagePoolBlocksAsync(id,0,state:[BlockStatus.Quarantined]));
    }
}
