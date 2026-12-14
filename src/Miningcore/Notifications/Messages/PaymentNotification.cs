using Miningcore.Payments;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Miningcore.Notifications.Messages;

public enum PaymentNotificationOutcome
{
    Success,
    Failure,
    Uncertain,
    CompletionUnrecorded,
}

public record PaymentRecipientTransactionChain
{
    public string Address { get; init; }
    public string CanonicalTransactionId { get; init; }
    public string[] TransactionIds { get; init; } = Array.Empty<string>();
}

internal sealed record PayoutBucketTotal(int Count, decimal? Amount);

internal sealed record PayoutReconciliationTotals(
    PayoutBucketTotal Accepted, PayoutBucketTotal Failed,
    PayoutBucketTotal Uncertain, PayoutBucketTotal NotAttempted);

public record PaymentNotification
{
    public PaymentNotification(string poolId, string error, decimal amount, string symbol, int recipientsCount, string[] txIds, string[] txExplorerLinks, decimal? txFee)
    {
        PoolId = poolId;
        Error = error;
        Amount = amount;
        RecipientsCount = recipientsCount;
        TxIds = txIds;
        TxFee = txFee;
        Symbol = symbol;
        TxExplorerLinks = txExplorerLinks;
        Outcome = string.IsNullOrEmpty(error)
            ? PaymentNotificationOutcome.Success
            : PaymentNotificationOutcome.Failure;
    }

    public PaymentNotification(string poolId, string error, decimal amount, string symbol) : this(poolId, error, amount, symbol, 0, null, null, null)
    {
    }

    public PaymentNotification()
    {
    }

    public string PoolId { get; set; }
    public decimal? TxFee { get; set; }
    // When specified, SubmittedAmount is the actual destination total, not
    // the gross ledger debit. Network fees are not precision adjustments.
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public bool? FeePaidByMiners { get; init; }
    public string[] TxIds { get; set; }
    public string[] TxExplorerLinks { get; set; }
    // Optional success-only mapping for handlers whose logical recipient payout spans
    // multiple ordered wallet transactions.
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public PaymentRecipientTransactionChain[] RecipientTransactionChains { get; set; }
    public string Symbol { get; set; }
    public int RecipientsCount { get; set; }
    // Requested/owed batch total before wallet-precision adjustment.
    public decimal Amount { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public decimal? SubmittedAmount { get; set; }
    // Bitcoin-family handlers calculate this as a non-positive truncation adjustment.
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public decimal? PrecisionAdjustment { get; set; }
    // Administrative error detail is consumed in-process and excluded from the public stream.
    [JsonIgnore]
    public string Error { get; set; }

    [JsonIgnore]
    internal PaymentFailureDiagnostic FailureDiagnostic { get; init; }

    // Oversized in-memory notification details are replaced by a small alert
    // before the ordinary formatting queue retains the event.
    [JsonIgnore]
    internal bool SummaryOnly { get; init; }

    [JsonIgnore]
    internal PayoutReconciliationTotals SummaryTotals { get; init; }

    [JsonConverter(typeof(StringEnumConverter), true)]
    public PaymentNotificationOutcome Outcome { get; set; }

    // Recipient-level reconciliation is administrative. WebSocket clients receive only the
    // aggregate counts and amounts below.
    [JsonIgnore]
    public PayoutReconciliation Reconciliation { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? AcceptedCount => Reconciliation != null
        ? Reconciliation.Accepted?.Length ?? 0
        : Outcome == PaymentNotificationOutcome.Success
            ? RecipientsCount
            : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public decimal? AcceptedAmount => Reconciliation != null
        ? Reconciliation.Accepted?.Sum(x => x.Amount) ?? 0
        : Outcome == PaymentNotificationOutcome.Success
            ? Amount
            : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? FailedCount => Reconciliation != null
        ? Reconciliation.Failed?.Length ?? 0
        : Outcome == PaymentNotificationOutcome.Failure
            ? RecipientsCount
            : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public decimal? FailedAmount => Reconciliation != null
        ? Reconciliation.Failed?.Sum(x => x.Amount) ?? 0
        : Outcome == PaymentNotificationOutcome.Failure
            ? Amount
            : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? UncertainCount => Reconciliation != null
        ? Reconciliation.Uncertain?.Length ?? 0
        : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public decimal? UncertainAmount => Reconciliation != null
        ? Reconciliation.Uncertain?.Sum(x => x.Amount) ?? 0
        : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? NotAttemptedCount => Reconciliation != null
        ? Reconciliation.NotAttempted?.Length ?? 0
        : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public decimal? NotAttemptedAmount => Reconciliation != null
        ? Reconciliation.NotAttempted?.Sum(x => x.Amount) ?? 0
        : null;
}
