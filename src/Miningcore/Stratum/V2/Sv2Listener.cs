using System.Net;
using System.Net.Sockets;
using NLog;

namespace Miningcore.Stratum.V2;

internal static class Sv2Listener
{
    internal delegate Task SessionHandler(Sv2Connection connection, Sv2Connection.Frame setup,
        IPAddress peer, CancellationToken ct);
    private static readonly SemaphoreSlim clusterSlots = new(32, 32);
    private static readonly TimeSpan startupTimeout = TimeSpan.FromSeconds(5);
    private static readonly Sv2Connection.Frame unavailable = new(0, 2,
        "\0\0\0\0\u0014unsupported-protocol"u8.ToArray());

    internal static async Task RunAsync(StratumListenerReservation listener, Sv2TransportProcess worker,
        StratumConnectionAdmission admission, Func<IPAddress, bool> allow, ILogger logger,
        CancellationToken failStop, CancellationToken shutdown, SessionHandler session = null)
    {
        ArgumentNullException.ThrowIfNull(worker);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(worker.Stopped, failStop, shutdown);
        using var close = lifetime.Token.Register(listener.Dispose);
        try
        {
            // Each loop owns at most one peer through handshake, setup and disposal.
            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => AcceptLoopAsync()));
        }
        catch(SocketException)
        {
            // Losing the accept socket retires this transport generation.
        }
        finally
        {
            listener.Dispose();
            worker.Stop();
        }

        if(!shutdown.IsCancellationRequested && !failStop.IsCancellationRequested)
            logger.Error("Experimental SV2 listener stopped. Restart the pool to create a fresh transport generation.");

        // Keep pool ownership and V1 service alive until the host requests shutdown.
        await Mining.PoolBase.WaitForShutdownAsync(shutdown);

        async Task AcceptLoopAsync()
        {
            var ct = lifetime.Token;
            try
            {
                while(!ct.IsCancellationRequested)
                {
                    using var socket = await listener.Socket.AcceptAsync(ct);
                    if(socket.RemoteEndPoint is not IPEndPoint peer || !allow(peer.Address) ||
                        !admission.TryAcquire(peer.Address, false, out var lease))
                        continue;

                    using(lease)
                    {
                        if(!clusterSlots.Wait(0))
                            continue;
                        try
                        {
                            await ServeAsync(socket, worker, peer.Address, session, ct);
                        }
                        catch(Exception ex) when(ex is IOException or SocketException or InvalidDataException or OperationCanceledException)
                        {
                            // A timeout, disconnect or invalid frame retires only this peer.
                        }
                        catch(Exception ex)
                        {
                            logger.Error("Experimental SV2 session terminated ({0})", ex.GetType().Name);
                        }
                        finally
                        {
                            clusterSlots.Release();
                        }
                    }
                }
            }
            catch(Exception ex) when(ct.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
            finally
            {
                // A failed accept retires this reservation and wakes sibling accept loops.
                await lifetime.CancelAsync();
            }
        }
    }

    private static async Task ServeAsync(Socket socket, Sv2TransportProcess worker, IPAddress peer,
        SessionHandler session, CancellationToken ct)
    {
        await using var connection = await Sv2Connection.AcceptAsync(worker, socket, startupTimeout, ct);
        using var setupDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setupDeadline.CancelAfter(startupTimeout);
        var setup = await connection.ReceiveAsync(startupTimeout, startupTimeout, setupDeadline.Token);
        if(setup.Extension != 0 || setup.Message != 0)
            return;
        if(session != null)
            await session(connection, setup, peer, ct);
        else
            await connection.SendAsync(unavailable, startupTimeout, setupDeadline.Token);
    }
}
