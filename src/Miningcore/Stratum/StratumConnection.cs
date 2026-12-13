using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks.Dataflow;
using Microsoft.IO;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Mining;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using NLog;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Stratum;

internal enum StratumConnectionCompletionReason
{
    Unknown,
    PeerEof,
    HostShutdown,
    MiningFailStop,
    IndependentCancellation,
    StartupTimeout,
    BufferedDrainCompleted,
}

// An explicit transport-owned cancellation, distinct from an independent
// operation timing out while teardown happens concurrently.
internal sealed class StratumConnectionClosedException : OperationCanceledException
{
    internal StratumConnectionClosedException() : base("Stratum connection is closing") { }
}

public class StratumConnection
{
    public StratumConnection(ILogger logger, RecyclableMemoryStreamManager rmsm,
        IMasterClock clock, string connectionId, bool gpdrCompliantLogging,
        CancellationToken failStopToken = default)
        : this(logger, rmsm, clock, connectionId, gpdrCompliantLogging, failStopToken, StratumInputPolicy.Standard)
    {
    }

    internal StratumConnection(ILogger logger, RecyclableMemoryStreamManager rmsm,
        IMasterClock clock, string connectionId, bool gpdrCompliantLogging,
        CancellationToken failStopToken, StratumInputPolicy inputPolicy)
    {
        this.logger = logger;
        this.rmsm = rmsm;

        this.inputPolicy = inputPolicy ?? throw new ArgumentNullException(nameof(inputPolicy));
        proofBuffer = inputPolicy.CreateBuffer();
        receivePipe = new Pipe(inputPolicy.ProofSized
            ? new PipeOptions(pauseWriterThreshold: inputPolicy.MaximumLength + 32768,
                resumeWriterThreshold: inputPolicy.MaximumLength / 2, minimumSegmentSize: 16384)
            : PipeOptions.Default);

        sendQueue = new BufferBlock<object>(new DataflowBlockOptions
        {
            EnsureOrdered = true,
            BoundedCapacity = SendQueueCapacity + 1, // one private slot for the final flush marker
        });

        this.clock = clock;
        ConnectionId = connectionId;
        IsAlive = true;
        this.gpdrCompliantLogging = gpdrCompliantLogging;
        this.failStopToken = failStopToken;
    }

    private readonly ILogger logger;
    private readonly RecyclableMemoryStreamManager rmsm;
    private readonly IMasterClock clock;
    private readonly CancellationToken failStopToken;
    private readonly StratumInputPolicy inputPolicy;
    private readonly StratumInputPolicy.ProofBuffer proofBuffer;

    internal Func<object, CancellationToken, Task> SendMessageOverride { get; set; }
    // Optional output-only sink for exercising the serialized write boundary.
    internal Func<Stream, Stream> OutputStreamOverride { private get; set; }
    internal Func<IPAddress, bool> AdmitProxyIdentity { get; set; }
    internal Func<IPAddress, bool> IsBanned { get; set; }
    internal StratumProxyPolicy ProxyPolicy { get; init; }
    private bool trustedProxyTransport;
    private bool validatedProxyIdentity;
    // A trusted transport without a TCP4/TCP6 identity cannot identify the client
    // responsible for a fault. Even a claim of the transport's own address must
    // not turn an automatic client ban into a shared-proxy transport ban.
    internal IPAddress AutomaticBanAddress => trustedProxyTransport &&
        (!validatedProxyIdentity || RemoteEndpoint.Address.Equals(TransportEndpoint.Address))
            ? null : RemoteEndpoint?.Address;
    internal TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(10);
    // Transport grace only. Never a deadline for an admitted accounting operation.
    internal TimeSpan PeerDrainGrace { get; set; } = TimeSpan.FromSeconds(5);
    internal TimeProvider PeerDrainTimeProvider { get; set; } = TimeProvider.System;
    internal Action RecordPeerDrainTimeout { get; init; }
    internal TimeSpan ProofFrameTimeout { get; set; } = TimeSpan.FromSeconds(30);
    private Action finishStartup;

    private int MaxInboundRequestLength => inputPolicy.ProofSized && context?.IsAuthorized != true
        ? 0x8000 : inputPolicy.MaximumLength;
    public static readonly Encoding Encoding = new UTF8Encoding(false);

    private Stream networkStream;
    private Socket socket;
    private readonly Pipe receivePipe;
    private readonly ConcurrentQueue<(long End, ShareReceipt Receipt)> receiveStamps = new();
    private readonly BufferBlock<object> sendQueue;
    private volatile WorkerContextBase context;
    private long responseSequence;
    private int disconnectRequested;
    private int transportStopping;
    private int peerDrainExpired;
    private long completeFrameEnd, processedFrameEnd, drainThrough = -1;
    private ITimer bufferedDrainTimer;
    private static readonly object bufferedFlushMarker = new();
    private bool flushQueued; // guarded by bufferedDrainGate, like application admission
    private int bufferedFlushOutcome; // 1=flushed, 2=deadline
    private readonly object bufferedDrainGate = new();
    internal bool IsBufferedDisconnectPending => Volatile.Read(ref drainThrough) >= 0;
    internal bool TrackBufferedDisconnect { get; set; }

    // Freeze the set of complete frames, not the read buffer (which can end mid-frame).
    // No new bytes can extend the deadline or the accepted prefix of the stream.
    internal void DisconnectAfterBufferedFrames()
    {
        lock(bufferedDrainGate)
        {
            if(IsBufferedDisconnectPending || IsRequestProcessingStopping) return;
            var cutoff = Volatile.Read(ref completeFrameEnd);
            Interlocked.Exchange(ref drainThrough, cutoff);
            if(socket != null)
            {
                bufferedDrainTimer = PeerDrainTimeProvider.CreateTimer(_ =>
                {
                    if(Interlocked.CompareExchange(ref bufferedFlushOutcome, 2, 0) == 0)
                        ActionUtils.Guard(Disconnect);
                }, null, PeerDrainGrace, Timeout.InfiniteTimeSpan);
                if(Volatile.Read(ref processedFrameEnd) >= cutoff) FinishBufferedInput();
                return;
            }
        }
        Disconnect();
    }

    private void FinishBufferedInput()
    {
        lock(bufferedDrainGate)
        {
            if(flushQueued) return;
            // Close admission and append the barrier under the same gate as Post.
            flushQueued = true;
            sendQueue.Post(bufferedFlushMarker);
        }
    }

    internal bool IsDisconnectRequested => Volatile.Read(ref disconnectRequested) != 0;
    internal bool IsTransportStopping => Volatile.Read(ref transportStopping) != 0;
    private bool IsRequestProcessingStopping => IsTransportStopping || IsDisconnectRequested;
    internal bool TryBeginDisconnect() => Interlocked.Exchange(ref disconnectRequested, 1) == 0;
    // Stop outbound admission without changing transport cancellation state.
    // Dispatch owns teardown; publication tests can exercise a declined enqueue
    // through this same completion boundary without reflecting on queue storage.
    internal void CompleteSendQueue() => sendQueue.Complete();
    // Destructive, nonblocking read for publication fault injection and payload
    // snapshots. Tests must omit the transport sender or hold it at a barrier.
    // Keep the queue implementation private; this does not change admission state.
    internal bool TryReceiveQueuedMessage(out object message) => sendQueue.TryReceive(out message);
    // Cancellation callbacks may not yet have propagated fail-stop to the linked
    // request token. Recognize only cancellation carrying this connection's gate token.
    internal bool IsMiningFailStopCancellation(Exception failure) =>
        failure is OperationCanceledException canceled && failStopToken.IsCancellationRequested &&
        canceled.CancellationToken == failStopToken;

    // Dispatch awaits requests serially. Comparing this sequence before/after a
    // handler detects a response attempt without retaining miner-controlled IDs.
    // Notifications do not advance it. Count before enqueue: a failed send must
    // never make a subsequent error response look safe.
    internal long ResponseSequence => Interlocked.Read(ref responseSequence);
    private readonly Subject<Unit> terminated = new();
    private bool expectingProxyHeader;
    private bool gpdrCompliantLogging;

    private static readonly JsonSerializer serializer = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver()
    };

    private const int SendQueueCapacity = 16;
    private static readonly TimeSpan sendTimeout = TimeSpan.FromMilliseconds(5000);

    #region API-Surface

    public async Task DispatchAsync(Socket socket, CancellationToken ct,
        StratumEndpoint endpoint, IPEndPoint remoteEndpoint, X509Certificate2 cert,
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync,
        Action<StratumConnection> onCompleted,
        Action<StratumConnection, Exception> onError)
    {
        LocalEndpoint = endpoint.IPEndPoint;
        TransportEndpoint = new IPEndPoint(StratumConnectionAdmission.Normalize(remoteEndpoint.Address), remoteEndpoint.Port);
        RemoteEndpoint = new IPEndPoint(TransportEndpoint.Address, TransportEndpoint.Port);
        this.socket = socket;
        // Keep hard process termination and server-initiated shutdown restart-safe by default.
        // Only clean peer EOF or a completed buffered reconnect can disarm linger(0).
        StratumSocketCleanup.ConfigureAbortiveClose(socket);
        // Host cancellation can race clean-EOF classification. Its synchronous callback and
        // the post-classification recheck below guarantee that cancellation cannot leave a
        // Miningcore-terminated accepted socket configured for graceful close.
        using var hostShutdownRegistration = ct.Register(() =>
            StratumSocketCleanup.ConfigureAbortiveClose(socket));
        // Mining fail-stop closes admission before it asks the host to stop. Register the
        // independent token directly so its synchronous cancellation callback establishes
        // abortive linger before connection tasks can unwind and dispose the owning stream.
        using var failStopRegistration = failStopToken.Register(() =>
            StratumSocketCleanup.ConfigureAbortiveClose(socket));

        var terminalCallbackSignalled = false;
        IDisposable inputLease = null;
        // Exactly one of first-request admission and deadline expiry wins. Disarming
        // a timer alone cannot prevent an already queued callback cancelling a handler.
        var startupState = 0; // 0 pending, 1 complete, 2 expired
        bool StartupCancellationWins()
        {
            // Use the same ownership boundary for task failures and exceptions
            // escaping setup/teardown. Shutdown must not hide an owned failure.
            var finalStartupState = Volatile.Read(ref startupState);
            return finalStartupState == 2 ||
                (finalStartupState == 0 && (ct.IsCancellationRequested || failStopToken.IsCancellationRequested));
        }

        StratumConnectionCompletionReason CancellationCompletion(
            StratumConnectionCompletionReason fallback = StratumConnectionCompletionReason.IndependentCancellation) =>
            failStopToken.IsCancellationRequested ? StratumConnectionCompletionReason.MiningFailStop :
            ct.IsCancellationRequested ? StratumConnectionCompletionReason.HostShutdown :
            Volatile.Read(ref startupState) == 2 ? StratumConnectionCompletionReason.StartupTimeout :
            fallback;

        try
        {
            inputLease = inputPolicy.Acquire();
            // Standalone dispatch callers have no accept loop. Production supplies the
            // already frozen listener policy used for transport admission above.
            var proxyPolicy = ProxyPolicy ?? new StratumProxyPolicy(endpoint.PoolEndpoint.TcpProxyProtocol);
            expectingProxyHeader = proxyPolicy.Enabled;
            trustedProxyTransport = proxyPolicy.IsTrustedPeer(TransportEndpoint.Address);
            // prepare socket
            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            // create stream
            networkStream = new NetworkStream(socket, true);

            // Link fail-stop directly so TLS setup can stop before pipe tasks exist.
            // Established handlers already received this cancellation via the send-task
            // completion path; this removes a scheduling hop, without ending their drain.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, failStopToken);
            using var startupDeadline = new CancellationTokenSource();
            // Declaration order is intentional: registration disposal waits for an
            // in-flight callback before either CTS it touches can be disposed.
            using var startupRegistration = startupDeadline.Token.Register(() =>
            {
                if(Interlocked.CompareExchange(ref startupState, 2, 0) == 0)
                    cts.Cancel();
            });
            startupDeadline.CancelAfter(StartupTimeout);
            finishStartup = () =>
            {
                if(Interlocked.CompareExchange(ref startupState, 1, 0) != 0)
                    throw new OperationCanceledException(cts.Token);
                startupDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            };

            using(var disposables = new CompositeDisposable(networkStream))
            {
                var abortiveOnExceptionalExit = true;
                using var abortiveCloseGuard = Disposable.Create(() =>
                {
                    if(abortiveOnExceptionalExit)
                        StratumSocketCleanup.ConfigureAbortiveClose(socket);
                });

                var tls = endpoint.PoolEndpoint.Tls;

                // auto-detect SSL
                if(endpoint.PoolEndpoint.TlsAuto)
                    tls = await DetectSslHandshake(socket, cts.Token);

                if(tls)
                {
                    var sslStream = new SslStream(networkStream, false);
                    disposables.Add(sslStream);

                    // TLS handshake
                    await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = cert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.None,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, cts.Token);

                    networkStream = sslStream;

                    logger.Info(() => $"[{ConnectionId}] {sslStream.SslProtocol.ToString().ToUpperInvariant()}-{sslStream.NegotiatedCipherSuite.ToString().ToUpperInvariant()} Connection from {RemoteEndpoint.Address.CensorOrReturn(gpdrCompliantLogging)}:{RemoteEndpoint.Port} accepted on port {endpoint.IPEndPoint.Port}");
                }
                else
                    logger.Info(() => $"[{ConnectionId}] Connection from {RemoteEndpoint.Address.CensorOrReturn(gpdrCompliantLogging)}:{RemoteEndpoint.Port} accepted on port {endpoint.IPEndPoint.Port}");

                // Return dispatch ownership to the accept loop even when buffered
                // input lets a synchronous handler run before the next I/O await.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                // Arm at the zero-byte read, not after starting the request loop: a
                // buffered request may synchronously retain the dispatch thread.
                ITimer deadline = null;
                var drainDecided = 0;
                Exception socketCleanupError = null;
                void OnPeerEof()
                {
                    if(cts.IsCancellationRequested || IsDisconnectRequested || IsTransportStopping)
                        return;
                    deadline = PeerDrainTimeProvider.CreateTimer(_ =>
                    {
                        if(Interlocked.Exchange(ref drainDecided, 1) != 0)
                            return;
                        Volatile.Write(ref peerDrainExpired, 1);
                        Volatile.Write(ref transportStopping, 1);
                        try { StratumSocketCleanup.CloseAbortively(socket); }
                        catch(Exception ex) { socketCleanupError = ex; }
                        if(!IsDisconnectRequested && !ct.IsCancellationRequested && !failStopToken.IsCancellationRequested)
                        {
                            ActionUtils.Guard(() => StratumDiagnostics.Write(logger, LogLevel.Warn,
                                StratumDiagnostics.Event.PeerDrainTimeout, ConnectionId));
                            ActionUtils.Guard(() => RecordPeerDrainTimeout?.Invoke());
                        }
                    }, null, PeerDrainGrace, Timeout.InfiniteTimeSpan);
                }
                var receiveTask = FillReceivePipeAsync(cts.Token, OnPeerEof);
                var processTask = ProcessReceivePipeAsync(cts.Token,
                    proxyPolicy, onRequestAsync);
                var sendTask = ProcessSendQueueAsync(cts.Token);
                var tasks = new[]
                {
                    receiveTask,
                    processTask,
                    sendTask
                };

                var completedTask = await Task.WhenAny(tasks);
                // Distinguish a real peer EOF from local cancellation. A server-initiated
                // buffered reconnect needs separate proof from the writer below.
                var peerEof = ReferenceEquals(completedTask, receiveTask) &&
                    receiveTask.IsCompletedSuccessfully && deadline != null &&
                    Volatile.Read(ref startupState) != 2 &&
                    !ct.IsCancellationRequested &&
                    !failStopToken.IsCancellationRequested;

                // Stop network I/O, but do not declare the connection complete until an in-flight
                // request handler has reached an admitted-or-rejected outcome. Handlers receive
                // cancellation and are then explicitly drained below.
                Volatile.Write(ref transportStopping, 1);
                Exception error = null;
                try
                {
                    try { cts.Cancel(); }
                    catch(Exception ex) { error = ex; }
                    CompleteSendQueue();

                    // A failed cancellation callback must not detach admitted work.
                    try { await Task.WhenAll(tasks); }
                    catch(Exception ex)
                    {
                        var handlerError = processTask.Exception?.Flatten().InnerExceptions
                            .FirstOrDefault(candidate => candidate is not OperationCanceledException);
                        error = handlerError ?? error ?? new[] { receiveTask, sendTask }
                            .Where(task => task.IsFaulted)
                            .SelectMany(task => task.Exception!.Flatten().InnerExceptions)
                            .FirstOrDefault(candidate => candidate is not OperationCanceledException) ??
                            (ex is OperationCanceledException ? null : ex);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref drainDecided, 1);
                    // The receive task has finished installing the one-shot timer.
                    // Join any winning callback before inspecting cleanup state or linger.
                    if(deadline != null)
                        await deadline.DisposeAsync();
                }
                error ??= socketCleanupError;

                await receivePipe.Reader.CompleteAsync();
                await receivePipe.Writer.CompleteAsync();

                // Signal completion or error
                // Server cancellation wins a simultaneous startup/parser failure, but
                // must not hide a failure from a handler that already owns its request.
                // Preserve the suppressed startup failure category at Debug.
                if(error == null || StartupCancellationWins())
                {
                    // The marker wins its timer before Shutdown(Send); require the writer
                    // to have returned successfully too. Neither shutdown token may lose.
                    var flushed = sendTask.IsCompletedSuccessfully && Volatile.Read(ref bufferedFlushOutcome) == 1;
                    if((peerEof || flushed) && !IsDisconnectRequested && Volatile.Read(ref peerDrainExpired) == 0 &&
                        Volatile.Read(ref startupState) != 2 &&
                        !ct.IsCancellationRequested &&
                        !failStopToken.IsCancellationRequested)
                    {
                        StratumSocketCleanup.ConfigureGracefulClose(socket);

                        // Cancellation can arrive between the checks above and the linger
                        // update. Re-arm abortive close if either server-owned token won.
                        if(Volatile.Read(ref startupState) == 2 || ct.IsCancellationRequested ||
                            failStopToken.IsCancellationRequested)
                        {
                            StratumSocketCleanup.ConfigureAbortiveClose(socket);
                        }
                    }

                    CompletionReason = CancellationCompletion(
                        peerEof ? StratumConnectionCompletionReason.PeerEof :
                        flushed && !IsDisconnectRequested && Volatile.Read(ref peerDrainExpired) == 0
                            ? StratumConnectionCompletionReason.BufferedDrainCompleted
                            : StratumConnectionCompletionReason.IndependentCancellation);
                    if(error != null)
                        StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.CancelledFailure,
                            ConnectionId, error, completion: CompletionReason);
                    // Set this before invoking external callback code. If the callback or later
                    // stream teardown throws, the outer catch must not signal this connection a
                    // second time and mask the original failure with duplicate unregistration.
                    terminalCallbackSignalled = true;
                    onCompleted(this);
                    abortiveOnExceptionalExit = false;
                }
                else
                {
                    // NetworkStream owns the accepted socket. Configure abortive linger while
                    // it is still alive so malformed requests, TLS failures and handler errors
                    // cannot leave an exclusive listener endpoint in local TIME_WAIT.
                    StratumSocketCleanup.ConfigureAbortiveClose(socket);
                    terminalCallbackSignalled = true;
                    onError(this, error);
                }
            }
        }

        catch(Exception ex)
        {
            // Errors before stream construction have no other socket owner. Errors after it
            // are already configured abortive by the inner scope; this remains race-safe.
            StratumSocketCleanup.CloseAbortively(socket);

            if(!terminalCallbackSignalled)
            {
                terminalCallbackSignalled = true;
                // TLS setup precedes the pipe tasks, but teardown can also reach
                // this catch after first-request ownership. Suppress startup failures
                // during server cancellation without hiding owned teardown failures.
                if(StartupCancellationWins())
                {
                    CompletionReason = CancellationCompletion();
                    StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.CancelledFailure,
                        ConnectionId, ex, completion: CompletionReason);
                    onCompleted(this);
                }
                else
                    onError(this, ex);
            }
            else
            {
                // The terminal event has already been consumed. Log and absorb callback or
                // teardown failures so DispatchAsync completes without issuing a second terminal
                // event; a faulted task here would not restore the consumed lifecycle transition.
                StratumDiagnostics.Write(logger, LogLevel.Error, StratumDiagnostics.Event.TerminalCallback,
                    ConnectionId, ex);
            }
        }

        finally
        {
            ITimer drainTimer;
            lock(bufferedDrainGate)
            {
                Volatile.Write(ref transportStopping, 1);
                drainTimer = bufferedDrainTimer;
            }
            if(drainTimer != null) await drainTimer.DisposeAsync();
            inputLease?.Dispose();
            proofBuffer?.Dispose();
            finishStartup = null;
            this.socket = null;

            // Release external observables
            IsAlive = false;
            terminated.OnNext(Unit.Default);

            logger.Info(() => $"[{ConnectionId}] Connection closed");
        }
    }

    public string ConnectionId { get; }
    public IPEndPoint LocalEndpoint { get; private set; }
    public IPEndPoint RemoteEndpoint { get; private set; }
    internal IPEndPoint TransportEndpoint { get; private set; }
    public DateTime? LastReceive { get; set; }
    public bool IsAlive { get; set; }
    public IObservable<Unit> Terminated => terminated.AsObservable();
    public WorkerContextBase Context => context;
    internal StratumConnectionCompletionReason CompletionReason { get; private set; }

    public void SetContext<T>(T value) where T : WorkerContextBase
    {
        context = value;
    }

    public T ContextAs<T>() where T : WorkerContextBase
    {
        return (T) context;
    }

    public Task RespondAsync<T>(T payload, object id)
    {
        return RespondAsync(new JsonRpcResponse<T>(payload, id));
    }

    public Task RespondErrorAsync(StratumError code, string message, object id, object result = null)
    {
        return RespondAsync(new JsonRpcResponse(new JsonRpcError((int) code, message, null), id, result));
    }

    public Task RespondAsync<T>(JsonRpcResponse<T> response) => RespondNativeAsync(response);

    // Both JSON-RPC and protocol-native replies own one attempt before enqueue.
    internal Task RespondNativeAsync(object nativeFrame)
    {
        Interlocked.Increment(ref responseSequence);
        return SendAsync(nativeFrame);
    }

    // V1 work pushes use a response envelope but do not acknowledge an inbound request.
    // Never infer that distinction from the wire id: a poll can also have id 0.
    internal Task PushV1WorkAsync(JsonRpcResponse<object[]> work) => SendAsync(work);

    public Task NotifyAsync<T>(string method, T payload)
    {
        return NotifyAsync(new JsonRpcRequest<T>(method, payload, null));
    }

    public Task NotifyAsync<T>(JsonRpcRequest<T> request)
    {
        // Responses must use RespondAsync so ResponseSequence advances.
        return SendAsync(request);
    }
    
    // Beam stratum API: https://github.com/BeamMW/beam/wiki/Beam-mining-protocol-API-(Stratum)
    public Task NotifyAsync(object request)
    {
        // Raw Beam work pushes only; native replies use RespondNativeAsync.
        return SendAsync(request);
    }

    public void Disconnect()
    {
        // Closing the socket does not discard lines already read into the pipe.
        // Latch before touching I/O so the receive loop cannot resume this session.
        TryBeginDisconnect();
        var activeSocket = socket;

        if(activeSocket != null)
            StratumSocketCleanup.ConfigureAbortiveClose(activeSocket);

        networkStream?.Close();
    }

    #endregion // API-Surface

    private Task SendAsync<T>(T payload)
    {
        // Reply entry points count attempts before enqueue; notifications bypass that counter.
        Contract.RequiresNonNull(payload);

        if(IsTransportStopping)
            throw new StratumConnectionClosedException();

        if(failStopToken.IsCancellationRequested)
            throw new OperationCanceledException(
                "Stratum response rejected by the mining fail-stop gate",
                failStopToken);

        lock(bufferedDrainGate)
        {
            if(flushQueued || IsTransportStopping)
                throw new StratumConnectionClosedException();
            if(sendQueue.Count >= SendQueueCapacity)
                throw new IOException("Sendqueue stalled");

            if(!sendQueue.Post(payload))
            {
                if(IsTransportStopping)
                    throw new StratumConnectionClosedException();
                throw new IOException("Stratum send queue is closed");
            }
        }
        return Task.CompletedTask;
    }

    private async Task FillReceivePipeAsync(CancellationToken ct, Action onPeerEof)
    {
        if(inputPolicy.ProofSized) { await FillProofPipeAsync(ct, onPeerEof); return; }
        long receivedBytes = 0;
        while(!ct.IsCancellationRequested)
        {
            StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.ReceiveWait, ConnectionId);

            var memory = receivePipe.Writer.GetMemory(inputPolicy.ReadSize);

            // read from network directly into pipe memory
            var cb = await networkStream.ReadAsync(memory, ct);
            if(cb == 0)
            {
                onPeerEof();
                break;
            }

            StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.Receive, ConnectionId, bytes: cb);

            LastReceive = clock.Now;

            receivedBytes += cb;
            var chunk = memory.Span[..cb];
            var lf = TrackBufferedDisconnect ? chunk.LastIndexOf((byte) '\n') : chunk.IndexOf((byte) '\n');
            if(lf >= 0)
            {
                if(TrackBufferedDisconnect) Volatile.Write(ref completeFrameEnd, receivedBytes - cb + lf + 1);
                receiveStamps.Enqueue((receivedBytes, context?.CaptureShareReceipt() ??
                    new ShareReceipt(TimeProvider.System, TimeProvider.System.GetTimestamp())));
            }

            // hand off to pipe
            receivePipe.Writer.Advance(cb);

            var result = await receivePipe.Writer.FlushAsync(ct);
            if(result.IsCompleted)
                break;
        }
    }

    private async Task FillProofPipeAsync(CancellationToken ct, Action onPeerEof)
    {
        long receivedBytes = 0, frameBytes = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var byteBudget = new StratumInputPolicy.ByteBudget(inputPolicy);
        var staging = ArrayPool<byte>.Shared.Rent(inputPolicy.ReadSize);
        try
        {
            while(!ct.IsCancellationRequested)
            {
                var count = await networkStream.ReadAsync(staging.AsMemory(0, inputPolicy.ReadSize), deadline.Token);
                if(count == 0)
                {
                    onPeerEof();
                    break;
                }
                byteBudget.Charge(count);
                LastReceive = clock.Now;
                var receipt = context?.CaptureShareReceipt() ?? new ShareReceipt(TimeProvider.System, TimeProvider.System.GetTimestamp());
                for(var offset = 0; offset < count;)
                {
                    if(frameBytes == 0) deadline.CancelAfter(ProofFrameTimeout);
                    var end = staging.AsSpan(offset, count - offset).IndexOf((byte) '\n');
                    var length = end < 0 ? count - offset : end + 1;
                    frameBytes += length;
                    if(frameBytes - (end >= 0 ? 1 : 0) > MaxInboundRequestLength)
                        throw new InvalidDataException("Proof request exceeds its frame limit");
                    await proofBuffer.AddAsync(length, frameBytes > 0x8000, RemoteEndpoint.Address, deadline.Token, context?.IsAuthorized == true);
                    staging.AsMemory(offset, length).CopyTo(receivePipe.Writer.GetMemory(length));
                    offset += length;
                    receivedBytes += length;
                    if(end >= 0)
                    {
                        // Receipt belongs to arrival, not time spent awaiting capacity.
                        receiveStamps.Enqueue((receivedBytes, receipt));
                        proofBuffer.EndUpload();
                        frameBytes = 0;
                        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    }
                    receivePipe.Writer.Advance(length);
                    // Publish complete lines before waiting on a coalesced next
                    // frame, so the consumer can release their byte reservations.
                    if((await receivePipe.Writer.FlushAsync(deadline.Token)).IsCompleted) return;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(staging); }
    }

    private async Task ProcessReceivePipeAsync(CancellationToken ct,
        StratumProxyPolicy proxyProtocol,
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync)
    {
        long consumedBytes = 0;
        long examined = 0;
        using var frameDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var partialFrame = false;
        while(!ct.IsCancellationRequested)
        {
            StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.BufferWait, ConnectionId);

            var result = await receivePipe.Reader.ReadAsync(inputPolicy.ProofSized ? frameDeadline.Token : ct);

            var buffer = result.Buffer;
            try
            {
                if(!inputPolicy.ProofSized && buffer.Length > MaxInboundRequestLength)
                    throw new InvalidDataException($"Incoming data exceeds maximum of {MaxInboundRequestLength}");

                StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.Buffer, ConnectionId, bytes: buffer.Length);
                SequencePosition? position;
                do
                {
                    if(IsRequestProcessingStopping)
                        return;

                    // Scan buffer for line terminator
                    position = inputPolicy.ProofSized ? StratumInputPolicy.FindLine(buffer, ref examined) : buffer.PositionOf((byte) '\n');
                    if(inputPolicy.ProofSized && (position == null ? buffer.Length : buffer.Slice(0, position.Value).Length)
                        > MaxInboundRequestLength)
                        throw new InvalidDataException("Proof request exceeds its frame limit");

                    // Bound a PROXY line while it is still wire bytes, even if a sender
                    // withholds LF. Optional ordinary JSON retains its normal line limit.
                    if(expectingProxyHeader)
                        ValidateProxyWireLength(position == null ? buffer : buffer.Slice(0, position.Value), proxyProtocol);

                    if(position != null)
                    {
                        if(partialFrame)
                        {
                            frameDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                            partialFrame = false;
                        }
                        var slice = buffer.Slice(0, position.Value);
                        var lineEnd = consumedBytes + slice.Length + 1;
                        var limit = TrackBufferedDisconnect ? Volatile.Read(ref drainThrough) : -1;
                        if(limit >= 0 && lineEnd > limit)
                        {
                            FinishBufferedInput();
                            await Task.Delay(Timeout.Infinite, ct); // writer or deadline owns normal termination
                            return;
                        }
                        while(receiveStamps.TryPeek(out var stamp) && stamp.End < lineEnd)
                            receiveStamps.TryDequeue(out _);
                        var receipt = receiveStamps.TryPeek(out var received) ? received.Receipt :
                            context?.CaptureShareReceipt() ?? new ShareReceipt(TimeProvider.System, TimeProvider.System.GetTimestamp());

                        var proxyHeader = expectingProxyHeader && ProcessProxyHeader(slice, proxyProtocol);
                        // ProcessProxyHeader has validated trust and framing before changing
                        // identity. Reject here, before admission or parsing coalesced JSON;
                        // a header alone is sufficient and no request bytes are required.
                        if(proxyHeader && IsBanned?.Invoke(RemoteEndpoint.Address) == true)
                            throw new StratumBannedIdentityException();
                        if(AdmitProxyIdentity != null)
                        {
                            if(!AdmitProxyIdentity(RemoteEndpoint.Address))
                                throw new StratumAdmissionException();
                            AdmitProxyIdentity = null;
                        }
                        if(!proxyHeader)
                            await ProcessRequestAsync(ct, onRequestAsync, slice, receipt);

                        // Commit the consumed line before a cancellation exits this read.
                        buffer = buffer.Slice(buffer.GetPosition(1, position.Value));
                        proofBuffer?.Consume(slice.Length + 1);
                        consumedBytes = lineEnd;
                        if(TrackBufferedDisconnect)
                        {
                            Interlocked.Exchange(ref processedFrameEnd, lineEnd);
                            var cutoff = Volatile.Read(ref drainThrough);
                            if(cutoff >= 0 && lineEnd >= cutoff)
                            {
                                FinishBufferedInput();
                                await Task.Delay(Timeout.Infinite, ct);
                                return;
                            }
                        }
                        ct.ThrowIfCancellationRequested();
                    }
                } while(position != null);
                if(inputPolicy.ProofSized && !buffer.IsEmpty && !partialFrame)
                {
                    partialFrame = true;
                    frameDeadline.CancelAfter(ProofFrameTimeout);
                }
            }
            finally
            {
                receivePipe.Reader.AdvanceTo(buffer.Start, buffer.End);
            }

            if(result.IsCompleted)
                break;
        }
    }

    private async Task<bool> DetectSslHandshake(Socket socket, CancellationToken ct)
    {
        // https://tls.ulfheim.net/
        // https://tls13.ulfheim.net/

        const int BufSize = 1;
        var buf = ArrayPool<byte>.Shared.Rent(BufSize);

        try
        {
            var cb = await socket.ReceiveAsync(buf.AsMemory()[..BufSize], SocketFlags.Peek, ct);

            if(cb == 0)
                return false;   // End of stream

            if(cb < BufSize)
                throw new Exception($"Failed to peek at connection's first {BufSize} byte(s)");

            switch(buf[0])
            {
                case 0x16: // TLS 1.0 - 1.3
                    return true;
            }
        }

        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        return false;
    }

    internal async Task ProcessSendQueueAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct,
            failStopToken);
        var sendCt = linked.Token;

        while(!sendCt.IsCancellationRequested)
        {
            // SendAsync serializes admission and rejects a 17th application
            // message. A full queue is valid even while the last inbound
            // handler is still running and hasn't posted the barrier yet.
            var msg = await sendQueue.ReceiveAsync(sendCt);
            sendCt.ThrowIfCancellationRequested();
            if(ReferenceEquals(msg, bufferedFlushMarker))
            {
                if(Interlocked.CompareExchange(ref bufferedFlushOutcome, 1, 0) == 0)
                    socket.Shutdown(SocketShutdown.Send);
                return;
            }

            if(SendMessageOverride != null)
                await SendMessageOverride(msg, sendCt);
            else
                await SendMessage(msg, sendCt);
        }
    }

    private async Task SendMessage(object msg, CancellationToken ct)
    {
        await using var stream = rmsm.GetStream(nameof(StratumConnection)) as RecyclableMemoryStream;

        // serialize
        await using (var writer = new StreamWriter(stream!, Encoding, -1, true))
        {
            serializer.Serialize(writer, msg);
        }

        StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.Send, ConnectionId, bytes: stream.Length);

        // append newline
        stream.WriteByte((byte) '\n');

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(sendTimeout);

        // send
        stream.Position = 0;
        try
        {
            var output = OutputStreamOverride?.Invoke(networkStream) ?? networkStream;
            await stream.CopyToAsync(output, cts.Token);
            await output.FlushAsync(cts.Token);
        }
        catch(Exception ex) when(IsPeerDrainWriteFailure(ex))
        {
            throw new StratumConnectionClosedException();
        }
    }

    // Only the actual transport write is expected to fail after our abort.
    // Never suppress serialization, handler, receipt or cancellation-callback failures.
    private bool IsPeerDrainWriteFailure(Exception ex) => Volatile.Read(ref peerDrainExpired) != 0 &&
        ex is IOException or SocketException or ObjectDisposedException;

    // Synthetic callers without a network read use the current server clock.
    private Task ProcessRequestAsync(CancellationToken ct,
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync,
        ReadOnlySequence<byte> lineBuffer) => ProcessRequestAsync(ct, onRequestAsync, lineBuffer,
            context?.CaptureShareReceipt() ?? new ShareReceipt(TimeProvider.System, TimeProvider.System.GetTimestamp()));

    private async Task ProcessRequestAsync(
        CancellationToken ct,
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync,
        ReadOnlySequence<byte> lineBuffer, ShareReceipt receipt)
    {
        if(IsRequestProcessingStopping)
            return;
        inputPolicy.ValidateJson(lineBuffer);
        await using var stream = rmsm.GetStream(nameof(StratumConnection), lineBuffer.ToSpan()) as RecyclableMemoryStream;
        using var reader = new JsonTextReader(new StreamReader(stream!, Encoding));

        var request = serializer.Deserialize<JsonRpcRequest>(reader);

        if(request == null)
            throw new JsonException("Unable to deserialize request");

        if(finishStartup != null)
        {
            // Parsing can race teardown. Don't complete startup for a stopped request.
            if(IsRequestProcessingStopping)
                return;
            ct.ThrowIfCancellationRequested();
            finishStartup();
            finishStartup = null;
        }

        // Admission point for this line. A handler admitted before stopping
        // retains its receipt; parsing a buffered line does not confer ownership.
        if(IsRequestProcessingStopping)
            return;
        using(context?.UseShareReceipt(receipt))
            await onRequestAsync(this, request, ct);
    }

    /// <summary>
    /// Returns true if the line was consumed
    /// </summary>
    private bool ProcessProxyHeader(ReadOnlySequence<byte> seq, StratumProxyPolicy proxyProtocol)
    {
        expectingProxyHeader = false;

        ValidateProxyWireLength(seq, proxyProtocol);
        var line = seq.AsString(Encoding);
        var peerAddress = RemoteEndpoint.Address;

        if(line.StartsWith("PROXY "))
        {
            if(proxyProtocol.IsTrustedPeer(peerAddress))
            {
                StratumDiagnostics.Write(logger, LogLevel.Debug, StratumDiagnostics.Event.ProxyHeader, ConnectionId, bytes: seq.Length);

                RemoteEndpoint = StratumProxyProtocol.Parse(line, RemoteEndpoint, out validatedProxyIdentity);
                logger.Info(() => $"Real-IP via Proxy-Protocol: {RemoteEndpoint.Address.CensorOrReturn(gpdrCompliantLogging)}");
            }

            else
            {
                throw new InvalidDataException($"Received spoofed Proxy-Protocol header from {peerAddress}");
            }

            return true;
        }

        if(proxyProtocol.Mandatory)
        {
            throw new InvalidDataException($"Missing mandatory Proxy-Protocol header from {peerAddress}. Closing connection.");
        }

        return false;
    }

    private static void ValidateProxyWireLength(ReadOnlySequence<byte> seq, StratumProxyPolicy proxyProtocol)
    {
        // The dispatcher strips LF; the remaining header (including CR) is <=106 bytes.
        if(seq.Length > 106 && (proxyProtocol.Mandatory ||
            seq.Slice(0, 6).ToSpan().SequenceEqual("PROXY "u8)))
            throw new InvalidDataException("PROXY v1 header exceeds 107 wire bytes");
    }
}
