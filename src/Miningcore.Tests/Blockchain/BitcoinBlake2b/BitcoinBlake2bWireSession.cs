using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reactive;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Blockchain.BitcoinBlake2b;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Nicehash;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.BitcoinBlake2b;

// Real newline-delimited TCP requests drive the production pool dispatcher,
// authorization RPC, per-worker job issuance and share admission. Only the
// database/message-bus sink and background job source are supplied by tests.
internal sealed class BitcoinBlake2bWireSession : IAsyncDisposable
{
    private readonly TcpClient client;
    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private readonly CancellationTokenSource stop = new(TimeSpan.FromSeconds(60));
    private readonly Task dispatch;
    private readonly IWirePool pool;
    private readonly ILifetimeScope scope;
    private int requestId;
    private Exception dispatchError;

    internal StratumConnection Connection { get; }
    internal CancellationToken RequestCancellation { get; private set; }
    internal Exception DispatchError => dispatchError;
    internal void SendEof() => client.Client.Shutdown(SocketShutdown.Send);
    internal void ClosePublicationFailure(Exception error) => pool.ClosePublicationFailure(Connection, error);
    internal CanonicalPool Canonical => (CanonicalPool) pool;
    internal Miningcore.Banning.IBanManager EnableInvalidShareBanning() => pool.EnableInvalidShareBanning();
    internal int JobsCreated => pool.JobsCreated;
    internal Func<Task> BeforeMergedReadiness { set => ((MergedPool)pool).BeforeReadiness=value; }
    internal void SetLogger(NLog.ILogger value) => pool.SetLogger(value);
    internal Func<Miningcore.Mining.WorkerContextBase, Task<double?>> NicehashLookup
    {
        set
        {
            if(pool is TestPool test) test.NicehashLookup = value;
            else if(pool is CanonicalPool canonical) canonical.NicehashLookup = value;
            else if(pool is MergedPool merged) merged.NicehashLookup = value;
        }
    }
    internal void FailJobPipeline() => ((BitcoinBlake2bPool) pool)
        .HandleBlake2bPipelineFailure(new InvalidOperationException("test pipeline failure"));
    internal bool MiningFaulted => ((TestPool) pool).MiningFaulted;
    internal Task AssignOperationAsync(Func<Task> operation) => ((TestPool) pool).AssignOperation(Connection, operation);
    internal IDisposable SubscribeJobs(IObservable<object> jobs) => ((TestPool) pool).SubscribeJobNotifications(jobs);
    internal Action BeforeConfigure { set => ((TestPool) pool).BeforeConfigure = value; }
    internal Func<Task> AfterConfigure { set => ((TestPool) pool).AfterConfigure = value; }
    internal Action BeforeCreateJob { set => ((TestPool) pool).BeforeCreateJob = value; }
    internal Action AssignmentWaiting { set => ((TestPool) pool).AssignmentWaiting = value; }
    internal Action AssignmentAcquired { set => ((TestPool) pool).AssignmentAcquired = value; }
    internal Func<Task> BeforeAssignment { set => ((TestPool) pool).BeforeAssignment = value; }
    internal Func<Task> BeforeVarDiffPublication { set => ((TestPool) pool).BeforeVarDiffPublication = value; }
    internal Task SendRawAsync(string lines) => writer.WriteLineAsync(lines);

    internal async Task SendDisconnectingBatchAsync(string lines)
    {
        try
        {
            // Avoid StreamWriter's 1 KiB chunking: the server may abort after the
            // first line while the writer still has another chunk to flush.
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(lines + "\n"), stop.Token);
        }
        catch(IOException ex) when(ex.InnerException is SocketException)
        {
            // Early reset is valid only for these terminal batches. The caller
            // must still prove the exact admission diagnostic and unchanged work.
            await AssertDisconnectedAsync();
        }
    }

    internal async Task<IReadOnlyList<JObject>> ReadUntilDisconnectedAsync()
    {
        var messages = new List<JObject>();
        try
        {
            while(await reader.ReadLineAsync(stop.Token) is { } line)
                messages.Add(JObject.Parse(line));
        }
        catch(IOException ex) when(ex.InnerException is SocketException
            { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) { }
        await AssertDisconnectedAsync();
        return messages;
    }

    internal async Task AssertNoMoreMessagesAsync()
    {
        await AssertDisconnectedAsync();
        try
        {
            Assert.Null(await reader.ReadLineAsync(stop.Token));
        }
        catch(IOException ex) when(ex.InnerException is SocketException
            { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
        {
            // Abortive close may surface as EOF or TCP reset depending on the OS.
        }
    }

    internal BitcoinBlake2bWireSession(IComponentContext container, IMasterClock clock,
        PoolConfig config, BitcoinJobManager manager, IMessageBus bus,
        BitcoinBlake2bWireSession sharedPool = null, TimeProvider budgetTimeProvider = null, bool canonical = false,
        double difficulty = 1e-9, bool merged = false, VarDiffConfig varDiff = null,
        TimeProvider varDiffTimeProvider = null, ClusterConfig cluster = null)
    {
        var streams = container.Resolve<RecyclableMemoryStreamManager>();
        scope = ((ILifetimeScope) container).BeginLifetimeScope(builder =>
        {
            builder.RegisterInstance(Substitute.For<IBlockRepository>());
            builder.RegisterInstance(Substitute.For<IShareRepository>());
        });
        pool = sharedPool?.pool ?? (merged ? new MergedPool(scope, clock, bus, streams) :
            canonical ? new CanonicalPool(scope, clock, bus, streams) :
            new TestPool(scope, clock, bus, streams, budgetTimeProvider ?? TimeProvider.System));
        if(sharedPool == null)
        {
            try
            {
                pool.Configure(config, cluster ?? new ClusterConfig());
            }
            catch
            {
                scope.Dispose();
                stop.Dispose();
                throw;
            }
            pool.SetManager(manager);
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new StratumEndpoint((IPEndPoint) listener.LocalEndpoint,
            new PoolEndpoint { Difficulty = difficulty });
        config.Ports ??= new Dictionary<int, PoolEndpoint>();
        config.Ports[endpoint.IPEndPoint.Port] = new PoolEndpoint { Difficulty = difficulty, VarDiff = varDiff };
        if(varDiff != null)
            config.EnableInternalStratum = true;
        client = new TcpClient(AddressFamily.InterNetwork);
        client.Connect(endpoint.IPEndPoint);
        var socket = listener.AcceptSocket();
        Connection = new StratumConnection(new NLog.NullLogger(NLog.LogManager.LogFactory),
            streams, clock, Guid.NewGuid().ToString("N"), false);
        pool.Initialize(Connection, endpoint.IPEndPoint, varDiffTimeProvider ?? TimeProvider.System);
        pool.AddConnection(Connection);
        dispatch = Connection.DispatchAsync(socket, stop.Token, endpoint,
            (IPEndPoint) socket.RemoteEndPoint, null,
            (connection, request, ct) =>
            {
                RequestCancellation = ct;
                return pool.Dispatch(connection, request, ct);
            },
            _ => { }, (_, error) => dispatchError = error);
        reader = new StreamReader(client.GetStream(), Encoding.UTF8, false, 1024, true);
        writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), 1024, true)
            { AutoFlush = true, NewLine = "\n" };
    }

    internal async Task<JObject> RequestAsync(string method, params object[] parameters)
    {
        var id = ++requestId;
        await writer.WriteLineAsync(JsonConvert.SerializeObject(new { id, method, @params = parameters }));
        while(true)
        {
            var response = await ReadAsync();
            if(response["id"]?.Type == JTokenType.Integer && response["id"].Value<int>() == id)
                return response;
        }
    }

    internal async Task<JObject> ReadAsync()
    {
        var line = await reader.ReadLineAsync(stop.Token);
        if(string.IsNullOrEmpty(line))
        {
            // EOF can reach the reader before DispatchAsync records its terminal
            // classification. Preserve that evidence instead of reporting an
            // empty error for a normal startup-timeout completion.
            await dispatch.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Fail($"Stratum connection closed before a complete response: " +
                $"requestId={requestId}, completion={Connection.CompletionReason}, " +
                $"dispatchCompleted={dispatch.IsCompleted}, subscribed={Connection.Context.IsSubscribed}, " +
                $"harnessCancelled={stop.IsCancellationRequested}, requestCancelled={RequestCancellation.IsCancellationRequested}, " +
                $"disconnectRequested={Connection.IsDisconnectRequested}, responses={Connection.ResponseSequence}; {dispatchError}");
        }
        return JObject.Parse(line);
    }

    internal Task SendRequestAsync(string method, params object[] parameters) =>
        writer.WriteLineAsync(JsonConvert.SerializeObject(new { id = ++requestId, method, @params = parameters }));

    internal Task AnnounceJobAsync(object jobParams) => pool.Announce(jobParams);

    internal async Task<BitcoinJob> CheckNicehashPasswordHandshakeAsync(bool authorizeFirst, int provider,
        string miner, bool direct = false, bool hintInitiallyApplicable = true)
    {
        const int password = 4;
        var worker = Connection.ContextAs<BitcoinWorkerContext>();
        var lookups = 0;
        NicehashLookup = lookup =>
        {
            Assert.True(lookup.IsNicehash);
            lookups++;
            return Task.FromResult<double?>(provider);
        };
        async Task Authorize()
        {
            await SendRequestAsync("mining.authorize", miner, "d=4");
            Assert.True((await ReadAsync())["result"].Value<bool>());
        }
        async Task ReadDifficulty(int expected)
        {
            var frame = await ReadAsync();
            Assert.Equal("mining.set_difficulty", frame["method"].Value<string>());
            Assert.Equal((double) expected, frame["params"][0].Value<double>());
        }
        async Task<BitcoinJob> ReadJob()
        {
            var notify = await ReadAsync();
            Assert.Equal("mining.notify", notify["method"].Value<string>());
            var args = (JArray) notify["params"];
            var job = worker.GetJob(args[0].Value<string>());
            Assert.NotNull(job);
            Assert.True(JToken.DeepEquals(args, JArray.FromObject(job.GetJobParams(args[8].Value<bool>()))));
            return job;
        }

        if(authorizeFirst)
        {
            await Authorize();
            if(hintInitiallyApplicable)
                await ReadDifficulty(password);
            Assert.Empty(worker.validJobs);
        }
        await SendRequestAsync("mining.subscribe", "NiceHash/1.0");
        Assert.IsType<JArray>((await ReadAsync())["result"]);
        var final = Math.Max(password, provider);
        await ReadDifficulty(authorizeFirst ? final : provider);
        var issued = authorizeFirst || !direct ? await ReadJob() : null;
        if(!authorizeFirst)
        {
            await Authorize();
            if(password > provider)
                await ReadDifficulty(password);
            if(direct || password > provider)
                issued = await ReadJob();
        }

        // FIFO fence: the final notify must not be followed by extra work.
        await SendRequestAsync("mining.extranonce.subscribe");
        Assert.True((await ReadAsync())["result"].Value<bool>());
        Assert.Equal(1, lookups);
        Assert.True(worker.IsSubscribed && worker.IsAuthorized);
        Assert.Null(worker.VarDiff);
        Assert.Equal((double) final, worker.Difficulty);
        Assert.Equal((double) final, worker.AnnouncedDifficulty.Value);
        Assert.Same(issued, worker.LastAssignedJob);
        Assert.Equal(!authorizeFirst && !direct && password > provider ? 2 : 1, JobsCreated);
        return issued;
    }

    // Queue an actual fanout for the old event. Its per-worker source cannot
    // be selected until the new manager template is installed and the gate opens.
    internal async Task<BitcoinJob> CheckQueuedCleanFlagAsync(object oldNotice, Func<BitcoinJob> advance, bool clean)
    {
        var worker = Connection.ContextAs<BitcoinWorkerContext>();
        var timeout = TimeSpan.FromSeconds(10);
        Assert.True(await worker.AssignmentGate.WaitAsync(timeout));
        Task broadcast;
        BitcoinJob source;
        try
        {
            broadcast = AnnounceJobAsync(oldNotice);
            Assert.False(broadcast.IsCompleted);
            source = advance();
        }
        finally { worker.AssignmentGate.Release(); }
        await broadcast.WaitAsync(timeout);
        var frame = await ReadAsync();
        Assert.Equal("mining.notify", frame["method"].Value<string>());
        var args = (JArray) frame["params"];
        var issued = worker.GetJob(args[0].Value<string>());
        Assert.NotNull(issued);
        Assert.Same(source.BlockTemplate, issued.BlockTemplate);
        if(source is MergedMiningBitcoinJob merged)
            Assert.Same(merged.AuxiliaryBlockTemplate, Assert.IsType<MergedMiningBitcoinJob>(issued).AuxiliaryBlockTemplate);
        Assert.True(JToken.DeepEquals(args, JArray.FromObject(issued.GetJobParams(clean))));
        return source;
    }

    // Stop the real subscribe handler after its difficulty decision but before it
    // builds the job. The manager advances and completes fanout while auth is absent.
    internal async Task SubscribeAcrossSkippedFanoutAsync(Func<BitcoinJob> installNext)
    {
        var worker = Connection.ContextAs<BitcoinWorkerContext>();
        var timeout = TimeSpan.FromSeconds(10);
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.AfterApplyPendingDifficulty = () =>
        {
            decided.TrySetResult();
            resume.Task.WaitAsync(timeout).GetAwaiter().GetResult();
        };
        try
        {
            await SendRequestAsync("mining.subscribe", "snapshot-worker");
            await decided.Task.WaitAsync(timeout);
            // The ACK has been queued. Do not require the independent socket writer
            // to flush it while the synchronous request hook is deliberately parked.
            Assert.Equal(1, Connection.ResponseSequence);
            Assert.False(worker.IsAuthorized);
            Assert.True(worker.IsSubscribed);
            await AnnounceJobAsync(installNext().GetJobParams(true)).WaitAsync(timeout);
            Assert.Empty(worker.validJobs);
        }
        finally
        {
            worker.AfterApplyPendingDifficulty = null;
            resume.TrySetResult();
        }
        var ack = await ReadAsync();
        Assert.Equal(requestId, ack["id"].Value<int>());
        Assert.NotNull(ack["result"]);
    }

    internal Task RunIdleSweepAsync() => ((PoolBase) pool).RunIdleVarDiffPassAsync(stop.Token);
    internal async Task AuthorizeAsync(string miner = "test.worker")
    {
        await SendRequestAsync("mining.authorize", miner, "x");
        Assert.True((await ReadAsync())["result"].Value<bool>());
        // The success reply precedes the post-reply gate. This helper is for
        // callers expecting no new assignment and a fully authorized session.
        await SendRequestAsync("mining.extranonce.subscribe");
        Assert.True((await ReadAsync())["result"].Value<bool>());
    }
    internal object CreateJob() => pool.CreateJob(Connection);
    internal Task UpdateVarDiffAsync(double difficulty) => pool.UpdateVarDiff(Connection, difficulty);
    internal Task RetargetVarDiffAsync(bool idle, CancellationToken ct = default) => pool.RetargetVarDiff(Connection, idle, ct);
    // Reproduce a decoded request already owned by the receive loop when a
    // concurrent idle producer closes the session. Uses the production dispatcher.
    internal Task DispatchBufferedAsync(string method, params object[] parameters) => DispatchBufferedAsync(CancellationToken.None, method, parameters);

    internal Task DispatchBufferedAsync(CancellationToken ct, string method, params object[] parameters) => pool.Dispatch(Connection,
        new JsonRpcRequest { Id = 1000, Method = method, Params = JArray.FromObject(parameters) }, ct);

    internal async Task AssertDisconnectedAsync()
    {
        await dispatch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(Connection.IsAlive);
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        stop.Cancel();
        try { await dispatch.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch(OperationCanceledException) { }
        reader.Dispose();
        writer.Dispose();
        stop.Dispose();
        scope.Dispose();
    }

    internal sealed class TestPool : BitcoinBlake2bPool, IWirePool
    {
        protected override void ConfigureWorkerDifficultyContext(BitcoinWorkerContext context)
        {
            // Dispatcher-only fault tests supply a generic fake manager. Genuine
            // header/target cases use the production isolated manager and policy.
            if(manager is BitcoinBlake2bJobManager) base.ConfigureWorkerDifficultyContext(context);
            else context.ConfigureDifficultyPolicy(ShareMultiplier);
        }
        internal Func<Miningcore.Mining.WorkerContextBase, Task<double?>> NicehashLookup;
        internal Action BeforeConfigure;
        internal Func<Task> AfterConfigure;

        protected override Task<double?> GetNicehashStaticMinDiff(Miningcore.Mining.WorkerContextBase context,
            string coinName, string algorithm, CancellationToken ct) => NicehashLookup?.Invoke(context) ?? base.GetNicehashStaticMinDiff(context, coinName, algorithm, ct);
        internal Action BeforeCreateJob;
        internal Action AssignmentWaiting;
        internal Action AssignmentAcquired;
        internal Func<Task> BeforeAssignment;
        internal Func<Task> BeforeVarDiffPublication;

        internal override async ValueTask<WorkerAssignmentLease> EnterAssignmentAsync(StratumConnection connection, CancellationToken ct, bool skipIfBusy = false)
        {
            if(BeforeAssignment != null)
                await BeforeAssignment();
            var wait = base.EnterAssignmentAsync(connection, ct, skipIfBusy);
            if(!wait.IsCompleted)
                AssignmentWaiting?.Invoke();
            var gate = await wait;
            if(gate == null)
                return null;
            try
            {
                AssignmentAcquired?.Invoke();
                return gate;
            }
            catch
            {
                gate.Release();
                throw;
            }
        }

        protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double difficulty, CancellationToken ct)
        {
            if(BeforeVarDiffPublication != null)
                await BeforeVarDiffPublication();
            await base.OnVarDiffUpdateAsync(connection, difficulty, ct);
        }

        protected override async Task OnConfigureMiningAsync(StratumConnection connection,
            Timestamped<JsonRpcRequest> request, double? validatedMinimumDifficulty = null)
        {
            BeforeConfigure?.Invoke();
            await base.OnConfigureMiningAsync(connection, request, validatedMinimumDifficulty);
            if(AfterConfigure != null)
                await AfterConfigure();
        }
        internal TestPool(IComponentContext ctx, IMasterClock clock,
            IMessageBus bus, RecyclableMemoryStreamManager streams, TimeProvider budgetTimeProvider) :
            base(ctx, new JsonSerializerSettings(), Substitute.For<IConnectionFactory>(),
                Substitute.For<IStatsRepository>(), AutoMapperFactory.CreateMapper(), clock,
                bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(),
                    new Microsoft.Extensions.Caching.Memory.MemoryCache(
                        new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), budgetTimeProvider) { }

        private int jobsCreated;
        public int JobsCreated => Volatile.Read(ref jobsCreated);
        internal int ConnectionCount => connections.Count;
        public Miningcore.Banning.IBanManager EnableInvalidShareBanning()
        {
            clusterConfig.Banning = new ClusterBanningConfig { BanOnInvalidShares = true };
            return banManager = Substitute.For<Miningcore.Banning.IBanManager>();
        }
        public Task Reject(StratumConnection connection, StratumException error, CancellationToken ct) =>
            OnRequestErrorAsync(connection, new JsonRpcRequest { Id = 1 }, error, false, ct);
        public void SetLogger(NLog.ILogger value) => logger = value;
        protected override object CreateWorkerJob(StratumConnection connection, bool cleanJob, BitcoinJob source)
        {
            BeforeCreateJob?.Invoke();
            var result = base.CreateWorkerJob(connection, cleanJob, source);
            Interlocked.Increment(ref jobsCreated);
            return result;
        }

        public void SetManager(BitcoinJobManager value) => manager = value;
        public void ClosePublicationFailure(StratumConnection connection, Exception error) =>
            CloseRequestPublicationFailure(connection, error);
        public void AddConnection(StratumConnection value) => RegisterConnection(value);
        public void Initialize(StratumConnection connection, IPEndPoint endpoint, TimeProvider timeProvider)
        {
            VarDiffTimeProvider = timeProvider;
            OnConnect(connection, endpoint);
        }
        public Task Dispatch(StratumConnection connection, JsonRpcRequest request,
            CancellationToken ct) => OnRequestAsync(connection, request, ct);
        // Explicit assignment injection for publication-only tests. Actual
        // retarget tests use RetargetVarDiff and the production calculation gate.
        public async Task UpdateVarDiff(StratumConnection connection, double difficulty)
        {
            var gate = await EnterAssignmentAsync(connection, CancellationToken.None);
            try { gate.Activate(); await OnVarDiffUpdateAsync(connection, difficulty, CancellationToken.None); }
            finally { gate.Release(); }
        }
        public Task RetargetVarDiff(StratumConnection connection, bool idle, CancellationToken ct) =>
            UpdateVarDiffAsync(connection, idle, ct);
        public Task Announce(object jobParams) => OnNewJobAsync(jobParams);
        internal Task AssignOperation(StratumConnection connection, Func<Task> operation) => RunAssignmentAsync(connection, operation);
        public object CreateJob(StratumConnection connection) => CreateWorkerJob(connection, false);
    }
    // Same TCP harness, canonical production dispatcher; jobs/RPC supplied by the fixture.
    internal sealed class CanonicalPool : BitcoinPool, IWirePool
    {
        internal Func<Miningcore.Mining.WorkerContextBase, Task<double?>> NicehashLookup;
        protected override Task<double?> GetNicehashStaticMinDiff(Miningcore.Mining.WorkerContextBase context,
            string coinName, string algorithm, CancellationToken ct) => NicehashLookup?.Invoke(context) ?? base.GetNicehashStaticMinDiff(context, coinName, algorithm, ct);
        internal Func<Task> BeforeSubscribe;
        internal Func<Task> AfterConfigure;
        internal Func<Task> BeforeStaticDifficulty;
        internal Func<Task> BeforeVarDiffPublication;
        internal Action AssignmentWaiting;
        internal Action BeforeCreateJob;
        internal DateTime? LastPoolBlockTime => poolStats.LastPoolBlockTime;
        public Miningcore.Banning.IBanManager EnableInvalidShareBanning()
        {
            clusterConfig.Banning = new ClusterBanningConfig { BanOnInvalidShares = true };
            return banManager = Substitute.For<Miningcore.Banning.IBanManager>();
        }
        public Task Reject(StratumConnection connection, StratumException error, CancellationToken ct) =>
            OnRequestErrorAsync(connection, new JsonRpcRequest { Id = 1 }, error, false, ct);

        internal CanonicalPool(IComponentContext ctx, IMasterClock clock,
            IMessageBus bus, RecyclableMemoryStreamManager streams) :
            base(ctx, new JsonSerializerSettings(), Substitute.For<IConnectionFactory>(),
                Substitute.For<IStatsRepository>(), AutoMapperFactory.CreateMapper(), clock,
                bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(),
                    new Microsoft.Extensions.Caching.Memory.MemoryCache(
                        new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()))) { }

        public int JobsCreated { get; private set; }
        public void SetLogger(NLog.ILogger value) => logger = value;
        protected override object CreateWorkerJob(StratumConnection connection, bool cleanJob, BitcoinJob source)
        {
            BeforeCreateJob?.Invoke();
            var result = base.CreateWorkerJob(connection, cleanJob, source);
            JobsCreated++;
            return result;
        }
        public void SetManager(BitcoinJobManager value) => manager = value;
        public void ClosePublicationFailure(StratumConnection connection, Exception error) =>
            CloseRequestPublicationFailure(connection, error);
        public void AddConnection(StratumConnection value) => RegisterConnection(value);
        public void Initialize(StratumConnection connection, IPEndPoint endpoint, TimeProvider timeProvider)
        {
            VarDiffTimeProvider = timeProvider;
            OnConnect(connection, endpoint);
        }
        public Task Dispatch(StratumConnection connection, JsonRpcRequest request,
            CancellationToken ct) => OnRequestAsync(connection, request, ct);
        protected override async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> request, CancellationToken ct)
        {
            if(BeforeSubscribe != null)
                await BeforeSubscribe();
            await base.OnSubscribeAsync(connection, request, ct);
        }
        protected override async Task OnConfigureMiningAsync(StratumConnection connection,
            Timestamped<JsonRpcRequest> request, double? validatedMinimumDifficulty = null)
        {
            await base.OnConfigureMiningAsync(connection, request, validatedMinimumDifficulty);
            if(AfterConfigure != null)
                await AfterConfigure();
        }
        protected override async Task ApplyStaticDifficultyAsync(StratumConnection connection, double? difficulty,
            CancellationToken ct, bool deferJob)
        {
            if(BeforeStaticDifficulty != null)
                await BeforeStaticDifficulty();
            await base.ApplyStaticDifficultyAsync(connection, difficulty, ct, deferJob);
        }
        public Task UpdateVarDiff(StratumConnection connection, double difficulty) =>
            OnVarDiffUpdateAsync(connection, difficulty, CancellationToken.None);
        public Task RetargetVarDiff(StratumConnection connection, bool idle, CancellationToken ct) =>
            UpdateVarDiffAsync(connection, idle, ct);
        internal override async ValueTask<WorkerAssignmentLease> EnterAssignmentAsync(StratumConnection connection, CancellationToken ct, bool skipIfBusy = false)
        {
            var wait = base.EnterAssignmentAsync(connection, ct, skipIfBusy);
            if(!wait.IsCompleted)
                AssignmentWaiting?.Invoke();
            return await wait;
        }
        protected override async Task OnVarDiffUpdateAsync(StratumConnection connection, double difficulty, CancellationToken ct)
        {
            if(BeforeVarDiffPublication != null)
                await BeforeVarDiffPublication();
            await base.OnVarDiffUpdateAsync(connection, difficulty, ct);
        }
        public Task Announce(object jobParams) => OnNewJobAsync(jobParams);
        public object CreateJob(StratumConnection connection) => CreateWorkerJob(connection, false);
    }

    // Exercise the production merged-mining subclass, including its inherited
    // dispatcher and actual worker context, without starting auxiliary daemons.
    internal sealed class MergedPool : MergedMiningBitcoinPool, IWirePool
    {
        internal Func<Task> BeforeReadiness;
        protected override async ValueTask<bool> CanIssueWorkAsync(CancellationToken ct)
        {
            if(BeforeReadiness!=null) await BeforeReadiness();
            return await base.CanIssueWorkAsync(ct);
        }
        internal MergedMiningBitcoinWorkerContext OnlyWorker =>
            connections.Values.Single().ContextAs<MergedMiningBitcoinWorkerContext>();
        internal Func<WorkerContextBase, Task<double?>> NicehashLookup;
        protected override Task<double?> GetNicehashStaticMinDiff(WorkerContextBase context,
            string coinName, string algorithm, CancellationToken ct) =>
            NicehashLookup?.Invoke(context) ?? base.GetNicehashStaticMinDiff(context, coinName, algorithm, ct);
        internal MergedPool(IComponentContext ctx, IMasterClock clock,
            IMessageBus bus, RecyclableMemoryStreamManager streams) :
            base(ctx, new JsonSerializerSettings(), Substitute.For<IConnectionFactory>(),
                Substitute.For<IStatsRepository>(), AutoMapperFactory.CreateMapper(), clock,
                bus, streams, new NicehashService(Substitute.For<IHttpClientFactory>(),
                    new Microsoft.Extensions.Caching.Memory.MemoryCache(
                        new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()))) { }

        public int JobsCreated { get; private set; }
        protected override object CreateWorkerJob(StratumConnection connection, bool cleanJob, BitcoinJob source)
        {
            var result = base.CreateWorkerJob(connection, cleanJob, source);
            JobsCreated++;
            return result;
        }
        public void SetLogger(NLog.ILogger value) => logger = value;
        public void SetManager(BitcoinJobManager value) => manager = value;
        public void AddConnection(StratumConnection value) => RegisterConnection(value);
        public void Initialize(StratumConnection connection, IPEndPoint endpoint, TimeProvider timeProvider)
        {
            VarDiffTimeProvider = timeProvider;
            OnConnect(connection, endpoint);
        }
        public Task Dispatch(StratumConnection connection, JsonRpcRequest request, CancellationToken ct) =>
            OnRequestAsync(connection, request, ct);
        public Task UpdateVarDiff(StratumConnection connection, double difficulty) =>
            OnVarDiffUpdateAsync(connection, difficulty, CancellationToken.None);
        public Task RetargetVarDiff(StratumConnection connection, bool idle, CancellationToken ct) =>
            UpdateVarDiffAsync(connection, idle, ct);
        public Task Announce(object jobParams) => OnNewJobAsync(jobParams);
        public object CreateJob(StratumConnection connection) => CreateWorkerJob(connection, false);
        public void ClosePublicationFailure(StratumConnection connection, Exception error) =>
            CloseRequestPublicationFailure(connection, error);
        public Miningcore.Banning.IBanManager EnableInvalidShareBanning()
        {
            clusterConfig.Banning = new ClusterBanningConfig { BanOnInvalidShares = true };
            return banManager = Substitute.For<Miningcore.Banning.IBanManager>();
        }
        public Task Reject(StratumConnection connection, StratumException error, CancellationToken ct) =>
            OnRequestErrorAsync(connection, new JsonRpcRequest { Id = 1 }, error, false, ct);
    }

    internal interface IWirePool
    {
        int JobsCreated { get; }
        void Configure(PoolConfig config, ClusterConfig cluster);
        void SetLogger(NLog.ILogger logger);
        void SetManager(BitcoinJobManager manager);
        void AddConnection(StratumConnection connection);
        void Initialize(StratumConnection connection, IPEndPoint endpoint, TimeProvider timeProvider);
        Task Dispatch(StratumConnection connection, JsonRpcRequest request, CancellationToken ct);
        Task UpdateVarDiff(StratumConnection connection, double difficulty);
        Task RetargetVarDiff(StratumConnection connection, bool idle, CancellationToken ct);
        Task Announce(object jobParams);
        object CreateJob(StratumConnection connection);
        void ClosePublicationFailure(StratumConnection connection, Exception error);
        Miningcore.Banning.IBanManager EnableInvalidShareBanning();
        Task Reject(StratumConnection connection, StratumException error, CancellationToken ct);
    }

}
