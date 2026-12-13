using Miningcore.Configuration;
using Miningcore.Nicehash.API;
using Miningcore.Time;
using Miningcore.VarDiff;
using System.Runtime.CompilerServices;
using Miningcore.Stratum;

namespace Miningcore.Mining;

public class ShareStats
{
    public int ValidShares { get; set; }
    public int InvalidShares { get; set; }
}

internal enum DifficultyOrigin { Automatic, Static, Device }

public class WorkerContextBase
{
    internal DifficultyOrigin PendingDifficultyOrigin { get; private set; } = DifficultyOrigin.Automatic;
    internal double? ExplicitDifficultyFloor { get; private set; }
    internal double MinimumVarDiffDifficulty => Math.Max(MinimumDifficulty, ExplicitDifficultyFloor ?? 0);

    private double? pendingDifficulty;
    // Keep the identity's hint separate from the provider's baseline: subscription can be repeated.
    private double? identityPasswordDifficulty;
    private (double Difficulty, double? Floor, VarDiffContext VarDiff, double? Pending, DifficultyOrigin Origin)? loginBaseline;
    private double? deviceDifficultyFloor;
    private string userAgent;
    private VarDiffContext varDiff;
    private double difficulty;
    private double? previousDifficulty;
    private TimeProvider assignmentTimeProvider = TimeProvider.System;
    private IssuedDifficulty assignment;
    private object assignmentSession = new();
    private long assignmentGeneration;
    private readonly object assignmentSync = new();
    private readonly AsyncLocal<ShareReceipt?> shareReceipt = new();
    private TimeSpan difficultyGrace = IssuedDifficulty.Grace;
    private bool assignmentsClosed;
    internal Miningcore.Blockchain.BitcoinBlake2b.DifficultyRequestBudget DifficultyRequests { get; private set; }
    private readonly ConditionalWeakTable<object, IssuedDifficulty> issuedDifficulties = new();
    private ConditionalWeakTable<object, JobSnapshot> jobSnapshots = new();
    private readonly Dictionary<(object Template, uint ExtraNonce), IssuedDifficulty> blobDifficulties = new();
    private sealed record JobSnapshot(IssuedDifficulty Assignment, object Job);
    internal virtual double MinimumDifficulty => 0;
    internal double WireTargetMaximumDifficulty { get; init; } = double.MaxValue;
    internal virtual double MaximumDifficulty => WireTargetMaximumDifficulty;
    internal virtual bool RequiresIntegerDifficulty => false;
    protected virtual double ValidateDifficulty(double value) => value;
    // One gate for the worker lifetime, including replacement/disabled contexts.
    // Never dispose while asynchronous assignment producers may still be waiting.
    internal SemaphoreSlim AssignmentGate { get; } = new(1, 1);

    public ShareStats Stats { get; set; }
    public VarDiffContext VarDiff
    {
        get => varDiff;
        internal set
        {
            if(!ReferenceEquals(varDiff, value))
                pendingDifficulty = null;
            varDiff = value;
        }
    }
    public DateTime Created { get; set; }
    public DateTime LastActivity { get; set; }
    // Login/subscribe publish readiness before reading the initial job. Fence that
    // subsequent snapshot as well as the earlier identity/nonce writes: a new job's
    // fan-out must either see readiness or precede the initial snapshot.
    private int isAuthorized, isSubscribed;
    public bool IsAuthorized { get => Volatile.Read(ref isAuthorized) != 0; set => Interlocked.Exchange(ref isAuthorized, value ? 1 : 0); }
    public bool IsSubscribed { get => Volatile.Read(ref isSubscribed) != 0; set => Interlocked.Exchange(ref isSubscribed, value ? 1 : 0); }

    internal void AuthorizeIdentity(string miner, string worker)
    {
        if(!IsAuthorized || Miner != miner || Worker != worker)
            DiscardLoginPolicy();
        Miner = miner;
        Worker = worker;
        IsAuthorized = true;
    }

    // Called under the assignment gate. A login before subscription may have
    // suppressed a pending retarget; it does not own the underlying port policy.
    internal void DiscardLoginPolicy()
    {
        identityPasswordDifficulty = null;
        if(!IsSubscribed && loginBaseline is { } baseline)
        {
            VarDiff = baseline.VarDiff;
            ExplicitDifficultyFloor = baseline.Floor;
            SetDifficulty(baseline.Difficulty, DifficultyOrigin.Automatic);
            pendingDifficulty = baseline.Pending;
            PendingDifficultyOrigin = baseline.Origin;
        }
        loginBaseline = null;
    }

    /// <summary>
    /// Difficulty assigned to this worker, either static or updated through VarDiffManager
    /// </summary>
    public double Difficulty { get => difficulty; set => SetDifficulty(value); }

    private double ValidateAssignment(double value)
    {
        if(!double.IsFinite(value) || value <= 0)
            throw new ArgumentOutOfRangeException(nameof(value), "Difficulty must be finite and positive");
        if(value > WireTargetMaximumDifficulty)
            throw new ArgumentOutOfRangeException(nameof(value), "Difficulty requires a zero share target");
        return ValidateDifficulty(value);
    }

    /// <summary>
    /// Legacy diagnostic metadata. Never used to authorize or credit a share.
    /// </summary>
    public double? PreviousDifficulty
    {
        get => previousDifficulty;
        set => previousDifficulty = value.HasValue ? ValidateDifficulty(value.Value) : null;
    }

    /// <summary>
    /// Usually a wallet address
    /// </summary>
    public virtual string Miner { get; set; }

    /// <summary>
    /// Arbitrary worker identififer for miners using multiple rigs
    /// </summary>
    public virtual string Worker { get; set; }

    /// <summary>
    /// UserAgent reported by Stratum
    /// </summary>
    public string UserAgent
    {
        get => userAgent;
        set
        {
            userAgent = value;

            IsNicehash = IsNicehashAgent(userAgent);
        }
    }

    public bool IsNicehash { get; private set; }

    internal static bool IsNicehashAgent(string agent) =>
        agent?.Contains(NicehashConstants.NicehashUA, StringComparison.OrdinalIgnoreCase) == true;

    public virtual void Init(double difficulty, VarDiffConfig varDiffConfig, IMasterClock clock, TimeProvider timeProvider = null,
        int difficultyGraceSeconds = 30)
    {
        if(difficultyGraceSeconds is < 0 or > 300)
            throw new ArgumentOutOfRangeException(nameof(difficultyGraceSeconds));
        difficulty = ValidateAssignment(difficulty);
        if(varDiffConfig?.MinDiff > WireTargetMaximumDifficulty)
            throw new ArgumentOutOfRangeException(nameof(varDiffConfig), "VarDiff minimum requires a zero share target");
        assignmentTimeProvider = timeProvider ?? TimeProvider.System;
        difficultyGrace = TimeSpan.FromSeconds(difficultyGraceSeconds);
        assignmentsClosed = false;
        DifficultyRequests = new(assignmentTimeProvider);
        assignmentSession = new();
        assignment = new IssuedDifficulty(difficulty, assignmentTimeProvider, assignmentSession, difficultyGrace);
        assignmentGeneration = 0;
        previousDifficulty = null;
        jobSnapshots = new();
        blobDifficulties.Clear();
        pendingDifficulty = null;
        this.difficulty = difficulty;
        ExplicitDifficultyFloor = null;
        identityPasswordDifficulty = null;
        loginBaseline = null;
        deviceDifficultyFloor = null;
        PendingDifficultyOrigin = DifficultyOrigin.Automatic;
        LastActivity = clock.Now;
        Created = clock.Now;
        Stats = new ShareStats();

        VarDiff = varDiffConfig == null ? null : new VarDiffContext(timeProvider)
        {
            Config = varDiffConfig
        };
    }

    public void EnqueueNewDifficulty(double difficulty) => EnqueueNewDifficulty(difficulty, DifficultyOrigin.Automatic);

    internal void EnqueueNewDifficulty(double difficulty, DifficultyOrigin origin)
    {
        difficulty = ValidateAssignment(difficulty);
        pendingDifficulty = ValidateAssignment(origin == DifficultyOrigin.Automatic
            ? Math.Max(difficulty, ExplicitDifficultyFloor ?? 0) : difficulty);
        PendingDifficultyOrigin = origin;
    }

    internal void DiscardPendingDifficulty() => pendingDifficulty = null;

    public bool HasPendingDifficulty => pendingDifficulty.HasValue;
    // Read only while owning the assignment gate, like ApplyPendingDifficulty.
    internal double? PendingDifficulty => pendingDifficulty;

    internal Action BeforeApplyPendingDifficulty { get; set; }
    internal Action AfterApplyPendingDifficulty { get; set; }

    // Scoped to the synchronous policy callbacks under the worker's assignment gate.
    // Never retain the template, or carry its ceiling into the next assignment.
    internal double? SelectedCandidateLimit { get; private set; }

    internal bool ApplyPendingDifficultyForJob(object template)
    {
        var limit = CandidateShareCredit.Limit(template);
        var previous = SelectedCandidateLimit;
        try
        {
            SelectedCandidateLimit = limit;
            if(BeforeApplyPendingDifficulty == null)
                CandidateShareCredit.BoundAutomaticAssignment(this, limit);
            return ApplyPendingDifficulty();
        }
        finally { SelectedCandidateLimit = previous; }
    }

    public virtual bool ApplyPendingDifficulty()
    {
        BeforeApplyPendingDifficulty?.Invoke();
        if(pendingDifficulty.HasValue)
        {
            SetDifficulty(pendingDifficulty.Value, PendingDifficultyOrigin);
            pendingDifficulty = null;
            AfterApplyPendingDifficulty?.Invoke();

            return true;
        }

        AfterApplyPendingDifficulty?.Invoke();
        return false;
    }

    public void SetDifficulty(double difficulty) => SetDifficulty(difficulty, DifficultyOrigin.Automatic);

    internal bool TryApplyPasswordDifficulty(double? requested)
    {
        if(requested is not { } value || !double.IsFinite(value) || value <= 0 ||
            value < Math.Max(MinimumDifficulty, deviceDifficultyFloor ?? 0) || value > MaximumDifficulty ||
            (RequiresIntegerDifficulty && value != Math.Truncate(value)))
            return false;

        // A later subscription can replace either the port baseline or the provider's
        // minimum. Keep the identity's input independently, without lowering today's floor.
        identityPasswordDifficulty = Math.Max(value, identityPasswordDifficulty ?? 0);
        if(value < MinimumVarDiffDifficulty || VarDiff != null && value < VarDiff.Config.MinDiff)
            return false;

        if(VarDiff == null && value <= Difficulty)
            return false; // No wire or assignment change against the current baseline.

        if(!IsSubscribed)
            loginBaseline ??= (Difficulty, ExplicitDifficultyFloor, VarDiff, pendingDifficulty, PendingDifficultyOrigin);
        VarDiff = null;
        SetDifficulty(value, DifficultyOrigin.Static);
        return true;
    }

    // Both halves of this negotiation run under the assignment gate; the provider lookup does not.
    internal void CompleteSubscriptionDifficulty(double? providerMinimum)
    {
        if(!IsAuthorized)
            DiscardLoginPolicy();
        loginBaseline = null;
        if(providerMinimum is not { } minimum)
            return;

        minimum = Math.Max(ValidateAssignment(minimum), deviceDifficultyFloor ?? 0);
        VarDiff = null;
        SetDifficulty(IsAuthorized && identityPasswordDifficulty is { } password ? Math.Max(minimum, password) : minimum, DifficultyOrigin.Static);
    }

    internal void SetDifficulty(double difficulty, DifficultyOrigin origin)
    {
        difficulty = ValidateAssignment(difficulty);
        difficulty = ValidateAssignment(origin == DifficultyOrigin.Automatic
            ? Math.Max(difficulty, ExplicitDifficultyFloor ?? 0) : difficulty);
        lock(assignmentSync)
        {
            // Record provenance even for a no-op: accepting a device floor can
            // constrain future automatic assignments without retiring current work.
            pendingDifficulty = null;
            if(origin is DifficultyOrigin.Static or DifficultyOrigin.Device)
            {
                ExplicitDifficultyFloor = difficulty;
                if(origin == DifficultyOrigin.Device)
                {
                    if(!IsSubscribed && loginBaseline is { } baseline)
                        VarDiff = baseline.VarDiff;
                    loginBaseline = null;
                    identityPasswordDifficulty = null;
                    deviceDifficultyFloor = difficulty;
                }
            }
            if(difficulty == Difficulty)
                return;
            var nextGeneration = checked(assignmentGeneration + 1);
            assignment?.Retire();
            assignment = new IssuedDifficulty(difficulty, assignmentTimeProvider, assignmentSession, difficultyGrace);
            assignmentGeneration = nextGeneration;
            previousDifficulty = Difficulty;
            this.difficulty = difficulty;
        }
    }

    // Call under the worker assignment gate, before registry insertion/publication.
    // Shallow job copies deliberately retain the template's duplicate-proof set.
    internal T JobForDifficulty<T>(T template, Func<T, string, T> copy, string jobId,
        Func<string> nextJobId = null, bool preserveId = false, bool workerCopy = false) where T : class
    {
        ArgumentNullException.ThrowIfNull(template);
        CandidateShareCredit.Prepare(template);
        lock(assignmentSync)
        {
            assignment ??= new IssuedDifficulty(ValidateAssignment(Difficulty), assignmentTimeProvider, assignmentSession, difficultyGrace);
            if(jobSnapshots.TryGetValue(template, out var cached) && ReferenceEquals(cached.Assignment, assignment))
                return (T) cached.Job;
            // Fresh templates retain their native ID. Only reissues need another
            // ID, allocated from the same manager counter as template IDs.
            var id = cached == null || preserveId ? jobId :
                (nextJobId?.Invoke() ?? $"{jobId}-d{assignmentGeneration:x}");
            var job = !workerCopy && cached == null && !issuedDifficulties.TryGetValue(template, out _) ? template : copy(template, id);
            CandidateShareCredit.Copy(template, job);
            issuedDifficulties.Add(job, assignment);
            jobSnapshots.Remove(template);
            jobSnapshots.Add(template, new JobSnapshot(assignment, job));
            return job;
        }
    }

    internal IssuedDifficulty RegisterBlobDifficulty(object template, uint extraNonce)
    {
        CandidateShareCredit.Prepare(template);
        lock(assignmentSync)
        {
            assignment ??= new IssuedDifficulty(ValidateAssignment(Difficulty), assignmentTimeProvider, assignmentSession, difficultyGrace);
            if(blobDifficulties.TryGetValue((template, extraNonce), out var prior))
                return prior;
            blobDifficulties.Add((template, extraNonce), assignment);
            return assignment;
        }
    }

    // A buffered frame may outlive eviction from the live blob registry. Never
    // substitute the current assignment or let proof strength choose the epoch.
    private protected double ValidateReceivedDifficulty(IssuedDifficulty issued, double proof, bool candidate, object template)
    {
        lock(assignmentSync)
        {
            if(assignmentsClosed || !ReferenceEquals(issued.Session, assignmentSession) ||
                !issued.TryValidate(proof, candidate, out var credit, shareReceipt.Value))
                throw new StratumException(StratumError.LowDifficultyShare, "low difficulty or expired assignment");
            return candidate ? CandidateShareCredit.Cap(credit, CandidateShareCredit.Limit(template)) : credit;
        }
    }

    internal void ForgetBlobDifficulty(object template, uint extraNonce)
    {
        lock(assignmentSync)
            blobDifficulties.Remove((template, extraNonce));
    }

    internal bool TryValidateShareDifficulty(double proofDifficulty, bool blockCandidate, object job, out double credit)
    {
        IssuedDifficulty issued;
        lock(assignmentSync)
        {
            credit = Difficulty;
            if(assignmentsClosed)
                return false;
            if(job is ValueTuple<object, uint> blob)
                blobDifficulties.TryGetValue(blob, out issued);
            else
                issuedDifficulties.TryGetValue(job, out issued);
            if(shareReceipt.Value is { } receipt && (!ReferenceEquals(receipt.Clock, assignmentTimeProvider) ||
                receipt.Timestamp > assignmentTimeProvider.GetTimestamp()))
                return false;
            // Compatibility for direct job validators/custom callers without issuance
            // metadata: current target only. PreviousDifficulty/UTC never authorize work.
            if(issued != null && !ReferenceEquals(issued.Session, assignmentSession))
                return false;
            issued ??= assignment ?? new IssuedDifficulty(Difficulty, assignmentTimeProvider, assignmentSession, difficultyGrace);
            var accepted = issued.TryValidate(proofDifficulty, blockCandidate, out credit, shareReceipt.Value);
            // Retired work may still satisfy the currently issued target. This never
            // grants old easier credit after expiry, or revives another session.
            accepted = accepted || assignment != null && assignment.TryValidate(proofDifficulty, blockCandidate, out credit, shareReceipt.Value);
            if(accepted && blockCandidate)
                credit = CandidateShareCredit.Cap(credit, CandidateShareCredit.Limit(job));
            return accepted;
        }
    }

    internal virtual ShareReceipt CaptureShareReceipt() => new(assignmentTimeProvider, assignmentTimeProvider.GetTimestamp());
    internal ShareReceipt? TransportShareReceipt => shareReceipt.Value;

    internal IDisposable UseShareReceipt(ShareReceipt receipt)
    {
        var previous = shareReceipt.Value;
        shareReceipt.Value = receipt;
        return System.Reactive.Disposables.Disposable.Create(() => shareReceipt.Value = previous);
    }

    internal void CloseDifficultyAssignments()
    {
        lock(assignmentSync)
        {
            assignmentsClosed = true;
            IsAuthorized = false;
            pendingDifficulty = null;
            jobSnapshots = new();
            blobDifficulties.Clear();
        }
    }

    internal double ValidateShareDifficulty(double proofDifficulty, bool blockCandidate, object job)
    {
        if(!TryValidateShareDifficulty(proofDifficulty, blockCandidate, job, out var credit))
            throw new StratumException(StratumError.LowDifficultyShare, $"low difficulty or expired assignment ({proofDifficulty})");
        return credit;
    }

}
