using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reactive;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Autofac;
using Microsoft.IO;
using Microsoft.Win32.SafeHandles;
using Miningcore.Blockchain;
using Miningcore.Banning;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using NLog;
using Prometheus;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Stratum;

public abstract class StratumServer
{
    private protected virtual StratumInputPolicy InputPolicy => StratumInputPolicy.Standard;
    private static readonly Counter automaticBans = Metrics.CreateCounter(
        "miningcore_stratum_automatic_bans_total", "Automatic Stratum ban decisions",
        new CounterConfiguration { LabelNames = new[] { "pool", "outcome", "reason" } });
    protected StratumServer(
        IComponentContext ctx,
        IMessageBus messageBus,
        RecyclableMemoryStreamManager rmsm,
        IMasterClock clock)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(messageBus);
        Contract.RequiresNonNull(rmsm);
        Contract.RequiresNonNull(clock);

        this.ctx = ctx;
        this.messageBus = messageBus;
        this.rmsm = rmsm;
        this.clock = clock;
    }

    static StratumServer()
    {
        if(RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            ignoredSocketErrors = new HashSet<int>
            {
                (int) SocketError.ConnectionReset,
                (int) SocketError.ConnectionAborted,
                (int) SocketError.OperationAborted
            };
        }

        else if(RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            // see: http://www.virtsync.com/c-error-codes-include-errno
            ignoredSocketErrors = new HashSet<int>
            {
                104, // ECONNRESET
                125, // ECANCELED
                103, // ECONNABORTED
                110, // ETIMEDOUT
                32,  // EPIPE
            };
        }
    }

    protected readonly ConcurrentDictionary<string, StratumConnection> connections = new();
    private readonly ConcurrentDictionary<string, Task> connectionTasks = new();
    internal TimeProvider AdmissionTimeProvider { get; set; } = TimeProvider.System;
    internal StratumConnectionAdmission ConnectionAdmission { get; private set; }
    private TimeSpan startupTimeout = TimeSpan.FromSeconds(10);
    private readonly object runGate = new();
    private HashSet<StratumListenerReservation> ownedListeners;
    // Lets lifecycle tests distinguish connection unregistration from completion of the
    // socket-owning dispatch task without widening the production subclass surface.
    internal int TrackedConnectionTaskCount => connectionTasks.Count;
    protected static readonly ConcurrentDictionary<string, X509Certificate2> certs = new();
    protected static readonly HashSet<int> ignoredSocketErrors;

    protected static readonly MethodBase streamWriterCtor = typeof(StreamWriter).GetConstructor(
        new[] { typeof(Stream), typeof(Encoding), typeof(int), typeof(bool) });

    protected readonly IComponentContext ctx;
    protected readonly IMessageBus messageBus;
    private readonly RecyclableMemoryStreamManager rmsm;
    protected readonly IMasterClock clock;
    protected ClusterConfig clusterConfig;
    protected PoolConfig poolConfig;
    protected IBanManager banManager;
    protected ILogger logger;
    internal TimeSpan ConnectionDrainTimeout { get; set; } =
        TimeSpan.FromSeconds(5);

    // Takes ownership of incoming reservations, including fresh ones on a rejected
    // second call. Reservations already owned by the first run remain with that run.
    internal async Task RunAsync(CancellationToken ct,
        params StratumListenerReservation[] listeners)
    {
        Contract.RequiresNonNull(listeners);

        var cleanupListeners = listeners.ToArray();
        var ownsRun = false;
        try
        {
            lock(runGate)
            {
                if(ownedListeners == null)
                {
                    ownedListeners = new HashSet<StratumListenerReservation>(cleanupListeners,
                        ReferenceEqualityComparer.Instance);
                    ownsRun = true;
                }
                else
                    cleanupListeners = cleanupListeners.Where(x => !ownedListeners.Contains(x)).ToArray();
            }
            if(!ownsRun)
                throw new InvalidOperationException("A Stratum server instance can only run once; restart with a new instance to change admission policy");

            // Accept, cancellation, and final cleanup all use our copied reservation array.
            var proxyPolicy = StratumClusterProxyPolicy.For(clusterConfig);
            var ports = cleanupListeners.Select(listener => (Listener: listener,
                Proxy: proxyPolicy.ForListener(listener.Endpoint.PoolEndpoint))).ToArray();
            var admissionConfig = (poolConfig.ConnectionAdmission ?? new StratumAdmissionConfig()).Snapshot();
            startupTimeout = TimeSpan.FromSeconds(admissionConfig.StartupTimeoutSeconds);
            ConnectionAdmission = new StratumConnectionAdmission(admissionConfig,
                AdmissionTimeProvider, poolConfig.Id, logger);
            using var expiryTimer = AdmissionTimeProvider.CreateTimer(_ => ConnectionAdmission.SweepIdle(),
                null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

            if(cleanupListeners.Any(listener => !listener.IsActivated))
                throw new InvalidOperationException(
                    "Stratum listeners must be activated before the pool is announced online");

            logger.Info(() => $"Stratum ports {string.Join(", ", cleanupListeners.Select(x => $"{x.Endpoint.IPEndPoint.Address}:{x.Endpoint.IPEndPoint.Port}").ToArray())} online");

            using var registration = ct.Register(() =>
            {
                foreach(var listener in cleanupListeners)
                    listener.Dispose();
            });

            await Task.WhenAll(ports.Select(x =>
                Listen(x.Listener.Socket, x.Listener.Endpoint, x.Proxy, ct)));
        }

        finally
        {
            foreach(var listener in cleanupListeners)
                listener.Dispose();

            if(ownsRun)
            {
                ConnectionAdmission?.Stop();
                await DrainConnectionsAsync();
            }
        }
    }

    internal static Socket CreateListenSocket(IPEndPoint endpoint)
    {
        Contract.RequiresNonNull(endpoint);

        var server = new Socket(endpoint.AddressFamily, SocketType.Stream,
            ProtocolType.Tcp);

        if(endpoint.Address.Equals(IPAddress.IPv6Any))
            server.DualMode = true;

        return server;
    }

    internal static Socket CreateBoundSocket(IPEndPoint endpoint)
    {
        var server = CreateListenSocket(endpoint);

        try
        {
            // .NET enables SO_REUSEADDR for TCP listeners by default. A retained Bind is
            // meaningful only when a second socket cannot bind the same endpoint while this
            // pool initializes, so disable address reuse before claiming the endpoint.
            server.SetSocketOption(SocketOptionLevel.Socket,
                SocketOptionName.ReuseAddress, false);

            if(OperatingSystem.IsWindows())
            {
                server.ExclusiveAddressUse = true;
                server.Bind(endpoint);
                return server;
            }

            return BindUnixSocketWithoutRuntimeAddressReuse(server, endpoint);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    internal static string ProbeNativeBindLibraryCandidates() =>
        NativeMethods.ProbeBindLibraryCandidates();

    internal static string[] GetLinuxNativeBindLibraryCandidates(
        Architecture architecture) =>
        NativeMethods.GetLinuxNativeLibraryCandidates(architecture);

    private static Socket BindUnixSocketWithoutRuntimeAddressReuse(Socket server,
        IPEndPoint endpoint)
    {
        // IPEndPoint.Serialize emits the current platform's native sockaddr layout and address
        // family values. It is therefore safe to pass this buffer directly to libc bind rather
        // than translating managed AddressFamily enum values by hand.
        var socketAddress = endpoint.Serialize();
        var addressBytes = socketAddress.Buffer.Span[..socketAddress.Size]
            .ToArray();
        var handle = server.SafeHandle;

        // Socket.Bind routes through the .NET Unix PAL, which enables SO_REUSEADDR for TCP
        // before the native bind. That permits two bound-but-not-listening sockets to claim the
        // same endpoint. Call the native bind directly, then reconstruct the managed wrapper so
        // IsBound, LocalEndPoint and accepted-socket endpoint state are populated from the handle.
        if(NativeMethods.Bind(handle, addressBytes,
               (uint) addressBytes.Length) != 0)
        {
            // Keep this throw immediately adjacent to Bind. SocketException() reads the
            // thread-local errno captured by the most recent SetLastError native call; any
            // intervening P/Invoke, including one reached through logging, can overwrite it and
            // silently disable AddressAlreadyInUse retry classification. The integer constructor
            // expects a managed socket error value rather than a native errno.
            throw new SocketException();
        }

        // Socket(SafeSocketHandle) retains the supplied handle; it does not remove ownership
        // from the original Socket. Give the descriptor a new owning handle and invalidate the
        // temporary owner before it can be finalized, so exactly one managed object owns the fd.
        var transferredHandle = new SafeSocketHandle(
            handle.DangerousGetHandle(), true);
        handle.SetHandleAsInvalid();
        GC.KeepAlive(server);

        try
        {
            return new Socket(transferredHandle);
        }
        catch
        {
            transferredHandle.Dispose();
            throw;
        }
    }

    private static class NativeMethods
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl,
            SetLastError = true)]
        private delegate int BindDelegate(IntPtr socket,
            byte[] socketAddress, uint socketAddressLength);

        private static readonly Lazy<BindDelegate> bind = new(LoadBind,
            LazyThreadSafetyMode.ExecutionAndPublication);

        internal static int Bind(SafeSocketHandle socket,
            byte[] socketAddress, uint socketAddressLength)
        {
            var addedRef = false;

            try
            {
                socket.DangerousAddRef(ref addedRef);
                return bind.Value(socket.DangerousGetHandle(), socketAddress,
                    socketAddressLength);
            }
            finally
            {
                if(addedRef)
                    socket.DangerousRelease();
            }
        }

        private static BindDelegate LoadBind()
        {
            // dlsym on the main-program handle searches the process-global symbol scope on
            // supported Unix loaders. Prefer it so exclusivity does not depend on a glibc or
            // musl soname; retain explicit candidates for runtimes with narrower lookup rules.
            var mainProgram = NativeLibrary.GetMainProgramHandle();
            if(NativeLibrary.TryGetExport(mainProgram, "bind",
                   out var processBindAddress))
            {
                return Marshal.GetDelegateForFunctionPointer<BindDelegate>(
                    processBindAddress);
            }

            var candidates = GetNativeLibraryCandidates();

            foreach(var candidate in candidates)
            {
                if(!NativeLibrary.TryLoad(candidate, out var library))
                    continue;

                if(NativeLibrary.TryGetExport(library, "bind",
                       out var bindAddress))
                {
                    // Do not call NativeLibrary.Free for the successful handle. The delegate
                    // points into that library, so its native load reference must remain held
                    // for the process lifetime.
                    return Marshal.GetDelegateForFunctionPointer<BindDelegate>(
                        bindAddress);
                }

                NativeLibrary.Free(library);
            }

            throw new DllNotFoundException(
                $"Unable to load the native bind function required for exclusive Stratum listeners. Tried the process-global symbol scope and: {string.Join(", ", candidates)}");
        }

        internal static string ProbeBindLibraryCandidates()
        {
            var candidates = GetNativeLibraryCandidates();

            foreach(var candidate in candidates)
            {
                if(!NativeLibrary.TryLoad(candidate, out var library))
                    continue;

                try
                {
                    if(NativeLibrary.TryGetExport(library, "bind", out _))
                        return candidate;
                }
                finally
                {
                    NativeLibrary.Free(library);
                }
            }

            throw new DllNotFoundException(
                $"Unable to resolve the native bind fallback from: {string.Join(", ", candidates)}");
        }

        private static string[] GetNativeLibraryCandidates()
        {
            if(OperatingSystem.IsMacOS())
                return new[] { "libSystem.B.dylib" };

            if(OperatingSystem.IsFreeBSD())
                return new[] { "libc.so.7", "libc.so" };

            if(!OperatingSystem.IsLinux())
            {
                throw new PlatformNotSupportedException(
                    "Exclusive native Stratum binding is supported only on Windows, Linux, macOS and FreeBSD");
            }

            return GetLinuxNativeLibraryCandidates(
                RuntimeInformation.ProcessArchitecture);
        }

        internal static string[] GetLinuxNativeLibraryCandidates(
            Architecture architecture)
        {
            var muslArchitectures = architecture switch
            {
                Architecture.X64 => new[] { "x86_64" },
                Architecture.X86 => new[] { "x86", "i386" },
                Architecture.Arm => new[] { "armhf", "armv7" },
                Architecture.Arm64 => new[] { "aarch64" },
                Architecture.S390x => new[] { "s390x" },
                Architecture.Ppc64le => new[] { "powerpc64le", "ppc64le" },
                Architecture.RiscV64 => new[] { "riscv64" },
                _ => new[] { architecture.ToString().ToLowerInvariant() },
            };

            // glibc and musl expose different sonames. Resolve explicitly instead of relying on
            // DllImport("libc"), which is not portable to Alpine/musl downstream images.
            return new[] { "libc.so.6" }
                .Concat(muslArchitectures.SelectMany(name => new[]
                {
                    $"libc.musl-{name}.so.1",
                    $"/lib/libc.musl-{name}.so.1",
                    $"ld-musl-{name}.so.1",
                    $"/lib/ld-musl-{name}.so.1",
                }))
                .ToArray();
        }
    }

    internal async Task Listen(Socket server, StratumEndpoint port, StratumProxyPolicy proxyPolicy, CancellationToken ct)
    {
        var cert = GetTlsCert(port);

        while(!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await server.AcceptAsync(ct);

                AcceptConnection(socket, port, cert, proxyPolicy, ct);
            }

            catch(OperationCanceledException)
            {
                // ignored
                break;
            }

            catch(ObjectDisposedException)
            {
                // ignored
                break;
            }

            catch(Exception ex)
            {
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ListenError,
                    failure: ex, port: port.IPEndPoint.Port);
            }
        }
    }

    private void AcceptConnection(Socket socket, StratumEndpoint port, X509Certificate2 cert,
        StratumProxyPolicy proxyPolicy, CancellationToken ct)
    {
        StratumConnection connection = null;
        StratumConnectionAdmission.Lease admission = null;
        var registered = false;
        var dispatched = false;

        Guard(() =>
        {
            var failStop = ctx.ResolveOptional<IMiningFailStopCoordinator>();

            if(failStop?.IsFailStopRequested == true || !IsConnectionAdmissionOpen)
            {
                StratumSocketCleanup.CloseAbortively(socket);
                return;
            }

            var remoteEndpoint = (IPEndPoint) socket.RemoteEndPoint;

            if(remoteEndpoint == null)
            {
                StratumSocketCleanup.CloseAbortively(socket);
                return;
            }

            remoteEndpoint = new IPEndPoint(StratumConnectionAdmission.Normalize(remoteEndpoint.Address), remoteEndpoint.Port);

            // dispose of banned clients as early as possible
            if(DisconnectIfBanned(socket, remoteEndpoint))
                return;

            var proxy = proxyPolicy.IsTrustedPeer(remoteEndpoint.Address);
            if(!ConnectionAdmission.TryAcquire(remoteEndpoint.Address, proxy, out admission))
            {
                StratumSocketCleanup.CloseAbortively(socket);
                return;
            }

            // init connection
            connection = new StratumConnection(logger, rmsm, clock,
                CreateConnectionId(),
                clusterConfig.Logging?.GPDRCompliant == true, failStop?.Token ?? default, InputPolicy)
            {
                StartupTimeout = startupTimeout,
                RecordPeerDrainTimeout = ConnectionAdmission.RecordPeerDrainTimeout,
                ProxyPolicy = proxyPolicy,
                IsBanned = address => FindBannedAddress(address, remoteEndpoint.Address) != null,
            };
            if(proxy)
                connection.AdmitProxyIdentity = admission.TrySetIdentity;

            logger.Info(() => $"[{connection.ConnectionId}] Accepting connection from {remoteEndpoint.Address.CensorOrReturn(clusterConfig.Logging?.GPDRCompliant == true)}:{remoteEndpoint.Port} ...");

            RegisterConnection(connection);
            registered = true;
            // Lifecycle visibility precedes OnConnect so pool shutdown can find this socket.
            // Worker sweeps separately require a published, authorized context.
            OnConnect(connection, port.IPEndPoint);

            var dispatch = connection.DispatchAsync(socket, ct, port,
                remoteEndpoint, cert, OnRequestAsync, OnConnectionComplete,
                OnConnectionError);
            dispatched = true;

            if(!connectionTasks.TryAdd(connection.ConnectionId, dispatch))
            {
                // A previous dispatch with the same generated id may be between connection
                // unregistration and observer cleanup. The new dispatch owns its socket now;
                // terminate and observe it without removing the previous task's dictionary entry.
                connection.Disconnect();
                _ = ObserveUntrackedConnectionTaskAsync(
                    connection.ConnectionId, dispatch, admission);
                throw new InvalidOperationException(
                    $"Connection task {connection.ConnectionId} is already tracked");
            }

            _ = ObserveConnectionTaskAsync(connection.ConnectionId, dispatch, admission);
        }, ex =>
        {
            if(!dispatched)
            {
                StratumSocketCleanup.CloseAbortively(socket);
                admission?.Dispose();

                if(registered)
                    RollbackConnectionRegistration(connection);
            }

            if(ex is StratumAdmissionClosedException)
                logger.Debug("Connection refused because local pool admission is closed");
            else
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.AcceptError,
                    connection?.ConnectionId, ex, port: port.IPEndPoint.Port);
        });
    }

    private async Task ObserveUntrackedConnectionTaskAsync(string connectionId,
        Task dispatch, StratumConnectionAdmission.Lease admission)
    {
        try
        {
            await dispatch;
        }
        catch(Exception ex)
        {
            StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.UntrackedCompletion, connectionId, ex);
        }
        finally { admission.Dispose(); }
    }

    private async Task ObserveConnectionTaskAsync(string connectionId,
        Task dispatch, StratumConnectionAdmission.Lease admission)
    {
        try
        {
            await dispatch;
        }
        catch(Exception ex)
        {
            // Dispatch reports connection errors through OnConnectionError. This observer exists
            // to keep the task rooted and guarantee removal even if a callback itself fails.
            StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.Completion, connectionId, ex);
        }
        finally
        {
            try
            {
                await BeforeConnectionTaskRemovalAsync(connectionId);
            }
            catch(Exception ex)
            {
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.TaskRemoval, connectionId, ex);
            }

            connectionTasks.TryRemove(connectionId, out _);
            // Includes request-handler drain and task-observer cleanup. A peer disconnect
            // cannot free capacity while an already-owned accounting operation is running.
            admission.Dispose();
        }
    }

    private async Task DrainConnectionsAsync()
    {
        using var timeout = new CancellationTokenSource(ConnectionDrainTimeout);

        try
        {
            while(connectionTasks.Count > 0)
            {
                var pending = connectionTasks.Values.ToArray();

                if(pending.Length == 0)
                    continue;

                try
                {
                    await Task.WhenAll(pending).WaitAsync(timeout.Token);
                }
                catch(Exception ex) when(ex is not OperationCanceledException ||
                    !timeout.IsCancellationRequested)
                {
                    // Connection dispatch already reports its own failure. Continue draining
                    // the remaining tasks rather than allowing one fault to consume shutdown.
                    StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.Drain, failure: ex);
                }
            }
        }
        catch(OperationCanceledException) when(timeout.IsCancellationRequested)
        {
            var pending = connectionTasks.Count;
            OnConnectionDrainTimeout(pending);

            foreach(var connection in connections.Values)
            {
                try
                {
                    // The bounded graceful drain is exhausted. Abort remaining sockets so the
                    // process can exit and an exclusive listener can be reacquired safely.
                    connection.Disconnect();
                }
                catch(Exception ex) when(ex is IOException or
                    ObjectDisposedException)
                {
                    // A racing dispatch completion may already own disposal.
                }
            }
        }
    }

    protected void RegisterConnection(StratumConnection connection)
    {
        if(!connections.TryAdd(connection.ConnectionId, connection))
        {
            throw new InvalidOperationException(
                $"Connection id {connection.ConnectionId} is already registered");
        }

        try
        {
            PublishTelemetry(TelemetryCategory.Connections, TimeSpan.Zero, true, connections.Count);
        }
        catch
        {
            // AcceptConnection has not taken ownership of this registration until we return.
            RollbackConnectionRegistration(connection);
            throw;
        }
    }

    private void RollbackConnectionRegistration(StratumConnection connection)
    {
        if(!connections.TryRemove(new KeyValuePair<string, StratumConnection>(connection.ConnectionId, connection)))
            return;

        // A subscriber may have seen the increment before another subscriber threw.
        // Correct the gauge, but keep the original registration or setup error authoritative.
        try
        {
            PublishTelemetry(TelemetryCategory.Connections, TimeSpan.Zero, true, connections.Count);
        }
        catch(Exception)
        {
            Guard(() => logger.Warn("Failed to publish the Stratum connection count during registration rollback"));
        }
    }

    // Default behavior stays process-wide. A pool may override only when it has
    // independently closed local admission and retains ownership of its operations.
    protected virtual void OnConnectionDrainTimeout(int pending)
    {
        ctx.ResolveOptional<IMiningFailStopCoordinator>()?.BeginFailStop(ProcessExitCodes.GeneralFailure);
        logger.Fatal(
            "Timed out after {0} while draining {1} Stratum connection task(s). " +
            "Mining admission is closed and shutdown will continue so Share Recorder retains its recovery window.",
            ConnectionDrainTimeout, pending);
    }

    protected void UnregisterConnection(StratumConnection connection)
    {
        if(!connections.TryRemove(connection.ConnectionId, out _))
        {
            throw new InvalidOperationException(
                $"Connection id {connection.ConnectionId} is not registered");
        }

        PublishTelemetry(TelemetryCategory.Connections, TimeSpan.Zero, true, connections.Count);
    }

    protected virtual string CreateConnectionId() =>
        CorrelationIdGenerator.GetNextId();

    // Test subclasses can widen the real completion window where connection removal precedes
    // removal of its socket-owning dispatch task. Production subclasses use the completed task.
    protected virtual Task BeforeConnectionTaskRemovalAsync(
        string connectionId) => Task.CompletedTask;

    protected virtual bool IsConnectionAdmissionOpen => true;

    protected abstract void OnConnect(StratumConnection connection, IPEndPoint portItem1);

    protected async Task OnRequestAsync(StratumConnection connection, JsonRpcRequest request, CancellationToken ct)
    {
        var failStop = ctx.ResolveOptional<IMiningFailStopCoordinator>();

        if(failStop?.IsFailStopRequested == true)
            throw new OperationCanceledException(
                "Stratum request rejected by the mining fail-stop gate",
                failStop.Token);

        // boot pre-connected clients
        var bannedAddress = FindBannedAddress(connection.RemoteEndpoint?.Address,
            connection.TransportEndpoint?.Address);
        if(bannedAddress != null)
        {
            logger.Info(() => $"[{connection.ConnectionId}] Disconnecting banned address @ {bannedAddress.CensorOrReturn(clusterConfig.Logging?.GPDRCompliant == true)}");
            Disconnect(connection);
            return;
        }

        StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.Request,
            connection.ConnectionId, method: request.Method);

        var tsRequest = new Timestamped<JsonRpcRequest>(request, clock.Now);

        await OnRequestAsync(connection, tsRequest, ct);

        PublishTelemetry(TelemetryCategory.StratumRequest, StratumDiagnostics.Method(request.Method), clock.Now - tsRequest.Timestamp);
    }

    /// <summary>
    /// Admits an accepted share to the accounting pipeline before its positive Stratum response.
    /// New share publication and response enqueue each enter the healthy-admission gate
    /// independently; no admission lock is held across the persistence await or callback.
    /// An already-published share keeps its existing persistence ownership and requires a
    /// new healthy admission only for its response. A gate closure leaves the owned share
    /// deliberately unacknowledged; response queue admission itself is synchronous.
    /// onAdmitted runs once after persistence admission and before acknowledgement admission,
    /// including for an already-published merged share whose later response is rejected.
    /// </summary>
    protected async Task PublishShareAndAcknowledgeAsync(Share share,
        Func<Task> acknowledge, bool publishShare = true, Action onAdmitted = null)
    {
        ArgumentNullException.ThrowIfNull(share);
        ArgumentNullException.ThrowIfNull(acknowledge);

        var failStop = ctx.ResolveOptional<IMiningFailStopCoordinator>();

        if(failStop == null)
        {
            if(publishShare)
                messageBus.SendMessage(share);

            await share.PersistenceAdmission;
            onAdmitted?.Invoke();
            await acknowledge();
            return;
        }

        // A prepublished merged share already has a persistence owner. A later
        // fail-stop may reject its response, but must not suppress admission bookkeeping.
        using var acceptance = publishShare ? failStop.AcquireSubmissionAcceptance() : null;

        if(publishShare)
        {
            // This is the sole production admission for a local Stratum share. MessageBus's
            // public share path owns an admission for relayed and internally generated shares;
            // entering it here as well would recurse when a persistence failure closes the gate.
            acceptance.PublishShare(messageBus, share);
        }

        // Statistical queue admission completes immediately. PPS admission waits for its
        // database commit or durable recovery journal. Queue saturation transfers ownership
        // to the bounded emergency writer and completes only after its force-flush.
        // Merged mining publishes a statistical clone before returning this object and propagates
        // that clone's completion here. Deliberately wait outside the admission lock so storage
        // latency cannot delay an exclusive fail-stop transition.
        await share.PersistenceAdmission;
        onAdmitted?.Invoke();

        Task response = null;
        if(acceptance != null)
            acceptance.QueueResponse(() => response = acknowledge());
        else
        {
            using var responseAcceptance = failStop.AcquireSubmissionAcceptance();
            responseAcceptance.QueueResponse(() => response = acknowledge());
        }
        await response;
    }

    protected void OnConnectionError(StratumConnection connection, Exception ex)
    {
        if(ex is AggregateException)
            ex = ex.InnerException;

        if(ex is IOException && ex.InnerException != null)
            ex = ex.InnerException;

        switch(ex)
        {
            case StratumBannedIdentityException:
                StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.BannedIdentity,
                    connection.ConnectionId);
                break;
            case StratumAdmissionException:
                // The admission controller already counted and rate-limited its diagnostic.
                break;
            case SocketException sockEx:
                if(!ignoredSocketErrors.Contains(sockEx.ErrorCode))
                    StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ConnectionError, connection.ConnectionId, ex);
                break;

            case InvalidDataException idEx:
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ConnectionError, connection.ConnectionId, idEx);
                break;

            case JsonException jsonEx:
                // junk received (invalid json)
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ConnectionError, connection.ConnectionId, jsonEx);

                if(clusterConfig.Banning?.BanOnJunkReceive.HasValue == false || clusterConfig.Banning?.BanOnJunkReceive == true)
                {
                    if(BanClient(connection, TimeSpan.FromMinutes(3)))
                        logger.Info(() => $"[{connection.ConnectionId}] Banning client for sending junk");
                }
                break;

            case AuthenticationException authEx:
                // junk received (SSL handshake)
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ConnectionError, connection.ConnectionId, authEx);

                if(clusterConfig.Banning?.BanOnJunkReceive.HasValue == false || clusterConfig.Banning?.BanOnJunkReceive == true)
                {
                    if(BanClient(connection, TimeSpan.FromMinutes(3)))
                        logger.Info(() => $"[{connection.ConnectionId}] Banning client for failing SSL handshake");
                }
                break;

            case IOException ioEx:
                // junk received (SSL handshake)
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ConnectionError, connection.ConnectionId, ioEx);

                if(ioEx.Source == "System.Net.Security")
                {
                    if(clusterConfig.Banning?.BanOnJunkReceive.HasValue == false || clusterConfig.Banning?.BanOnJunkReceive == true)
                    {
                        if(BanClient(connection, TimeSpan.FromMinutes(3)))
                            logger.Info(() => $"[{connection.ConnectionId}] Banning client for failing SSL handshake");
                    }
                }
                break;

            case ObjectDisposedException:
                // socket disposed
                break;

            case ArgumentException argEx:
                if(argEx.TargetSite != streamWriterCtor || argEx.ParamName != "stream")
                    StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ConnectionError, connection.ConnectionId, ex);
                break;

            case InvalidOperationException:
                // The source completed without providing data to receive
                break;

            default:
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.ConnectionError, connection.ConnectionId, ex);
                break;
        }

        UnregisterConnection(connection);
    }

    private IPAddress FindBannedAddress(IPAddress client, IPAddress transport)
    {
        if(IsAddressBanned(client))
            return client;
        return transport != null && !transport.Equals(client) && IsAddressBanned(transport)
            ? transport : null;
    }

    private bool IsAddressBanned(IPAddress address)
    {
        if(address == null || banManager == null)
            return false;

        // New bans use normalized addresses. Check the legacy mapped form too
        // so custom managers with existing ::ffff:a.b.c.d keys still enforce them.
        var normalized = StratumConnectionAdmission.Normalize(address);
        return banManager.IsBanned(normalized) ||
            (banManager is not IntegratedBanManager &&
                normalized.AddressFamily == AddressFamily.InterNetwork &&
                banManager.IsBanned(normalized.MapToIPv6()));
    }

    // True only after a manager invocation. Callers log positive ban outcomes only
    // on true; disconnect policy remains independent of address attribution.
    protected bool BanClient(StratumConnection connection, TimeSpan duration)
    {
        var address = connection.AutomaticBanAddress;
        var reason = address == null ? "unattributed" :
            StratumClusterProxyPolicy.For(clusterConfig).IsTrustedProxy(address) ? "trusted-proxy" :
            banManager is IntegratedBanManager &&
                (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)) ? "loopback" : null;
        if(reason != null)
        {
            automaticBans.WithLabels(poolConfig.Id, "suppressed", reason).Inc();
            StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.AutomaticBanSuppressed,
                connection.ConnectionId);
            logger.Info(() => $"[{connection.ConnectionId}] Automatic client ban suppressed (reason: {reason}) by address attribution policy");
            return false;
        }
        if(banManager == null)
        {
            automaticBans.WithLabels(poolConfig.Id, "unavailable", "none").Inc();
            return false;
        }
        banManager.Ban(address, duration);
        automaticBans.WithLabels(poolConfig.Id, "applied", "none").Inc();
        return true;
    }

    protected void OnConnectionComplete(StratumConnection connection)
    {
        if(connection.CompletionReason == StratumConnectionCompletionReason.StartupTimeout)
            ConnectionAdmission.RecordStartupTimeout();
        var completion = connection.CompletionReason switch
        {
            StratumConnectionCompletionReason.StartupTimeout => "Connection startup deadline expired",
            StratumConnectionCompletionReason.PeerEof => "Received EOF",
            StratumConnectionCompletionReason.BufferedDrainCompleted =>
                "Beam prefix change: buffered replies flushed; reconnect required",
            StratumConnectionCompletionReason.HostShutdown =>
                "Connection completed during host shutdown",
            StratumConnectionCompletionReason.MiningFailStop =>
                "Connection completed during mining fail-stop",
            StratumConnectionCompletionReason.IndependentCancellation =>
                "Connection completed after independent cancellation",
            _ => "Connection completed",
        };

        logger.Debug(() => $"[{connection.ConnectionId}] {completion}");

        UnregisterConnection(connection);
    }

    protected void Disconnect(StratumConnection connection)
    {
        Contract.RequiresNonNull(connection);

        connection.Disconnect();
    }

    private X509Certificate2 GetTlsCert(StratumEndpoint port)
    {
        lock(certs)
        {
            if(port.PoolEndpoint.Tls)
            {
                if(!certs.TryGetValue(port.PoolEndpoint.TlsPfxFile, out var cert))
                {
                    cert = Guard(() => X509CertificateLoader.LoadPkcs12FromFile(
                        port.PoolEndpoint.TlsPfxFile, port.PoolEndpoint.TlsPfxPassword), ex =>
                    {
                        StratumDiagnostics.Write(logger, LogLevel.Info, StratumDiagnostics.Event.CertificateLoad,
                            failure: ex, port: port.IPEndPoint.Port);
                        throw ex;
                    });

                    certs.TryAdd(port.PoolEndpoint.TlsPfxFile, cert);
                }

                return cert;
            }
            else
                return null;
        }
    }

    private bool DisconnectIfBanned(Socket socket, IPEndPoint remoteEndpoint)
    {
        if(remoteEndpoint == null || banManager == null)
            return false;

        if(IsAddressBanned(remoteEndpoint.Address))
        {
            logger.Debug(() => $"Disconnecting banned ip {remoteEndpoint.Address.CensorOrReturn(clusterConfig.Logging?.GPDRCompliant == true)}");
            StratumSocketCleanup.CloseAbortively(socket);

            return true;
        }

        return false;
    }

    protected void PublishTelemetry(TelemetryCategory cat, TimeSpan elapsed, bool? success = null, int? total = null)
    {
        messageBus.SendTelemetry(poolConfig.Id, cat, elapsed, success, null, total);
    }

    protected void PublishTelemetry(TelemetryCategory cat, string info, TimeSpan elapsed, bool? success = null, int? total = null)
    {
        messageBus.SendTelemetry(poolConfig.Id, cat, info, elapsed, success, null, total);
    }

    protected abstract Task OnRequestAsync(StratumConnection connection, Timestamped<JsonRpcRequest> request, CancellationToken ct);
}
