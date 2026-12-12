using Miningcore.Blockchain;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence.Postgres.Repositories;

namespace Miningcore.Mining;

public partial class ShareReceiver
{
    // At most 16 frames. Start independent transactions for distinct pools so
    // even a blocked gate does not delay a reachable pool's remote wallet fence.
    private async Task FlushRefusalsAsync(List<(string Url, Share Receipt)> pending, List<Action> notices)
    {
        if(pending.Count != 0)
        {
            var holds = pending.Where(x => x.Receipt.RelayLedger == null)
                .GroupBy(x => x.Receipt.PoolId, StringComparer.Ordinal);
            var results = await Task.WhenAll(holds.Select(async pool =>
            {
                var first = pool.First();
                try
                {
                    await recorder.HoldRewardAsync(first.Receipt, ShareRecorder.RelayEndpointId(first.Url));
                    return (Pool: pool.Key, Error: (Exception)null);
                }
                catch(Exception ex)
                {
                    return (Pool: pool.Key, Error: ex);
                }
            }));
            var errors = results.Where(x => x.Error != null).ToArray();
            var failed = errors.Select(x => x.Pool).ToHashSet(StringComparer.Ordinal);
            var failure = errors.Length == 0 ? null : new AggregateException(errors.Select(x =>
                new LedgerVerificationException($"Unconfirmed relay hold for pool {x.Pool}", x.Error)));
            foreach(var pool in failed)
                logger.Fatal(() => $"[{pool}] Remote payout protection unconfirmed; stop payout writers and reconcile relay evidence");
            var unfenced = pending.Where(x => x.Receipt.RelayLedger == null && failed.Contains(x.Receipt.PoolId)).ToArray();

            foreach(var group in pending.GroupBy(x => (x.Url, x.Receipt.RelayLedger, x.Receipt.RelayRouteDisputed)).ToArray())
            {
                var (url, ledger, disputed) = group.Key;
                var batch = group.Select(x => x.Receipt).ToList();
                try
                {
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
                }
                catch(Exception ex)
                {
                    // The fatal sidecar must include every unflushed group as
                    // well as any already journalled award missing its DB hold.
                    var outstanding = pending.Concat(unfenced).Distinct().Select(x => x.Receipt).ToArray();
                    await recorder.FailRefusalsAsync(outstanding, url, batch[0], failure, ex);
                    throw;
                }
                pending.RemoveAll(x => (x.Url, x.Receipt.RelayLedger, x.Receipt.RelayRouteDisputed) == group.Key);
            }

            if(failure != null)
            {
                var reason = new LedgerVerificationException(
                    $"Remote payout protection unconfirmed for pools: {string.Join(", ", failed)}. Stop all writers and reconcile the relay inboxes.", failure);
                await recorder.FailRefusalsAsync(unfenced.Select(x => x.Receipt).ToArray(),
                    unfenced[0].Url, unfenced[0].Receipt, failure, reason);
                throw reason;
            }
        }

        foreach(var notice in notices)
            PublishSafely(notice);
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
