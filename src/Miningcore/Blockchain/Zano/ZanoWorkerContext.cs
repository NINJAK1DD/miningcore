using System.Collections.Generic;
using Miningcore.Mining;
using Miningcore.Stratum;

namespace Miningcore.Blockchain.Zano;

public class ZanoWorkerContext : WorkerContextBase
{
    internal override double MinimumDifficulty => Cryptonote.CryptonoteDifficulty.Minimum;
    internal override double MaximumDifficulty => Cryptonote.CryptonoteDifficulty.FullTargetMaximum;
    protected override double ValidateDifficulty(double value) => Cryptonote.CryptonoteDifficulty.Validate(value, MaximumDifficulty);
    /// <summary>
    /// Usually a wallet address
    /// NOTE: May include paymentid (seperated by a dot .)
    /// </summary>
    public override string Miner { get; set; }

    /// <summary>
    /// Arbitrary worker identififer for miners using multiple rigs
    /// </summary>
    public override string Worker { get; set; }

    /// <summary>
    /// Stratum protocol version
    /// </summary>
    public int ProtocolVersion { get; set; }

    /// <summary>
    /// Current N job(s) assigned to this worker
    /// </summary>
    public Queue<ZanoWorkerJob> validJobs { get; private set; } = new();

    // A Zano wire ID is a mining header, not a difficulty epoch. Keep the
    // publication window that existed at transport receipt, even across a
    // subsequent retarget, repeated polls or eviction while the frame waits.
    private sealed record Binding(ZanoWorkerJob Job, IssuedDifficulty Assignment, IssuedDifficulty Previous);
    private Binding[] published = [];
    private readonly object publication = new();

    internal override ShareReceipt CaptureShareReceipt()
    {
        lock(publication)
            return base.CaptureShareReceipt() with { JobWindow = published };
    }

    private Binding[] Received => TransportShareReceipt?.JobWindow as Binding[] ?? Volatile.Read(ref published);

    public virtual void AddJob(ZanoWorkerJob job, int maxActiveJobs) =>
        Publish(job, maxActiveJobs, () => Task.CompletedTask);

    // StratumConnection.SendAsync admits synchronously or throws. Never hold
    // this lock over a socket write. A receipt sees either the prior window
    // or the admitted job, never a prepared job waiting for queue space.
    internal void Publish(ZanoWorkerJob job, int maxActiveJobs, Func<Task> enqueue)
    {
        lock(publication)
        {
            if(validJobs.Contains(job)) return;
            var issued = RegisterBlobDifficulty(job.DifficultyTemplate, job.ExtraNonce);
            var prior = published;
            var next = new Binding[Math.Min(prior.Length + 1, Math.Max(1, maxActiveJobs))];
            var last = prior.FirstOrDefault(b => ReferenceEquals(b.Job.DifficultyTemplate, job.DifficultyTemplate));
            var previous = last?.Assignment == issued ? last.Previous : last?.Assignment;
            next[0] = new Binding(job, issued, previous);
            Array.Copy(prior, 0, next, 1, next.Length - 1);
            try
            {
                if(!enqueue().IsCompletedSuccessfully)
                    throw new InvalidOperationException("Zano work requires synchronous queue admission");
            }
            catch
            {
                ForgetBlobDifficulty(job.DifficultyTemplate, job.ExtraNonce);
                throw;
            }
            validJobs.Enqueue(job);
            while(validJobs.Count > next.Length)
            {
                var expired = validJobs.Dequeue();
                ForgetBlobDifficulty(expired.DifficultyTemplate, expired.ExtraNonce);
            }
            Volatile.Write(ref published, next);
        }
    }

    public ZanoWorkerJob GetJob(string jobId) =>
        Array.Find(Received, entry => entry.Job.Id == jobId)?.Job;

    internal double ValidateHeaderDifficulty(ZanoJob template, uint extraNonce, double proof, bool candidate)
    {
        var window = Received;
        var binding = Array.Find(window, entry => ReferenceEquals(entry.Job.DifficultyTemplate, template) &&
            entry.Job.ExtraNonce == extraNonce);
        // An accepted buffered share can itself trigger another retarget.
        // Check the bounded prior epochs ONLY for ban attribution, never credit.
        if(binding != null && !candidate && proof / binding.Assignment.Difficulty < 0.99)
        {
            foreach(var prior in window)
                if(ReferenceEquals(prior.Job.DifficultyTemplate, template) && prior.Previous is { } previous &&
                    ReferenceEquals(previous.Session, binding.Assignment.Session) &&
                    previous.TryValidate(proof, false, out _, TransportShareReceipt))
                    throw new StratumException(StratumError.JobNotFound, "stale difficulty assignment");
        }
        if(binding != null)
            return ValidateReceivedDifficulty(binding.Assignment, proof, candidate, template);
        // Direct verifier callers do not have a transport or a published job.
        if(TransportShareReceipt == null && Volatile.Read(ref published).Length == 0)
            return ValidateShareDifficulty(proof, candidate, ((object) template, extraNonce));
        throw new StratumException(StratumError.JobNotFound, "invalid jobid");
    }
}
