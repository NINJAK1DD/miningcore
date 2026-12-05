using System.Net;
using System.Net.Sockets;
using Miningcore;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Beam;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Newtonsoft.Json;

// Child of the disposable PostgreSQL fixture; the parent withholds the node
// reply and terminates this process as soon as the solution frame is observed.
internal static class BeamIntentProbe
{
    internal static async Task<int> RunAsync(int port, string directory)
    {
        var share = JsonConvert.DeserializeObject<Share>(Environment.GetEnvironmentVariable("MININGCORE_TEST_BEAM_RECEIPT"));
        var factory = new PgConnectionFactory(Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES"));
        var mapper = AutoMapperFactory.CreateMapper();
        var bus = new MessageBus();
        using var recorder = new ShareRecorder(factory, mapper, new JsonSerializerSettings(), new ShareRepository(mapper),
            new BlockRepository(mapper), new ClusterConfig { Pools = [new PoolConfig { Id = share.PoolId, Template = new BeamCoinTemplate() }],
                ShareRecoveryFile = Path.Combine(directory,"recovery.txt") }, bus);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await recorder.StartAsync(stop.Token);
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback,port,stop.Token);
        using var session = new BeamDaemonSession(socket);
        var job = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = session.RunAsync(new { method = "login", id = "login" }, _ => job.TrySetResult(), stop.Token);
        await job.Task.WaitAsync(stop.Token);
        var nonce = share.BlockHash[BeamConstants.SolutionSize..];
        var solution = share.BlockHash[..BeamConstants.SolutionSize];
        if(share.BlockOnly)
            await session.SubmitLateAsync("work", nonce, solution, TimeSpan.FromSeconds(40), new object(), () => true, () => true, bus, share);
        else
            await session.SubmitCurrentAsync("work", nonce, solution, TimeSpan.FromSeconds(40), new object(), () => true, bus, share);
        session.Dispose();
        await reader;
        return 1; // Parent should have killed the process before any outcome.
    }
}
