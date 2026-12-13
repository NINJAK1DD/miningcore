using Miningcore.Blockchain;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence.Postgres.Repositories;

namespace Miningcore.Mining;

public partial class ShareReceiver
{
    // Independent of the receive-loop token: graceful stop must drain the
    // decoded batch. Bound even pool checkout and commit, not only SQL waits.
    private async Task<(string Pool, Exception Error)> ProtectPoolAsync(string url, Share first)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await recorder.HoldRewardAsync(first, ShareRecorder.RelayEndpointId(url), deadline.Token);
            return (first.PoolId, null);
        }
        catch(Exception ex)
        {
            return (first.PoolId, ex);
        }
    }

    private async Task FlushRefusalsAsync(List<(string Url, Share Receipt)> pending, List<Action> notices)
    {
        if(pending.Count != 0)
        {
            var batch = pending.ToArray();
            var holds = batch.Where(x => x.Receipt.RelayLedger == null)
                .DistinctBy(x => x.Receipt.PoolId, StringComparer.Ordinal).ToArray();
            Exception storage = null;
            // Publish a private, exclusive restart fence with the entire ready
            // batch before a process can be lost part way through the fan-out.
            if(holds.Length != 0)
            {
                try { recorder.StageRelayDisputes(batch.Select(x => x.Receipt)); }
                catch(Exception ex) { storage = ex; }
            }

            // Do not wait on a remote lock before flushing any endpoint.
            // Likewise a local I/O error must not suppress healthy DB holds.
            var operations = holds.Select(x => ProtectPoolAsync(x.Url, x.Receipt)).ToArray();
            try { await FlushInboxesAsync(pending, notices); }
            catch(Exception ex) { storage ??= ex; }

            // A provider ignoring cancellation must not postpone fail-stop.
            // ProtectPoolAsync observes late failures; a late success cannot
            // clear the local fence or authorize credit.
            var results = await Task.WhenAll(operations.Select(async (operation, index) =>
            {
                try { return await operation.WaitAsync(TimeSpan.FromSeconds(12)); }
                catch(TimeoutException ex) { return (Pool: holds[index].Receipt.PoolId, Error: (Exception)ex); }
            }));
            var errors = results.Where(x => x.Error != null).ToArray();
            var failed = errors.Select(x => x.Pool).ToHashSet(StringComparer.Ordinal);
            var failure = errors.Length == 0 ? null : new AggregateException(errors.Select(x =>
                new LedgerVerificationException($"Unconfirmed relay hold for pool {x.Pool}", x.Error)));
            foreach(var pool in failed)
                logger.Fatal(() => $"[{pool}] Remote payout protection unconfirmed; stop payout writers and reconcile relay evidence");

            if(holds.Length != 0 && failure == null && storage == null)
            {
                try { recorder.CompleteRelayDisputes(); }
                catch(Exception ex) { storage = ex; }
            }
            if(storage != null || failure != null)
            {
                var outstanding = batch.Where(x =>
                    (storage != null && (pending.Count == 0 || pending.Contains(x))) ||
                    (x.Receipt.RelayLedger == null && failed.Contains(x.Receipt.PoolId))).ToArray();
                var reason = storage ?? new LedgerVerificationException(
                    $"Remote payout protection unconfirmed for pools: {string.Join(", ", failed)}. Stop all writers and reconcile the relay inboxes.", failure);
                await recorder.FailRefusalsAsync(outstanding.Select(x => x.Receipt).ToArray(),
                    outstanding[0].Url, outstanding[0].Receipt, failure, reason);
                throw reason;
            }
        }

        foreach(var notice in notices)
            PublishSafely(notice);
    }

    private async Task FlushInboxesAsync(List<(string Url, Share Receipt)> pending, List<Action> notices)
    {
        foreach(var group in pending.GroupBy(x => (x.Url, x.Receipt.RelayLedger, x.Receipt.RelayRouteDisputed)))
        {
            var (url, ledger, disputed) = group.Key;
            var batch = group.Select(x => x.Receipt).ToList();
            if(ledger == null)
            {
                await recorder.PreserveRewardConflictAsync(endpoints[url], batch);
                foreach(var topic in batch.Select(x => x.PoolId).Distinct())
                    notices.Add(() => ReportRewardConflict(topic));
            }
            else if(paused.ContainsKey(url))
            {
                foreach(var topic in batch.Select(x => x.PoolId).Distinct())
                    notices.Add(() => ReportLedgerRefusal(topic, false));
            }
            else
            {
                var usage = await recorder.PreserveRefusedRelayAsync(endpoints[url], batch);
                if(!usage.Stored)
                {
                    paused.TryAdd(url, 0);
                    notices.Add(() => NotifyPaused(url, $"{usage.Slots} retained slots, {usage.Bytes} bytes", batch[0].PoolId));
                }
                else
                    foreach(var topic in batch.Select(x => x.PoolId).Distinct())
                        notices.Add(() => ReportLedgerRefusal(topic, true, disputed));
            }
            pending.RemoveAll(x => (x.Url, x.Receipt.RelayLedger, x.Receipt.RelayRouteDisputed) == group.Key);
        }
    }

    private void ReportRewardConflict(string topic)
    {
        if(!ShouldReportRefusal("reward:" + topic)) return;
        const string message = "Candidate retained in the reward-held relay inbox without credit. " +
            "Pause remote payouts, stop the sender and reconcile both ends before resuming.";
        logger.Error(() => $"[{topic}] Relay reward terms mismatch. {message}");
        messageBus.SendMessage(new AdminNotification("Relay reward terms mismatch", message,
            AdminNotificationImportance.FinancialOrSecurity, topic));
    }
}
