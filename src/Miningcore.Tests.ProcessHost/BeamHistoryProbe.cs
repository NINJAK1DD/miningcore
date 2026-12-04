using System.Diagnostics;
using System.Security.Cryptography;
using Miningcore.Blockchain.Beam;

// Local microbenchmark of the synchronized index, not network or PoW throughput.
internal static class BeamHistoryProbe
{
    internal static int Run()
    {
        const int slots = 4096, samples = 65536, threads = 4;
        var keys = Enumerable.Range(0, slots * 3)
            .Select(i => Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i)))).ToArray();
        // Warm both paths before measuring; reverse the order on the second pass.
        foreach(var (overflow, report) in new[] { (false,false), (true,false),
            (false,true), (true,true), (true,true), (false,true) })
        {
            using var history = new BeamProofHistory(slots);
            var oldPuzzle = BeamProofHistory.Input(2, "00");
            var live = BeamProofHistory.Input(2, "01");
            var old = history.Observe(1, oldPuzzle);
            history.Check(old, oldPuzzle, keys[0], true);
            for(ulong h = 2; h <= 8; h++)
            {
                var p = BeamProofHistory.Input(2, h.ToString("x2"));
                var r = history.Observe(h, p);
                for(var i=0; i<slots; i++)
                    history.Check(r, p, h + keys[i], true, false, (i % 16).ToString());
            }
            var round = history.Observe(9, live);
            for(var i = 0; i < slots * (overflow ? 2 : 1); i++)
                if(history.Check(round, live, keys[i], true, i >= slots, (i % 16).ToString()) != BeamConstants.BeamRpcShareAccepted)
                    return 1;
            var latency = new long[samples];
            var total = Stopwatch.StartNew();
            Parallel.For(0, threads, worker =>
            {
                for(var i = worker; i < samples; i += threads)
                {
                    var hit = i % 2 == 0;
                    var key = keys[i % slots + (hit ? (overflow ? slots : 0) : 2 * slots)];
                    var start = Stopwatch.GetTimestamp();
                    var result = history.Check(round, live, key, false);
                    latency[i] = Stopwatch.GetTimestamp() - start;
                    if(result != (hit ? BeamConstants.BeamRpcDuplicateShare : BeamConstants.BeamRpcShareAccepted))
                        throw new InvalidOperationException("Incorrect history lookup");
                }
            });
            total.Stop();
            Array.Sort(latency);
            if(report) Console.WriteLine(FormattableString.Invariant($"active_heights=8 managed_heap_bytes={GC.GetTotalMemory(true)} overflow={overflow} probes/s={samples / total.Elapsed.TotalSeconds:F0} p99_us={latency[samples * 99 / 100] * 1e6 / Stopwatch.Frequency:F2}"));
        }
        return 0;
    }
}
