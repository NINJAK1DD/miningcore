using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Mining;
using Miningcore.Configuration;
using Miningcore.Time;
using Miningcore.VarDiff;
using NBitcoin;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinWorkerContext : WorkerContextBase
{
    internal sealed record DirectPayoutAuthorization(string Address,
        IDestination Destination, long Generation);

    private DirectPayoutAuthorization directPayoutAuthorization;
    private long directPayoutGeneration;
    private readonly SemaphoreSlim directPayoutOperationGate = new(1, 1);
    private long acceptedProofSequence;
    private bool jobsClosed;
    private int duplicateSubscribeWarning;
    internal double? AnnouncedDifficulty { get; set; }
    // Owned by the assignment gate, including authorization with a deferred clean job.
    internal bool MergedDifficultyAwaitingWork { get; set; }
    internal double? CandidateCreditWarning { get; set; }
    internal double? NegotiatedMinimumDifficulty { get; private set; }
    // Handshake-only input, not a negotiated floor. A later explicit difficulty
    // negotiation supersedes it and subscription consumes it exactly once.
    internal double? PreSubscriptionPasswordDifficulty { get; set; }
    // Assignment-gate owned. Save the effective port/device policy once, before
    // the first eager password override, not the result of a same-identity retry.
    private (double Difficulty, VarDiffContext VarDiff)? beforePassword;
    internal void RememberPasswordBaseline() => beforePassword ??= (Difficulty, VarDiff);

    internal void FinishPasswordNegotiation()
    {
        beforePassword = null;
        PreSubscriptionPasswordDifficulty = null;
    }

    internal void RestorePasswordBaseline()
    {
        if(beforePassword is { } baseline)
        {
            VarDiff = baseline.VarDiff;
            SetDifficulty(baseline.Difficulty);
        }
        FinishPasswordNegotiation();
    }
    private double shareMultiplier = 1;
    private Func<double, double> difficultyValidator;
    internal override double MinimumDifficulty => NegotiatedMinimumDifficulty ?? 0;
    internal override double MaximumDifficulty => Math.Min(double.MaxValue, (double) BitcoinConstants.Diff1 * shareMultiplier);

    internal void ConfigureDifficultyPolicy(double multiplier, Func<double, double> validator = null)
    {
        if(!double.IsFinite(multiplier) || multiplier <= 0)
            throw new ArgumentOutOfRangeException(nameof(multiplier));
        shareMultiplier = multiplier;
        difficultyValidator = validator;
    }

    internal double ValidateRequestedDifficulty(double value)
    {
        if(!TryValidateRequestedDifficulty(value, out var validated))
            throw new ArgumentOutOfRangeException(nameof(value), "Difficulty produces an unrepresentable target or credit");
        return validated;
    }

    internal bool TryValidateRequestedDifficulty(double value, out double validated)
    {
        validated = 0;
        var normalized = value / shareMultiplier;
        if(!double.IsFinite(value) || value <= 0 || !double.IsFinite(normalized) ||
            normalized <= 0 || normalized > (double) BitcoinConstants.Diff1)
            return false;
        // Specialized target encoders may enforce additional network constraints.
        try { validated = difficultyValidator?.Invoke(value) ?? value; }
        catch(ArgumentOutOfRangeException) { return false; }
        return true;
    }

    // Trusted producers (including NiceHash and VarDiff) are clamped to the
    // device floor; their requested value can differ from the effective assignment.
    protected override double ValidateDifficulty(double value) =>
        Math.Max(ValidateRequestedDifficulty(value), MinimumDifficulty);

    internal void SetMinimumDifficulty(double value)
    {
        value = ValidateRequestedDifficulty(value);
        RestorePasswordBaseline();
        NegotiatedMinimumDifficulty = value;
        if(VarDiff != null && value <= Difficulty)
            SetDifficulty(Difficulty); // Keep dynamic retargeting; discard stale pending work.
        else
        {
            VarDiff = null;
            SetDifficulty(value);
        }
    }

    public override bool ApplyPendingDifficulty()
    {
        var previous = Difficulty;
        return base.ApplyPendingDifficulty() && Difficulty != previous;
    }

    public override void Init(double difficulty, VarDiffConfig varDiffConfig, IMasterClock clock,
        TimeProvider timeProvider = null, int difficultyGraceSeconds = 30)
    {
        NegotiatedMinimumDifficulty = null;
        FinishPasswordNegotiation();
        AnnouncedDifficulty = null;
        CandidateCreditWarning = null;
        base.Init(difficulty, varDiffConfig, clock, timeProvider, difficultyGraceSeconds);
    }

    // One recoverable duplicate per TCP session. Authorization, shares and
    // difficulty changes must never reset this allowance.
    internal bool TryWarnDuplicateSubscribe() =>
        Interlocked.Exchange(ref duplicateSubscribeWarning, 1) == 0;

    // Requests are serial per connection. Managers mark this immediately after
    // proof validation, before accounting, candidate submission or observers run.
    internal long AcceptedProofSequence => Interlocked.Read(ref acceptedProofSequence);
    internal void MarkProofAccepted() => Interlocked.Increment(ref acceptedProofSequence);

    internal void CloseJobs()
    {
        lock(this)
        {
            jobsClosed = true;
            validJobs.Clear();
            LastAssignedJob = null;
        }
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
    /// Current stratum session / connection id
    /// </summary>
    public string SessionId { get; set; }

    /// <summary>
    /// Unique value assigned per worker
    /// </summary>
    public string ExtraNonce1 { get; set; }

    /// <summary>
    /// Mask for version-rolling (Overt ASIC-Boost)
    /// </summary>
    public uint? VersionRollingMask { get; internal set; }

    /// <summary>
    /// Immutable destination snapshot established by successful direct-SOLO
    /// authorization. Existing jobs retain their own copy.
    /// </summary>
    public IDestination DirectPayoutDestination =>
        GetDirectPayoutAuthorization()?.Destination;
    public string DirectPayoutAddress =>
        GetDirectPayoutAuthorization()?.Address;

    internal DirectPayoutAuthorization GetDirectPayoutAuthorization()
    {
        lock(this)
            return directPayoutAuthorization;
    }

    internal DirectPayoutAuthorization SetDirectPayoutAuthorization(
        string address, IDestination destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        ArgumentNullException.ThrowIfNull(destination);

        lock(this)
        {
            directPayoutGeneration = checked(directPayoutGeneration + 1);
            validJobs.Clear();
            LastAssignedJob = null;
            directPayoutAuthorization = new(address, destination,
                directPayoutGeneration);
            return directPayoutAuthorization;
        }
    }

    internal async Task<DirectPayoutAuthorization>
        SetDirectPayoutAuthorizationAsync(string address,
            IDestination destination, CancellationToken ct)
    {
        await directPayoutOperationGate.WaitAsync(ct);
        try
        {
            return SetDirectPayoutAuthorization(address, destination);
        }
        finally
        {
            directPayoutOperationGate.Release();
        }
    }

    internal Task EnterDirectPayoutSubmissionAsync(CancellationToken ct) =>
        directPayoutOperationGate.WaitAsync(ct);

    internal void ExitDirectPayoutSubmission() =>
        directPayoutOperationGate.Release();

    /// <summary>
    /// Current N job(s) assigned to this worker
    /// </summary>
    public Queue<BitcoinJob> validJobs { get; private set; } = new();

    // Protected by the registry lock. A reissue can reuse an existing queue entry,
    // so the last insertion is not necessarily the last assignment.
    internal BitcoinJob LastAssignedJob { get; private set; }

    // The assignment gate serializes producers, but submissions may read jobs
    // while the two VarDiff messages are in flight. Keep one prior slot until
    // the replacement is published, or terminal cleanup closes the registry.
    private bool publishingMergedRetarget;
    internal void BeginMergedRetarget() { lock(this) publishingMergedRetarget=true; }
    internal void EndMergedRetarget(int limit)
    {
        lock(this)
        {
            publishingMergedRetarget=false;
            while(validJobs.Count>limit) validJobs.Dequeue();
        }
    }

    /// <summary>Registers non-direct work and returns its wire clean flag relative to the last job issued to this miner.</summary>
    public bool AddJobAndGetCleanFlag(BitcoinJob job, int maxActiveJobs, bool forceClean)
    {
        ArgumentNullException.ThrowIfNull(job);
        lock(this)
        {
            var clean = forceClean || job.RequiresCleanJobsAfter(LastAssignedJob);
            AddJob(job, maxActiveJobs);
            return clean;
        }
    }

    /// <summary>Adds work to an open worker registry.</summary>
    /// <exception cref="BitcoinJobRegistryClosedException">
    /// The registry is permanently closed; stop assigning work to this worker.
    /// </exception>
    public virtual void AddJob(BitcoinJob job, int maxActiveJobs)
    {
        ArgumentNullException.ThrowIfNull(job);

        lock(this)
            AddJobCore(job, maxActiveJobs);
    }

    /// <summary>Adds work only if its payout authorization is still current.</summary>
    /// <returns>
    /// True if added; false if authorization is absent or its generation changed.
    /// Only a false result permits rebuilding from a new authorization snapshot.
    /// </returns>
    /// <exception cref="BitcoinJobRegistryClosedException">
    /// The registry is permanently closed. This takes precedence over an
    /// authorization mismatch and must not trigger a rebuild.
    /// </exception>
    internal bool TryAddDirectJob(BitcoinJob job, int maxActiveJobs) =>
        TryAddDirectJob(job, maxActiveJobs, out _);

    internal bool TryAddDirectJob(BitcoinJob job, int maxActiveJobs, out bool clean)
    {
        ArgumentNullException.ThrowIfNull(job);
        clean = false;

        lock(this)
        {
            // A terminal refusal must not look like an authorization race:
            // callers may rebuild only when a live session changed destination.
            if(jobsClosed)
                throw new BitcoinJobRegistryClosedException();

            if(directPayoutAuthorization == null ||
               job.DirectPayoutGeneration !=
               directPayoutAuthorization.Generation)
                return false;

            clean = job.RequiresCleanJobsAfter(LastAssignedJob);
            AddJobCore(job, maxActiveJobs);
            return true;
        }
    }

    private void AddJobCore(BitcoinJob job, int maxActiveJobs)
    {
        if(jobsClosed)
            throw new BitcoinJobRegistryClosedException();

        if(!validJobs.Contains(job))
            validJobs.Enqueue(job);

        while(validJobs.Count > (long)maxActiveJobs + (publishingMergedRetarget ? 1 : 0))
            validJobs.Dequeue();
        LastAssignedJob = job;
    }

    public BitcoinJob GetJob(string jobId)
    {
        lock(this)
        {
            var job = validJobs.ToArray().FirstOrDefault(x =>
                x.JobId == jobId);

            if(job?.DirectPayoutGeneration is { } generation &&
               (directPayoutAuthorization == null || generation !=
                   directPayoutAuthorization.Generation))
                return null;

            return job;
        }
    }

    /// <summary>
    /// Retained for downstream compatibility: clears existing work without
    /// closing an open registry or reopening a permanently closed registry.
    /// Pool implementations must use CloseJobs for terminal session cleanup.
    /// </summary>
    public void ClearJobs()
    {
        lock(this)
        {
            validJobs.Clear();
            LastAssignedJob = null;
        }
    }
}
