using ProtoBuf;

namespace Miningcore.Blockchain;

public enum ShareAccountingRole
{
    None = 0,
    Single = 1,
    Parent = 2,
    Auxiliary = 3,
}

[ProtoContract]
public class Share
{
    private Task persistenceAdmission;

    // Receiver-owned provenance, never accepted from the wire.
    [ProtoIgnore]
    internal bool IsRelayed { get; set; }

    // The recorder owns an immutable snapshot, not the later node-result projection.
    internal bool BeamReceiptPublished { get; set; }
    internal bool BeamOriginReceipt { get; set; }
    // Process-local readiness witness. Never accept this value from a miner or a journal.
    internal string BeamIntakeOrigin { get; set; }
    internal Action ReleaseUnadmittedBeamProof;
    internal Func<bool?,Task> RecordBeamOutcome { get; set; }
    internal string ImportedRecordDigest { get; set; }
    // Private recovery record, not a Stratum or protobuf field. An outcome is
    // applied to a previous reservation only; it is never new share weight.
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    internal bool? BeamJournalOutcome { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    internal string RecoveryOriginLedger { get; set; }
    // Private journal obligation only; never inferred from an import destination.
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    internal bool RequiresMergedLedger { get; set; }
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    internal bool SoloMergedOutcome { get; set; }
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    internal bool RefusedRelayReceipt { get; set; }
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    internal bool RelayRouteDisputed { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    internal string RecoveryRelayEndpoint { get; set; }
    internal Share SnapshotForBeamReceipt() => (Share) MemberwiseClone();

    internal Share CreateRelaySnapshot(string source)
    {
        // Publication must not race the recorder or rewrite an already committed
        // receipt. In particular, legacy financial receipts may have a null Source.
        var copy = (Share) MemberwiseClone();
        if(string.IsNullOrEmpty(AccountingId))
            copy.Source = source;
        copy.BlockRewardDouble = (double) BlockReward;
        if(PairedShare != null)
        {
            copy.PairedShare = (Share) PairedShare.MemberwiseClone();
            if(string.IsNullOrEmpty(AccountingId) && string.IsNullOrEmpty(PairedShare.AccountingId))
                copy.PairedShare.Source = source;
            copy.PairedShare.BlockRewardDouble = (double) PairedShare.BlockReward;
        }
        return copy;
    }

    /// <summary>
    /// Runtime-only durability completion for PPS acceptance and for shares diverted
    /// from a saturated persistence queue to the bounded emergency journal writer.
    /// </summary>
    [ProtoIgnore]
    internal Task PersistenceAdmission => Volatile.Read(ref persistenceAdmission) ?? Task.CompletedTask;

    internal bool HasPersistenceAdmission => Volatile.Read(ref persistenceAdmission) != null;

    internal void SetPersistenceAdmission(Task completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        Volatile.Write(ref persistenceAdmission, completion);
    }

    /// <summary>
    /// The pool originating this share from
    /// </summary>
    [ProtoMember(1)]
    public string PoolId { get; set; }

    /// <summary>
    /// Who mined it (wallet address)
    /// </summary>
    [ProtoMember(2)]
    public string Miner { get; set; }

    /// <summary>
    /// Who mined it
    /// </summary>
    [ProtoMember(3)]
    public string Worker { get; set; }

    /// <summary>
    /// Mining Software
    /// </summary>
    [ProtoMember(5)]
    public string UserAgent { get; set; }

    /// <summary>
    /// From where was it submitted
    /// </summary>
    [ProtoMember(6)]
    public string IpAddress { get; set; }

    /// <summary>
    /// Submission source (pool, external stratum etc)
    /// </summary>
    [ProtoMember(7)]
    public string Source { get; set; }

    /// <summary>
    /// Stratum difficulty assigned to the miner at the time the share was submitted/accepted (used for payout
    /// calculations)
    /// </summary>
    [ProtoMember(8)]
    public double Difficulty { get; set; }

    /// <summary>
    /// Miner-style achieved share difficulty
    /// </summary>
    [ProtoMember(17)]
    public double ShareDifficulty { get; set; }

    /// <summary>
    /// Raw achieved share difficulty, directly comparable to networkdifficulty
    /// </summary>
    [ProtoMember(18)]
    public double ActualDifficulty { get; set; }

    /// <summary>
    /// Logical mining session identifier
    /// </summary>
    [ProtoMember(19)]
    public string SessionId { get; set; }

    /// <summary>
    /// Persist this message as a block candidate without inserting it into the shares table.
    /// Used for independently durable merged-mining block records that must not create a second
    /// standalone share row.
    /// </summary>
    [ProtoMember(20)]
    public bool BlockOnly { get; set; }

    // Reference only: the candidate is not another accounting projection.
    [ProtoMember(34)]
    public Guid? WinningAccountingId { get; set; }

    // Transport envelope, not part of the proof or its accounting digest.
    [ProtoMember(35), Newtonsoft.Json.JsonIgnore]
    internal string RelayLedger { get; set; }
    // Published with new merged receipts and retained through offline recovery.
    [ProtoMember(36), Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    internal MergedRouteContract RouteContract { get; set; }

    [ProtoMember(37), Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    internal string OrdinaryRewardPolicy { get; set; }

    // Transport-only evidence. It must never authorize a custodial payment
    // or require the reward-policy database migration on a mining-only host.
    [ProtoMember(38), Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    internal string MiningOnlyPolicy { get; set; }

    /// <summary>
    /// The block record was emitted independently as a block-only message. The original share is
    /// still persisted for statistics, but must not create a duplicate block row.
    /// </summary>
    [ProtoMember(21)]
    public bool BlockRecordEmitted { get; set; }

    /// <summary>
    /// Preserve the sender timestamp when this ordinary share crosses a relay. Merged mining
    /// publishes the statistical proof before its independent block-submission paths so the
    /// winning proof remains on the correct effort boundary even if a peer chain is slow.
    /// </summary>
    [ProtoMember(22)]
    public bool PreserveCreated { get; set; }

    /// <summary>
    /// Stable, lowercase UUID (without separators) for exactly-once financial accounting.
    /// A merged-mining proof uses the same identifier for both chain projections.
    /// </summary>
    [ProtoMember(23)]
    public string AccountingId { get; set; }

    [ProtoMember(24)]
    public ShareAccountingRole AccountingRole { get; set; }

    /// <summary>
    /// Chain-specific amount available to the pool before configured reward-recipient
    /// percentages, expressed in satoshis. Integer wire representation avoids floating-point
    /// changes between a submitting node, relay receiver and recovery import.
    /// </summary>
    [ProtoMember(25)]
    public long RewardBasisSatoshis { get; set; }

    /// <summary>
    /// Auxiliary-chain projection of the same accepted proof. Only a parent projection may
    /// contain this member; nesting beyond one level is rejected by the recorder and receiver.
    /// </summary>
    [ProtoMember(26)]
    public Share PairedShare { get; set; }

    /// <summary>
    /// Immutable PPS liability calculated by the accepting pool before the share can enter a
    /// relay or recovery journal. Recovery deliberately does not load live payout settings, so
    /// this evidence must travel with the accepted proof rather than be reconstructed later.
    /// </summary>
    [ProtoMember(27)]
    public decimal? PpsCalculatedAmount { get; set; }

    // Missing on historical wire/journal records means legacy decimal arithmetic.
    [ProtoMember(33)]
    public short PpsArithmeticVersion { get; set; }

    /// <summary>
    /// Immutable settlement marker for an accepted block whose coinbase pays
    /// the SOLO miner directly.
    /// </summary>
    [ProtoMember(28)]
    public string SettlementMode { get; set; }

    [ProtoMember(29)]
    public long? GrossRewardSatoshis { get; set; }

    [ProtoMember(30)]
    public long? DirectMinerRewardSatoshis { get; set; }

    [ProtoMember(31)]
    public string DirectMinerScriptPubKey { get; set; }

    /// <summary>
    /// Canonical JSON array of direct positive fee/donation outputs.
    /// </summary>
    [ProtoMember(32)]
    public string DirectRecipientOutputs { get; set; }

    /// <summary>
    /// Local durable-submission outbox fields. Direct block-only records are never sent over
    /// the share-relay protocol, but JSON recovery journals retain these public properties.
    /// </summary>
    [ProtoIgnore]
    public string DirectSubmissionState { get; set; }

    [ProtoIgnore]
    public string DirectSubmissionBlock { get; set; }

    [ProtoIgnore]
    public int? DirectSubmissionAttempts { get; set; }

    [ProtoIgnore]
    public int? DirectSubmissionDefinitiveMisses { get; set; }

    [ProtoIgnore]
    public DateTime? DirectSubmissionLastAttempt { get; set; }

    /// <summary>
    /// Runtime-only guard used when a job manager has already published the ordinary statistical
    /// copy. This is deliberately not serialized on the relay wire.
    /// </summary>
    [ProtoIgnore]
    public bool StatisticalRecordEmitted { get; set; }

    /// <summary>
    /// Block this share refers to
    /// </summary>
    [ProtoMember(9)]
    public long BlockHeight { get; set; }

    /// <summary>
    /// Block reward after deducting pool fee and donations
    /// </summary>
    public decimal BlockReward { get; set; }

    /// <summary>
    /// Block reward after deducting pool fee and donations
    /// </summary>
    [ProtoMember(10)]
    public double BlockRewardDouble { get; set; }

    /// <summary>
    /// Block hash
    /// </summary>
    [ProtoMember(11)]
    public string BlockHash { get; set; }

    /// <summary>
    /// Block hash
    /// </summary>
    [ProtoMember(16)]
    public string BlockType { get; set; }

    /// <summary>
    /// If this share presumably resulted in a block
    /// </summary>
    [ProtoMember(12)]
    public bool IsBlockCandidate { get; set; }

    /// <summary>
    /// Arbitrary data to be interpreted by the payment processor specialized
    /// in this coin to verify this block candidate was accepted by the network
    /// </summary>
    [ProtoMember(13)]
    public string TransactionConfirmationData { get; set; }

    /// <summary>
    /// Network difficulty at the time the share was submitted (used for some payout schemes like PPLNS)
    /// </summary>
    [ProtoMember(14)]
    public double NetworkDifficulty { get; set; }

    /// <summary>
    /// When the share was found
    /// </summary>
    [ProtoMember(15)]
    public DateTime Created { get; set; }
}
