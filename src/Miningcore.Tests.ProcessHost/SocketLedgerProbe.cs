using Autofac;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Miningcore;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Time;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;

internal static class SocketLedgerProbe
{
    private static int BackendPort => int.Parse(Environment.GetEnvironmentVariable("MININGCORE_SOCKET_TEST_PORT")
        ?? throw new InvalidOperationException("Missing physical-copy fixture port"),System.Globalization.CultureInfo.InvariantCulture);
    private static string SocketFile => $".s.PGSQL.{BackendPort}";
    internal static async Task<int> SettleRecoveredPropAsync(string original)
    {
        var cf=new PgConnectionFactory(new NpgsqlConnectionStringBuilder {Host=original,Port=BackendPort,
            Database="postgres",Username="miningcore"}.ConnectionString,true);
        var mapper=AutoMapperFactory.CreateMapper();
        var shares=new ShareRepository(mapper); var blocks=new BlockRepository(mapper); var balances=new BalanceRepository(mapper);
        var cfg=new PoolConfig {Id="prop-recovery",Template=new BitcoinTemplate {Symbol="LTC"}};
        using var con=await cf.OpenConnectionAsync();
        using var tx=con.BeginTransaction();
        var scheme=new Miningcore.Payments.PaymentSchemes.PROPPaymentScheme(cf,shares,blocks,balances);
        await scheme.UpdateBalancesAsync(con,tx,new PayoutTopologyNode.ConfiguredPool(cfg),
            new WalletProbe(cf,mapper,shares,blocks,balances,new MessageBus(),cfg),
            new Block {PoolId=cfg.Id,BlockHeight=200,Type="merged-parent",Created=DateTime.UtcNow.AddSeconds(1)}, 100m,default);
        tx.Commit();
        return 0;
    }
    internal static async Task<int> BeamJournalCopyAsync(string original,string copy,string path)
    {
        static PgConnectionFactory Factory(string host)=>new(new NpgsqlConnectionStringBuilder {
            Host=host,Database="postgres",Username="miningcore",Port=BackendPort}.ConnectionString,pinRecoverySocket:true);
        var db=Factory(original);
        var second=Factory(copy);
        var mapper=AutoMapperFactory.CreateMapper();
        var bus=new MessageBus();
        var pool=new PoolConfig {Id="pure-journal",Template=new BeamCoinTemplate()};
        var cfg=new ClusterConfig {Pools=[pool],PaymentProcessing=new(),ShareRecoveryFile=path+".active",ShareRecoveryStateDirectory=path+".state"};
        ShareRecorder Recorder(IConnectionFactory f)=>new(f,mapper,new(),new ShareRepository(mapper),new BlockRepository(mapper),cfg,bus);
        using var origin=Recorder(db);
        await origin.StartAsync(default);
        var share=new Miningcore.Blockchain.Share {PoolId=pool.Id,BlockHeight=7,Miner="finder",Difficulty=1,NetworkDifficulty=2,
            IsBlockCandidate=true,Created=DateTime.UtcNow,IpAddress=""};
        await Miningcore.Blockchain.Beam.BeamDeferredCredit.PersistCurrentAsync(bus,share,new string('0',Miningcore.Blockchain.Beam.BeamConstants.NonceSize),
            new string('a',Miningcore.Blockchain.Beam.BeamConstants.SolutionSize));
        await origin.StopAsync(default);
        using var a=await db.OpenConnectionAsync();
        using var b=await second.OpenConnectionAsync();
        var row=await a.QuerySingleAsync<(string Record,string Json)>("SELECT record,to_jsonb(r)::text FROM beam_journal_receipts r WHERE poolid=@Id",new {pool.Id});
        // The simulated copy must contain a valid reservation, including its parent gate.
        await b.ExecuteAsync("INSERT INTO beam_receipt_gate(poolid) VALUES (@Id)",new {pool.Id});
        await b.ExecuteAsync("INSERT INTO beam_journal_receipts SELECT (jsonb_populate_record(NULL::beam_journal_receipts,@Json::jsonb)).*",new {row.Json});
        var note=Newtonsoft.Json.JsonConvert.DeserializeObject<Miningcore.Blockchain.Share>(row.Record);
        note.BeamJournalOutcome=true;
        var bytes=Newtonsoft.Json.JsonConvert.SerializeObject(note)+"\n";
        await File.WriteAllTextAsync(path,bytes);
        using var redirected=Recorder(second);
        try { await redirected.RecoverSharesAsync(path); return 1; }
        catch(InvalidDataException ex) when(ex.Message.Contains("recorder's payout ledger")) {}
        if(await File.ReadAllTextAsync(path)!=bytes || !await b.ExecuteScalarAsync<bool>(@"SELECT
            NOT EXISTS(SELECT FROM share_recovery_imports WHERE filename=@name) AND
            EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@Id AND accepted IS NULL AND outcomepending)",new {pool.Id,name=Path.GetFileName(path)})) return 2;
        using var recovery=Recorder(db);
        await recovery.RecoverSharesAsync(path);
        return await a.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM share_recovery_imports WHERE filename=@name)
            AND NOT EXISTS(SELECT FROM beam_journal_receipts WHERE poolid=@Id)
            AND (SELECT count(*) FROM shares WHERE poolid=@Id)=1",new {pool.Id,name=Path.GetFileName(path)}) ? 0 : 3;
    }

    internal static async Task<int> RunAsync(string alias, string original, string copy, string expected)
    {
        static string Settings(string host) => new NpgsqlConnectionStringBuilder {
            Host=host, Database="postgres", Username="miningcore", Port=BackendPort }.ConnectionString;
        // A short socket pathname is usable even if its physical directory name
        // exceeds the kernel's byte (not character) limit. Ordinary traffic must
        // still connect; a pinned operation must explain the failure without paths.
        var parent=Path.GetDirectoryName(alias)!;
        var longDir=Directory.CreateDirectory(Path.Combine(parent,new string('é',52))).FullName;
        var shortAlias=Path.Combine(parent,"short");
        Directory.CreateSymbolicLink(shortAlias,longDir);
        File.CreateSymbolicLink(Path.Combine(longDir,SocketFile),Path.Combine(original,SocketFile));
        var ordinary=new PgConnectionFactory(Settings(shortAlias));
        using(var con=await ordinary.OpenConnectionAsync())
            if(await con.ExecuteScalarAsync<int>("SELECT 1")!=1) return 6;
        foreach(var dedicated in new[]{false,true})
        {
            try
            {
                using var con=dedicated ? await ordinary.OpenDedicatedConnectionAsync(default)
                    : await new PgConnectionFactory(Settings(shortAlias),pinRecoverySocket:true).OpenConnectionAsync();
                return 7;
            }
            catch(PostgresConnectionException ex) when(ex.Category==PostgresConnectFailure.PinnedSocketPathTooLong &&
                ex.Message.Contains("shorter real socket directory") && !ex.Message.Contains(parent) && ex.InnerException==null) { }
        }
        // A failed first lookup must not poison the cached payout endpoint.
        var retrying=(PgConnectionFactory)PgConnectionFactory.ForPayout(ordinary);
        try { using var unexpected=await retrying.OpenDedicatedConnectionAsync(default); return 8; }
        catch(PostgresConnectionException ex) when(ex.Category==PostgresConnectFailure.PinnedSocketPathTooLong) { }
        Directory.Delete(shortAlias);
        Directory.CreateSymbolicLink(shortAlias,original);
        using(var fixedConnection=await retrying.OpenDedicatedConnectionAsync(default))
            if(((NpgsqlConnection)fixedConnection).Host!=original) return 9;

        var factory=new PgConnectionFactory(Settings(alias), pinRecoverySocket:true);
        var repository=new ShareRepository(null);
        using(var attached=await factory.OpenConnectionAsync())
        {
            // Alias currently targets the physical copy. Redirect while the backend lives.
            if(((NpgsqlConnection)attached).Host!=copy) return 1;
            Directory.Delete(alias);
            Directory.CreateSymbolicLink(alias,original);
            if(await repository.GetRecoveryLedgerAsync(attached,false,default)==expected) return 2;
            try { await repository.GetRecoveryLedgerAsync(attached,false,default,legacy:true); return 5; }
            catch(InvalidDataException) { /* v3 cannot authenticate a redirected alias */ }
            using var tx=attached.BeginTransaction();
            try
            {
                await repository.TryRegisterRecoveryImportAsync(attached,tx,new string('a',64),"fixture",1,default,expected);
                return 3;
            }
            catch(InvalidDataException) { tx.Rollback(); }
        }
        // Logical reopen must not rent the idle copy connector from the alias's old pool.
        using var reopened=await factory.OpenConnectionAsync();
        if(await repository.GetRecoveryLedgerAsync(reopened,false,default)!=expected) return 4;

        await CheckPayoutAsync(new PgConnectionFactory(Settings(alias),false,localPayout:true),alias,original,copy);

        // Compute a real pre-v4 endpoint digest with a raw, historically opened connection.
        using var old=new NpgsqlConnection(Settings(Path.Combine(original,"..",Path.GetFileName(original))));
        await old.OpenAsync();
        Console.WriteLine(await old.ExecuteScalarAsync<string>(@"SELECT encode(sha256(convert_to(jsonb_build_array(
            @endpoint::text,current_database(),(SELECT oid::text FROM pg_database WHERE datname=current_database()),
            'public'::regnamespace::oid::text,'shares'::regclass::oid::text,'share_recovery_imports'::regclass::oid::text,
            to_regclass('beam_proof_claims')::oid::text)::text,'UTF8')),'hex')",new {endpoint=old.DataSource}));
        return 0;
    }

    private static async Task CheckPayoutAsync(PgConnectionFactory runtime, string alias, string original, string copy)
    {
        var mapper = AutoMapperFactory.CreateMapper();
        var blocks = new BlockRepository(mapper);
        var shares = new ShareRepository(mapper);
        var balances = new BalanceRepository(mapper);
        var bus = new MessageBus();
        var config = new PoolConfig { Id="socket-payout", Enabled=true, Template=new BeamCoinTemplate {Symbol="BEAM"},
            PaymentProcessing=new PoolPaymentProcessingConfig {MinimumPayment=1} };
        var registrations = new ContainerBuilder();
        var cluster = new ClusterConfig {Pools=[config],PaymentProcessing=new ClusterPaymentProcessingConfig(),
            ShareRecoveryFile=Path.Combine(Path.GetDirectoryName(alias)!,"beam-intake")};
        registrations.RegisterInstance(cluster);
        registrations.RegisterInstance(mapper).As<AutoMapper.IMapper>();
        registrations.RegisterInstance(runtime).As<IConnectionFactory>();
        registrations.RegisterInstance(new Miningcore.Api.Responses.AdminGcStats());
        registrations.RegisterInstance(new MinerRepository(mapper)).AsImplementedInterfaces();
        registrations.RegisterInstance(new PaymentRepository(mapper)).AsImplementedInterfaces();
        registrations.RegisterInstance(balances).AsImplementedInterfaces();
        registrations.RegisterInstance(new StandardClock()).As<IMasterClock>();
        registrations.RegisterInstance(new StatsRepository(mapper,new StandardClock())).AsImplementedInterfaces();
        registrations.RegisterInstance(blocks).AsImplementedInterfaces();
        registrations.RegisterInstance(shares).AsImplementedInterfaces();
        registrations.RegisterInstance(new System.Collections.Concurrent.ConcurrentDictionary<string,IMiningPool>());
        using var services = registrations.Build();
        var api = new Miningcore.Api.Controllers.AdminApiController(services);
        var dashboard = new Miningcore.Api.Controllers.PoolApiController(services,null) {
            ControllerContext=new Microsoft.AspNetCore.Mvc.ControllerContext {HttpContext=new Microsoft.AspNetCore.Http.DefaultHttpContext()}};
        await using var lease = new PostgresPayoutManagerLease(runtime);
        async Task AssertNoLease()
        {
            try
            {
                using var unbound = await PgConnectionFactory.ForPayout(runtime).OpenConnectionAsync();
                throw new InvalidOperationException("Unleased financial connection was accepted");
            }
            catch(PostgresConnectionException ex) when(ex.Category == PostgresConnectFailure.PayoutEndpointMismatch) { }
        }
        await AssertNoLease();
        await lease.ValidateWalletControlAsync(default);
        if(!await lease.TryAcquireAsync(default)) throw new InvalidOperationException("Fixture did not acquire the payout lease");
        var manager = new PayoutManager(services,runtime,blocks,shares,balances,
            new ClusterConfig {PaymentProcessing=new ClusterPaymentProcessingConfig()},bus,lease,new ProcessStatus());
        var handler = new WalletProbe(runtime,mapper,shares,blocks,balances,bus,config);
        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias,copy);
        try
        {
            // Prime the ordinary alias pool on the held copy. No eligible liability exists
            // on the lease's clear database yet: a mixed read/admission would call the wallet.
            using(var mining = await runtime.OpenConnectionAsync())
                if(await balances.GetBalanceAsync(mining,config.Id,"copy-only") != 9) throw new InvalidOperationException("Fixture did not select the copy");
            var batch=WalletPayoutBatch.Create("api-probe",[new Balance {Address="fixture",Amount=1}]);
            if(!await lease.TryBeginWalletPayoutAsync(default,batch)) throw new InvalidOperationException("Missing fixture batch");
            var state=(await api.GetWalletPayoutControl(default)).Value;
            if(state is not {Paused:false, Revision:2, OutstandingBatches:1})
                throw new InvalidOperationException("Wallet status did not describe the active payout ledger");
            await lease.CompleteWalletPayoutAsync(default);
            await manager.PayoutPoolBalancesAsync(null,config,handler,default);
            if(handler.Calls != 0) throw new InvalidOperationException("Admitted a cross-ledger balance");

            using(var recorder=new ShareRecorder(runtime,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cluster,bus))
            {
                await recorder.StartAsync(default);
                try
                {
                    var share=new Miningcore.Blockchain.Share {PoolId=config.Id,Miner="credited",BlockHeight=41,
                        Difficulty=1,NetworkDifficulty=2,Created=DateTime.UtcNow,IpAddress="",BeamOriginReceipt=true};
                    bus.SendMessage(share);
                    if(!share.HasPersistenceAdmission) throw new InvalidOperationException("No share receipt");
                    await share.PersistenceAdmission.WaitAsync(TimeSpan.FromSeconds(10));
                    var candidate=new Miningcore.Blockchain.Share {PoolId="socket-dispute",Miner="finder",BlockHeight=42,
                        Difficulty=1,NetworkDifficulty=2,Created=DateTime.UtcNow,IpAddress="",IsBlockCandidate=true};
                    await Miningcore.Blockchain.Beam.BeamDeferredCredit.PersistCurrentAsync(bus,candidate,
                        new string('0',Miningcore.Blockchain.Beam.BeamConstants.NonceSize),
                        new string('a',Miningcore.Blockchain.Beam.BeamConstants.SolutionSize));
                    await candidate.RecordBeamOutcome(true);
                    await candidate.RecordBeamOutcome(false);
                }
                finally { await recorder.StopAsync(default); }
            }

            // Even swapping real (non-symlink) socket entries cannot authenticate a
            // different live server. Force a new connector rather than renting the old one.
            var leaf = Path.Combine(original,SocketFile);
            var other = Path.Combine(copy,SocketFile);
            var saved = Path.Combine(original,"saved.sock");
            File.Move(leaf,saved);
            try
            {
                File.Move(other,leaf);
                try
                {
                    NpgsqlConnection.ClearAllPools();
                    try
                    {
                        await manager.PayoutPoolBalancesAsync(null,config,handler,default);
                        throw new InvalidOperationException("Accepted a substituted physical backend");
                    }
                    catch(PostgresConnectionException ex) when(ex.Category == PostgresConnectFailure.PayoutEndpointMismatch) { }
                    if(handler.Calls != 0) throw new InvalidOperationException("Invoked wallet after backend substitution");
                    if((await api.GetWalletPayoutControl(default)).Result is not Microsoft.AspNetCore.Mvc.ObjectResult {StatusCode:503})
                        throw new InvalidOperationException("Wallet status must be unknown when the lease is unverifiable");
                    async Task Unavailable(Func<Task> action)
                    {
                        try { await action(); }
                        catch(Miningcore.Api.ApiException ex) when(ex.ResponseStatusCode==503) { return; }
                        throw new InvalidOperationException("Miner endpoint did not refuse an unverifiable ledger");
                    }
                    await Unavailable(()=>api.GetMinerBalanceAsync(config.Id,"copy-only"));
                    await Unavailable(()=>api.GetMinerSettingsAsync(config.Id,"copy-only"));
                    await Unavailable(()=>api.SetMinerSettingsAsync(config.Id,"copy-only",new() {PaymentThreshold=20}));
                    await Unavailable(()=>dashboard.GetMinerInfoAsync(config.Id,"copy-only"));
                    await Unavailable(()=>dashboard.PageMinerPaymentsV2Async(config.Id,"copy-only",0));
                    await Unavailable(()=>dashboard.PageMinerBalanceChangesV2Async(config.Id,"copy-only",0));
                    await Unavailable(()=>dashboard.PageMinerEarningsByDayV2Async(config.Id,"copy-only",0));
                }
                finally { File.Move(leaf,other); NpgsqlConnection.ClearAllPools(); }
            }
            finally { File.Move(saved,leaf); }

            using var seed = new NpgsqlConnection(new NpgsqlConnectionStringBuilder {
                Host=original, Database="postgres", Username="miningcore", Port=BackendPort }.ConnectionString);
            await seed.OpenAsync();
            if(!await blocks.HasBeamOutcomeConflictAsync(seed,null,"socket-dispute") ||
                !await seed.ExecuteScalarAsync<bool>(@"SELECT EXISTS(SELECT FROM shares WHERE poolid='socket-payout' AND miner='credited')
                    AND EXISTS(SELECT FROM beam_receipt_windows WHERE poolid='socket-payout' AND height=41 AND revision>0)"))
                throw new InvalidOperationException("Acknowledged credit, window or dispute missing on the payout ledger");
            using(var tx = seed.BeginTransaction())
            {
                await balances.AddAmountAsync(seed,tx,config.Id,"original-only",3,"fixture");
                tx.Commit();
            }
            if(await api.GetMinerBalanceAsync(config.Id,"original-only")!=3 ||
                (await api.SetMinerSettingsAsync(config.Id,"original-only",new() {PaymentThreshold=4})).PaymentThreshold!=4 ||
                (await api.GetMinerSettingsAsync(config.Id,"original-only")).PaymentThreshold!=4)
                throw new InvalidOperationException("Admin did not read and update the lease ledger");
            await manager.PayoutPoolBalancesAsync(null,config,handler,default);
            if(handler.Calls!=0) throw new InvalidOperationException("Wallet ignored the acknowledged threshold");
            if((await dashboard.GetMinerInfoAsync(config.Id,"original-only")).PendingBalance!=3)
                throw new InvalidOperationException("Dashboard and admin balance disagree");
            await api.SetMinerSettingsAsync(config.Id,"original-only",new() {PaymentThreshold=1});
            await manager.PayoutPoolBalancesAsync(null,config,handler,default);
            if(handler.Calls != 1) throw new InvalidOperationException("Original payment did not complete");
            var history=await dashboard.PageMinerPaymentsV2Async(config.Id,"original-only",0);
            var changes=await dashboard.PageMinerBalanceChangesV2Async(config.Id,"original-only",0);
            if(history.ItemCount!=1 || history.Result.Single().Amount!=3 || changes.ItemCount!=2 || changes.Result.Length!=2 ||
                (await dashboard.GetMinerInfoAsync(config.Id,"original-only")).TotalPaid!=3)
                throw new InvalidOperationException("Dashboard history or count came from the copy");
        }
        finally
        {
            Directory.Delete(alias);
            Directory.CreateSymbolicLink(alias,original);
        }
        await lease.DisposeAsync();
        await AssertNoLease();
        if((await api.GetWalletPayoutControl(default)).Result is not Microsoft.AspNetCore.Mvc.ObjectResult {StatusCode:503})
            throw new InvalidOperationException("Stopped payout owner reported a known status");
        await CheckHostedDrainAsync(runtime,services,mapper,shares,blocks,balances,bus,cluster);
    }

    private static async Task CheckHostedDrainAsync(PgConnectionFactory runtime, ILifetimeScope scope,
        AutoMapper.IMapper mapper, ShareRepository shares, BlockRepository blocks, BalanceRepository balances,
        MessageBus bus, ClusterConfig cluster)
    {
        cluster.PaymentProcessing.Enabled=true;
        cluster.Pools[0].PaymentProcessing.Enabled=true;
        var builder=Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        var registrations=builder.Services;
        registrations.AddSingleton(scope);
        registrations.AddSingleton<IConnectionFactory>(runtime);
        registrations.AddSingleton<Miningcore.Persistence.Repositories.IShareRepository>(shares);
        registrations.AddSingleton<Miningcore.Persistence.Repositories.IBlockRepository>(blocks);
        registrations.AddSingleton<Miningcore.Persistence.Repositories.IBalanceRepository>(balances);
        registrations.AddSingleton<IMessageBus>(bus);
        registrations.AddSingleton<IMasterClock>(new StandardClock());
        registrations.AddSingleton(cluster);
        registrations.AddSingleton<IProcessStatus>(new ProcessStatus());
        await using var lease=new PostgresPayoutManagerLease(runtime);
        registrations.AddSingleton<IPayoutManagerLease>(lease);
        registrations.AddSingleton(_=>new ShareRecorder(runtime,mapper,new Newtonsoft.Json.JsonSerializerSettings(),shares,blocks,cluster,bus));
        Miningcore.Program.ConfigureAccountingHostedServices(registrations,cluster);
        using var host=builder.Build();
        var hosted=host.Services.GetServices<IHostedService>().ToArray();
        if(hosted is not [PayoutManager, ShareRecorder, ShareReceiver])
            throw new InvalidOperationException("Recorder shutdown must precede payout lease release");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await host.StartAsync(deadline.Token);
        using var check=await PgConnectionFactory.ForLocalAccounting(runtime).OpenConnectionAsync();
        const string count="SELECT count(*) FROM shares WHERE poolid='socket-payout' AND miner='on-stop'";
        var walletStopped=false;
        using var lastShare=host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
        {
            walletStopped=((PayoutManager)hosted[0]).ExecuteTask?.IsCompleted==true;
            bus.SendMessage(new Miningcore.Blockchain.Share {PoolId="socket-payout",Miner="on-stop",IpAddress="",
                Created=DateTime.UtcNow,BlockHeight=45,Difficulty=1,NetworkDifficulty=2});
        });
        await host.StopAsync(deadline.Token);
        if(!walletStopped) throw new InvalidOperationException("Direct host stop did not quiesce wallet work before drain");
        if(await check.ExecuteScalarAsync<int>(count)!=1 || File.Exists(cluster.ShareRecoveryFile))
            throw new InvalidOperationException("Shutdown did not flush exactly once to the healthy ledger");
        try { using var unexpected=await PgConnectionFactory.ForLocalAccounting(runtime).OpenConnectionAsync(); }
        catch(PostgresConnectionException ex) when(ex.Category==PostgresConnectFailure.PayoutEndpointMismatch) { return; }
        throw new InvalidOperationException("Shutdown retained the payout lease");
    }

    private sealed class ProbeClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>ticks;
        internal void Advance(int seconds)=>ticks+=TimeSpan.FromSeconds(seconds).Ticks;
    }

    internal static async Task<int> CheckTcpAsync(string alias,string original,string copy,int port)
    {
        void Route(string target)
        {
            Directory.Delete(alias);
            Directory.CreateSymbolicLink(alias,target);
        }
        var runtime=new PgConnectionFactory(new NpgsqlConnectionStringBuilder {Host="127.0.0.1",Port=port,
            Database="postgres",Username="miningcore",Pooling=false,SslMode=SslMode.Disable}.ConnectionString,false,localPayout:true);
        foreach(var user in new[]{"miningcore","postgres"})
        {
            using var refused=new NpgsqlConnection(new NpgsqlConnectionStringBuilder {Host="127.0.0.1",Port=port,
                Database="postgres",Username=user,Password=Guid.NewGuid().ToString("N"),Pooling=false,SslMode=SslMode.Disable}.ConnectionString);
            try { await refused.OpenAsync(); throw new InvalidOperationException("Relay accepted an invalid credential"); }
            catch(PostgresException ex) when(ex.SqlState=="28P01" || user=="postgres" && ex.SqlState=="28000") { }
        }
        var mapper=AutoMapperFactory.CreateMapper();
        var blocks=new BlockRepository(mapper);
        var shares=new ShareRepository(mapper);
        var balances=new BalanceRepository(mapper);
        var bus=new MessageBus();
        var config=new PoolConfig {Id="tcp-payout",Template=new BitcoinTemplate {Symbol="BTC"},
            PaymentProcessing=new PoolPaymentProcessingConfig {MinimumPayment=1}};
        using var services=new ContainerBuilder().Build();
        await using var lease=new PostgresPayoutManagerLease(runtime);
        if(!await lease.TryAcquireAsync(default)) throw new InvalidOperationException("Missing TCP fixture lease");
        var manager=new PayoutManager(services,runtime,blocks,shares,balances,
            new ClusterConfig {PaymentProcessing=new ClusterPaymentProcessingConfig()},bus,lease,new ProcessStatus());
        var handler=new WalletProbe(runtime,mapper,shares,blocks,balances,bus,config) {AfterSend=()=>Route(copy)};
        try
        {
            Route(copy);
            var dependencies=new ContainerBuilder();
            dependencies.RegisterInstance(shares).AsImplementedInterfaces();
            dependencies.RegisterInstance(blocks).AsImplementedInterfaces();
            using var scope=dependencies.Build();
            using var http=new ServiceCollection().AddHttpClient().AddMemoryCache().BuildServiceProvider();
            var time=new ProbeClock();
            var clock=new StandardClock();
            var beam=new Miningcore.Blockchain.Beam.BeamPool(scope,new(),runtime,new StatsRepository(mapper,clock),
                mapper,clock,bus,new(),new Miningcore.Nicehash.NicehashService(http.GetRequiredService<IHttpClientFactory>(),
                    http.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>())) {VarDiffTimeProvider=time};
            beam.Configure(new PoolConfig {Id="tcp-resume",Template=new BeamCoinTemplate()},new ClusterConfig());
            beam.ObserveIntake(false);
            time.Advance(31);
            if(!beam.ObserveIntake(false)) throw new InvalidOperationException("Beam outage did not pause work");
            foreach(var target in new[]{copy,original})
            {
                Route(target);
                for(var i=1;i<=3;i++)
                {
                    time.Advance(11);
                    if(await beam.IntakeAvailableAsync(default)!=(target==original && i==3))
                        throw new InvalidOperationException("Beam intake resumed against the wrong ledger or probe count");
                }
            }
            // Separate miner and wallet processes: the mining-only factory has no
            // local lease. A writable physical copy must not acknowledge either kind.
            var mining=new PgConnectionFactory(new NpgsqlConnectionStringBuilder {Host="127.0.0.1",Port=port,
                Database="postgres",Username="miningcore",Pooling=false,SslMode=SslMode.Disable}.ConnectionString);
            var splitConfig=new PoolConfig {Id="split-beam",Template=new BeamCoinTemplate()};
            Miningcore.Blockchain.Beam.BeamPool NewSplit() => new(scope,new(),mining,new StatsRepository(mapper,clock),
                mapper,clock,bus,new(),new Miningcore.Nicehash.NicehashService(http.GetRequiredService<IHttpClientFactory>(),
                    http.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>())) {VarDiffTimeProvider=time};
            var cold=NewSplit();
            cold.Configure(new PoolConfig {Id="cold-split-beam",Template=new BeamCoinTemplate()},new ClusterConfig());
            await cold.CheckStartupIntakeAsync(default);
            if(cold.ApprovedIntakeOrigin!=null) throw new InvalidOperationException("Original ledger did not refuse cold startup");
            Route(copy);
            for(var i=0;i<4;i++)
            {
                time.Advance(11);
                if(await cold.IntakeAvailableAsync(default) || cold.ApprovedIntakeOrigin!=null)
                    throw new InvalidOperationException("Unbound split miner adopted an unverified ledger");
            }
            Route(original);
            var split=NewSplit();
            split.Configure(splitConfig,new ClusterConfig());
            await split.CheckStartupIntakeAsync(default);
            var approved=split.ApprovedIntakeOrigin ?? throw new InvalidOperationException("Split intake did not pass startup");
            var work=Directory.CreateTempSubdirectory("split-beam-");
            try
            {
                var cluster=new ClusterConfig {Pools=[splitConfig],PaymentProcessing=new(),ShareRecoveryFile=Path.Combine(work.FullName,"shares.txt")};
                using var recorder=new ShareRecorder(mining,mapper,new(),shares,blocks,cluster,bus);
                await recorder.StartAsync(default);
                try
                {
                    Route(copy);
                    foreach(var candidate in new[]{false,true})
                    {
                        var s=new Miningcore.Blockchain.Share {PoolId=splitConfig.Id,Miner="finder",BlockHeight=9,IpAddress="",
                            Created=DateTime.UtcNow,Difficulty=1,NetworkDifficulty=2,BeamOriginReceipt=true,
                            BeamIntakeOrigin=approved,IsBlockCandidate=candidate};
                        try
                        {
                            if(candidate) await Miningcore.Blockchain.Beam.BeamDeferredCredit.PersistCurrentAsync(bus,s,
                                new string('0',Miningcore.Blockchain.Beam.BeamConstants.NonceSize),new string('a',Miningcore.Blockchain.Beam.BeamConstants.SolutionSize));
                            else { bus.SendMessage(s); await s.PersistenceAdmission.WaitAsync(TimeSpan.FromSeconds(10)); }
                            throw new InvalidOperationException("Split intake acknowledged the copy");
                        }
                        catch(Miningcore.Blockchain.Beam.BeamAdmissionRefusedException) { }
                    }
                }
                finally { Route(original); await recorder.StopAsync(default); }
            }
            finally { work.Delete(true); }
            Route(copy);
            try
            {
                await manager.PayoutPoolBalancesAsync(null,config,handler,default);
                throw new InvalidOperationException("Misrouted TCP balance accepted");
            }
            catch(PostgresConnectionException ex) when(ex.Category==PostgresConnectFailure.PayoutEndpointMismatch) { }
            if(handler.Calls!=0) throw new InvalidOperationException("Cross-ledger wallet invocation");
            Route(original);
            try
            {
                await manager.PayoutPoolBalancesAsync(null,config,handler,default);
                throw new InvalidOperationException("Misrouted TCP debit accepted");
            }
            catch(PayoutOutcomeUncertainException ex) when(ex.InnerException is PostgresConnectionException
                {Category:PostgresConnectFailure.PayoutEndpointMismatch}) { }
            if(handler.Calls!=1) throw new InvalidOperationException("Expected one simulated wallet send");
        }
        finally { Route(original); }
        return 0;
    }

    // Only the external transfer is simulated. Balance selection, wallet admission,
    // post-send persistence and batch completion use the production implementations.
    private sealed class WalletProbe : PayoutHandlerBase, IPayoutHandler
    {
        internal WalletProbe(IConnectionFactory factory, AutoMapper.IMapper mapper, ShareRepository shares,
            BlockRepository blocks, BalanceRepository balances, MessageBus bus, PoolConfig config)
            : base(factory,mapper,shares,blocks,balances,new PaymentRepository(mapper),new StandardClock(),bus)
        {
            poolConfig = config;
            logger = NLog.LogManager.GetCurrentClassLogger();
        }
        internal int Calls { get; private set; }
        internal Action AfterSend {get; init;}
        protected override string LogCategory => "SocketFixture";
        public async Task PayoutAsync(IMiningPool pool, Balance[] selected, CancellationToken ct)
        {
            Calls++;
            if(selected is not [{Address:"original-only", Amount:3}]) throw new InvalidOperationException("Wrong wallet selection");
            AfterSend?.Invoke();
            await PersistPaymentsAsync(selected,"socket-fixture-receipt");
        }
        public Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct) => throw new NotSupportedException();
        public Task<Block[]> ClassifyBlocksAsync(IMiningPool pool, Block[] blocks, CancellationToken ct) => throw new NotSupportedException();
        public double AdjustBlockEffort(double effort) => effort;
    }
}
