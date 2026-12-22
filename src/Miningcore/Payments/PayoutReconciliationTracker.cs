using Miningcore.Persistence.Model;

namespace Miningcore.Payments;

// Unlike an uncertain outcome, this must not retain wallet ownership.
internal sealed class PayoutBatchInterruptedException(Exception cause, PayoutReconciliation results)
    : Exception("Payout processing stopped after conclusive wallet results", cause)
{
    internal PayoutReconciliation Results { get; } = results;
}

internal sealed class PayoutReconciliationTracker
{
    public PayoutReconciliationTracker(IEnumerable<Balance> balances)
    {
        entries = balances.Select(x => new TrackedEntry(x)).ToArray();
    }

    private readonly object gate = new();
    private readonly TrackedEntry[] entries;
    private readonly List<Action> notifications = new();

    public bool HasInFlight
    {
        get
        {
            lock(gate)
                return entries.Any(x => x.State == PayoutState.Attempting);
        }
    }

    public void MarkAttempting(IEnumerable<Balance> balances) =>
        Update(balances, entry =>
        {
            if(entry.State == PayoutState.None)
                entry.State = PayoutState.Attempting;
        });

    public void MarkNotInFlight(IEnumerable<Balance> balances) =>
        Update(balances, entry =>
        {
            if(entry.State == PayoutState.Attempting &&
                string.IsNullOrWhiteSpace(entry.TransactionId))
                entry.State = PayoutState.None;
        });

    public void MarkAccepted(IEnumerable<Balance> balances, string transactionId) =>
        Update(balances, entry =>
        {
            entry.State = PayoutState.Accepted;
            entry.TransactionId = transactionId;
            if(entry.TransactionIds.Length == 0 ||
                !entry.TransactionIds.Contains(transactionId, StringComparer.Ordinal))
                entry.TransactionIds = new[] { transactionId };
            entry.Detail = null;
        });

    public void MarkSubmitted(IEnumerable<Balance> balances, string transactionId)
        => MarkSubmitted(balances, transactionId, new[] { transactionId });

    public void MarkReturnedTransactionIds(IEnumerable<Balance> balances,
        IEnumerable<string> transactionIds) => Update(balances, entry =>
    {
        entry.TransactionIds = transactionIds?.ToArray() ?? Array.Empty<string>();
    });

    public void MarkSubmitted(IEnumerable<Balance> balances, string transactionId,
        IEnumerable<string> transactionIds)
    {
        lock(gate)
        {
            var submittedEntries = (balances ?? Array.Empty<Balance>())
                .Select(Find)
                .Where(x => x != null)
                .Distinct()
                .ToArray();

            if(submittedEntries.Length == 0)
                return;

            var suppliedIds = transactionIds?.ToArray() ?? Array.Empty<string>();
            if(suppliedIds.Length == 0)
                suppliedIds = new[] { transactionId };

            var effectiveIds = submittedEntries
                .SelectMany(entry => entry.TransactionIds.Length > 0 &&
                    entry.TransactionIds.Contains(transactionId, StringComparer.Ordinal)
                        ? entry.TransactionIds
                        : suppliedIds)
                .ToArray();
            var duplicateWithinSubmission = effectiveIds
                .GroupBy(x => x, StringComparer.Ordinal)
                .Any(x => x.Count() > submittedEntries.Length);
            var duplicateAcrossSubmissions = entries
                .Where(x => !submittedEntries.Contains(x))
                .SelectMany(x => x.TransactionIds.Length > 0
                    ? x.TransactionIds
                    : string.IsNullOrWhiteSpace(x.TransactionId)
                        ? Array.Empty<string>()
                        : new[] { x.TransactionId })
                .Intersect(effectiveIds, StringComparer.Ordinal)
                .Any();

            if(duplicateWithinSubmission || duplicateAcrossSubmissions)
            {
                foreach(var entry in submittedEntries)
                {
                    entry.State = PayoutState.Attempting;
                    entry.TransactionId = transactionId;
                    entry.TransactionIds = suppliedIds;
                }

                throw new PayoutOutcomeUncertainException(
                    "Wallet submission returned one or more duplicate transaction ids");
            }

            foreach(var entry in submittedEntries)
            {
                entry.State = PayoutState.Attempting;
                entry.TransactionId = transactionId;
                if(entry.TransactionIds.Length == 0 ||
                    !entry.TransactionIds.Contains(transactionId,
                        StringComparer.Ordinal))
                    entry.TransactionIds = suppliedIds;
            }
        }
    }

    public void MarkFailed(IEnumerable<Balance> balances, string detail) =>
        Update(balances, entry =>
        {
            if(entry.State != PayoutState.Accepted)
            {
                entry.State = PayoutState.Failed;
                entry.Detail = detail;
            }
        });

    public void EnqueueNotification(Action notification)
    {
        lock(gate)
            notifications.Add(notification);
    }

    public void FlushNotifications(Action<Exception> onError)
    {
        Action[] pending;

        lock(gate)
        {
            pending = notifications.ToArray();
            notifications.Clear();
        }

        foreach(var notification in pending)
        {
            try
            {
                notification();
            }
            catch(Exception ex)
            {
                onError(ex);
            }
        }
    }

    public PayoutOutcomeUncertainException AttachReconciliation(
        PayoutOutcomeUncertainException exception)
    {
        lock(gate)
        {
            Apply(exception.Reconciliation);

            foreach(var entry in entries.Where(x => x.State == PayoutState.Attempting))
            {
                entry.State = PayoutState.Uncertain;
                entry.Detail ??= exception.Message;
            }

            return new PayoutOutcomeUncertainException(exception.Message,
                exception.InnerException ?? exception, Snapshot());
        }
    }

    internal bool HasAccepted
    {
        get
        {
            lock(gate)
                return entries.Any(x => x.State == PayoutState.Accepted);
        }
    }

    public PayoutReconciliation ConclusiveResults()
    {
        lock(gate)
        {
            if(entries.Any(x => x.State is PayoutState.Attempting or PayoutState.Uncertain) ||
                !entries.Any(x => x.State is PayoutState.Accepted or PayoutState.Failed))
                return null;
            return Snapshot();
        }
    }

    private PayoutReconciliation Snapshot() => new()
    {
        Accepted = Select(PayoutState.Accepted),
        Failed = Select(PayoutState.Failed),
        Uncertain = Select(PayoutState.Uncertain),
        NotAttempted = entries
            .Where(x => x.State is PayoutState.None or PayoutState.NotAttempted)
            .Select(x => x.ToReconciliationEntry(
                "Wallet submission was not started before payout processing stopped"))
            .ToArray(),
    };

    private PayoutReconciliationEntry[] Select(PayoutState state) => entries
        .Where(x => x.State == state)
        .Select(x => x.ToReconciliationEntry())
        .ToArray();

    private void Apply(PayoutReconciliation reconciliation)
    {
        if(reconciliation == null)
            return;

        Apply(reconciliation.Accepted, PayoutState.Accepted);
        Apply(reconciliation.Failed, PayoutState.Failed);
        Apply(reconciliation.Uncertain, PayoutState.Uncertain);
        Apply(reconciliation.NotAttempted, PayoutState.NotAttempted);
    }

    private void Apply(IEnumerable<PayoutReconciliationEntry> source, PayoutState state)
    {
        foreach(var sourceEntry in source ?? Array.Empty<PayoutReconciliationEntry>())
        {
            var entry = Find(sourceEntry.Address);

            if(entry == null)
                continue;

            entry.State = state;
            entry.Amount = sourceEntry.Amount;
            entry.SubmittedAmount = sourceEntry.SubmittedAmount;
            entry.TransactionId = sourceEntry.TransactionId;
            entry.TransactionIds = sourceEntry.TransactionIds ?? Array.Empty<string>();
            entry.Detail = sourceEntry.Detail;
        }
    }

    private void Update(IEnumerable<Balance> balances, Action<TrackedEntry> update)
    {
        lock(gate)
        {
            foreach(var balance in balances ?? Array.Empty<Balance>())
            {
                var entry = Find(balance);

                if(entry != null)
                    update(entry);
            }
        }
    }

    private TrackedEntry Find(Balance balance) =>
        entries.FirstOrDefault(x => ReferenceEquals(x.Balance, balance)) ??
        Find(balance.Address);

    private TrackedEntry Find(string address) => entries.FirstOrDefault(x =>
        string.Equals(x.Balance.Address, address, StringComparison.Ordinal));

    private enum PayoutState
    {
        None,
        Attempting,
        Accepted,
        Failed,
        Uncertain,
        NotAttempted,
    }

    private sealed class TrackedEntry
    {
        public TrackedEntry(Balance balance)
        {
            Balance = balance;
            Amount = balance.Amount;
        }

        public Balance Balance { get; }
        public decimal Amount { get; set; }
        public decimal? SubmittedAmount { get; set; }
        public string TransactionId { get; set; }
        public string[] TransactionIds { get; set; } = Array.Empty<string>();
        public string Detail { get; set; }
        public PayoutState State { get; set; }

        public PayoutReconciliationEntry ToReconciliationEntry(string defaultDetail = null) =>
            new()
            {
                Address = Balance.Address,
                Amount = Amount,
                SubmittedAmount = SubmittedAmount,
                TransactionId = TransactionId,
                TransactionIds = TransactionIds,
                Detail = Detail ?? defaultDetail,
            };
    }
}
