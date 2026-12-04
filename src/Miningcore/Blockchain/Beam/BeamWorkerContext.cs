using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Linq;
using Miningcore.Mining;
using Miningcore.Configuration;
using Miningcore.Time;

namespace Miningcore.Blockchain.Beam;

public class BeamWorkerContext : WorkerContextBase
{
    internal override double MinimumDifficulty => VarDiff == null ? 1 : BeamUtils.CeilingDifficulty(VarDiff.Config.MinDiff);
    internal override double MaximumDifficulty => BeamUtils.MaximumDifficulty;

    // Work validation and credit retain the exact difficulty advertised on the wire.
    protected override double ValidateDifficulty(double value) => BeamUtils.UnpackedDifficulty(BeamUtils.PackedDifficulty(value));

    public override void Init(double difficulty, VarDiffConfig varDiffConfig, IMasterClock clock, TimeProvider timeProvider = null,
        int difficultyGraceSeconds = 30)
    {
        // Raise a valid seed, never turn an invalid wire value into a valid assignment.
        if(varDiffConfig != null && BeamUtils.IsInRange(difficulty))
            difficulty = Math.Max(difficulty, BeamUtils.CeilingDifficulty(varDiffConfig.MinDiff));
        base.Init(difficulty, varDiffConfig, clock, timeProvider, difficultyGraceSeconds);
    }

    /// <summary>
    /// Usually a wallet address
    /// </summary>
    public override string Miner { get; set; }

    /// <summary>
    /// Arbitrary worker identififer for miners using multiple rigs
    /// </summary>
    public override string Worker { get; set; }

    /// <summary>
    /// Unique value assigned per worker
    /// </summary>
    public string ExtraNonce1 { get; set; }
    internal string AnnouncedPrefix { get; set; }
    // Request dispatch is serial per miner. A capacity refusal validates physical work
    // but does not reserve its digest; never let replays inflate the sampling rate.
    private long sampledCapacityHeight;
    internal bool TrySampleCapacity(long height)
    {
        if(height <= sampledCapacityHeight) return false;
        sampledCapacityHeight = height;
        return true;
    }

    /// <summary>
    /// Current N job(s) assigned to this worker
    /// </summary>
    public Queue<BeamJob> validJobs { get; private set; } = new();
    private BeamJob[] issuedWindow = [];
    private readonly Queue<string> recentlyExpired = new();

    internal override ShareReceipt CaptureShareReceipt()
    {
        // The socket reader must not wait behind publication to timestamp a frame.
        var window = Volatile.Read(ref issuedWindow);
        return base.CaptureShareReceipt() with { JobWindow = window };
    }

    internal BeamJob GetReceivedJob(string id) => TransportShareReceipt?.JobWindow is BeamJob[] window
        ? Array.FindLast(window, x => x.JobId == id) : GetJob(id);

    internal bool RecentlyExpired(string id) => recentlyExpired.Contains(id);

    public virtual void AddJob(BeamJob job, int maxActiveJobs)
    {
        lock(this)
        {
            if(validJobs.Contains(job)) return;
            validJobs.Enqueue(job);
            while(validJobs.Count > Math.Max(1, maxActiveJobs))
            {
                recentlyExpired.Enqueue(validJobs.Dequeue().JobId);
                if(recentlyExpired.Count > 64) recentlyExpired.Dequeue();
            }
            // Buffered reads retain this immutable window, not continued admission
            // to evicted jobs for frames arriving after the retarget.
            Volatile.Write(ref issuedWindow, validJobs.ToArray());
        }
    }

    public BeamJob GetJob(string jobId)
    {
        return validJobs.ToArray().LastOrDefault(x => x.JobId == jobId);
    }
}
