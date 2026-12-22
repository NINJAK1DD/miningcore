using Miningcore.Rpc;
using System.Data;
using System.Data.Common;
using System.Threading;
using AutoMapper;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;
using Newtonsoft.Json;
using NLog;
using Polly;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments;

public abstract class PayoutHandlerBase
{
    protected PayoutHandlerBase(
        IConnectionFactory cf,
        IMapper mapper,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo,
        IPaymentRepository paymentRepo,
        IMasterClock clock,
        IMessageBus messageBus)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(mapper);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(messageBus);

        this.cf = PgConnectionFactory.ForPayout(cf);
        this.mapper = mapper;
        this.clock = clock;
        this.shareRepo = shareRepo;
        this.blockRepo = blockRepo;
        this.balanceRepo = balanceRepo;
        this.paymentRepo = paymentRepo;
        this.messageBus = messageBus;

        BuildFaultHandlingPolicy();
    }

    protected readonly IBalanceRepository balanceRepo;
    protected readonly IBlockRepository blockRepo;
    protected readonly IConnectionFactory cf;
    internal IConnectionFactory FinancialFactory => cf;
    protected readonly IMapper mapper;
    protected readonly IPaymentRepository paymentRepo;
    protected readonly IShareRepository shareRepo;
    protected readonly IMasterClock clock;
    protected readonly IMessageBus messageBus;
    private readonly AsyncLocal<PayoutReconciliationTracker> activePayout = new();
    protected ClusterConfig clusterConfig;
    private IAsyncPolicy faultPolicy;

    protected ILogger logger;
    protected PoolConfig poolConfig;
    private const int RetryCount = 8;
    private static readonly TimeSpan WalletRelockTimeout = TimeSpan.FromSeconds(10);

    protected abstract string LogCategory { get; }

    /// <summary>
    /// Relocks a payout wallet after processing without allowing cleanup or notification errors
    /// to replace the already-determined financial outcome.
    /// </summary>
    protected async Task RelockPayoutWalletSafelyAsync(
        Func<CancellationToken, Task> lockWallet)
    {
        Contract.RequiresNonNull(lockWallet);

        try
        {
            using var cts = new CancellationTokenSource(WalletRelockTimeout);
            await lockWallet(cts.Token);
        }
        catch(Exception ex)
        {
            var message = $"Pool {poolConfig?.Id ?? "unknown"} could not relock its " +
                $"payout wallet after payment processing ({RpcConsumerDiagnostics.Failure(ex)}). Check wallet lock state immediately.";
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutHandlerBase.RelockPayoutWalletSafelyAsync", failure: ex);

            try
            {
                messageBus.SendMessage(new AdminNotification(
                    "Payout wallet relock failed", message,
                    AdminNotificationImportance.FinancialOrSecurity, poolConfig?.Id));
            }
            catch(Exception notificationError)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutHandlerBase.RelockPayoutWalletSafelyAsync", failure: notificationError);
            }
        }
    }

    private RewardRecipient[] RewardRecipients =>
        poolConfig.RewardRecipients ?? Array.Empty<RewardRecipient>();

    private bool IsActiveRewardRecipient(string address) =>
        RewardRecipients.Any(x => x.Percentage > 0 && x.Address == address);

    protected void BuildFaultHandlingPolicy()
    {
        var retry = Policy
            .Handle<DbException>(ex => ex is not PostgresConnectionException
                {Category: PostgresConnectFailure.PayoutEndpointMismatch or PostgresConnectFailure.PinnedSocketLink or PostgresConnectFailure.PinnedSocketPathTooLong})
            .Or<TimeoutException>()
            .WaitAndRetryAsync(RetryCount, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)), OnRetry);

        // Retry only debit persistence, never the wallet send. A fresh transaction
        // must independently bind the original physical ledger and payment batch.
        faultPolicy = retry.WrapAsync(Policy.Handle<Persistence.Postgres.Repositories.LedgerNamespaceChangedException>(
            ex => !ex.Data.Contains(ConnectionFactoryExtensions.RollbackExceptionDataKey) &&
                  !ex.Data.Contains(ConnectionFactoryExtensions.CleanupExceptionDataKey)).RetryAsync(1));
    }

    protected virtual void OnRetry(Exception ex, TimeSpan timeSpan, int retry, object context)
    {
        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "PayoutHandlerBase.OnRetry", failure: ex);
    }

    public virtual async Task<decimal> UpdateBlockRewardBalancesAsync(IDbConnection con, IDbTransaction tx, IMiningPool pool, Block block, CancellationToken ct)
    {
        var blockRewardRemaining = block.Reward;
        var recipients = RewardRecipients;
        if(!RewardRecipient.WithinRewardBudget(recipients))
            throw new InvalidDataException("Reward-recipient percentages must be non-negative and total at most 100%");

        // Distribute funds to configured reward recipients
        foreach(var recipient in recipients.Where(x => x.Percentage > 0))
        {
            // Reserve exactly the whole ledger units that will be booked.
            var amount = PaymentSchemes.WindowAllocation.Fee(block.Reward, recipient.Percentage);
            if(amount == 0) continue;
            var address = recipient.Address;

            blockRewardRemaining -= amount;

            // skip transfers from pool wallet to pool wallet
            if(address != poolConfig.Address)
            {
                logger.Info(() => $"Crediting {address} with {FormatAmount(amount)}");
                await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, address, amount, $"Reward for block {block.BlockHeight}");
            }
        }

        return blockRewardRemaining;
    }

    // Recipient percentages apply to gross reward. Only the unallocated reward
    // funds the reserve; a fee shortfall is not a debit against miner balances.
    protected static decimal DeductTransactionFeeReserve(decimal remaining, decimal reserve) =>
        remaining - Math.Min(Math.Max(remaining, 0m), reserve);

    private async Task BindPaymentLedgerAsync(IDbConnection con, IDbTransaction tx, IEnumerable<Balance> balances)
    {
        if(cf is PgConnectionFactory { RequiresWalletBinding: true } financial)
        {
            if(poolConfig.Template is BeamCoinTemplate)
                await Persistence.Postgres.Repositories.BlockRepository.CheckVisibleBeamStorageAsync(con,tx,true);
            await financial.PinWalletLedgerAsync(con,tx,CancellationToken.None,
                poolConfig.Template is BeamCoinTemplate ? Persistence.Postgres.Repositories.WalletLedger.Scope.BeamWallet :
                this is Blockchain.Pearl.PearlPayoutHandler ? Persistence.Postgres.Repositories.WalletLedger.Scope.Pearl : Persistence.Postgres.Repositories.WalletLedger.Scope.Wallet);
        }
        if(poolConfig.Template is not BeamCoinTemplate)
            return;
        var ledgers=balances.Select(x=>x.BeamLedger).Distinct(StringComparer.Ordinal).ToArray();
        if(ledgers.Length!=1 || ledgers[0]==null)
            throw new InvalidDataException("Beam payment lacks a single admitted balance ledger");
        await balanceRepo.BindBeamDebitAsync(con,tx,ledgers[0]);
    }

    protected async Task PersistPaymentsAsync(Balance[] balances, string transactionConfirmation)
    {
        Contract.RequiresNonNull(balances);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(transactionConfirmation));

        activePayout.Value?.MarkSubmitted(balances, transactionConfirmation);

        var coin = poolConfig.Template.As<CoinTemplate>();

        try
        {
            await faultPolicy.ExecuteAsync(async () =>
            {
                await cf.RunTx(async (con, tx) =>
                {
                    await BindPaymentLedgerAsync(con,tx,balances);
                    if(!await paymentRepo.TryBeginPaymentBatchAsync(con, tx, poolConfig.Id,
                           transactionConfirmation, clock.Now))
                    {
                        logger.Warn(() => $"[{LogCategory}] Payment batch {transactionConfirmation} was already persisted; skipping duplicate balance reset");
                        return;
                    }

                    foreach(var balance in balances)
                    {
                        if(!string.IsNullOrEmpty(transactionConfirmation) &&
                            !IsActiveRewardRecipient(balance.Address))
                        {
                            // record payment
                            var payment = new Payment
                            {
                                PoolId = poolConfig.Id,
                                Coin = coin.Symbol,
                                Address = balance.Address,
                                Amount = balance.Amount,
                                Created = clock.Now,
                                TransactionConfirmationData = transactionConfirmation
                            };

                            await paymentRepo.InsertAsync(con, tx, payment);
                        }

                        // reset balance
                        logger.Info(() => $"[{LogCategory}] Resetting balance of {balance.Address}");
                        await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, balance.Address, -balance.Amount, "Balance reset after payment");
                    }
                });
            });

            activePayout.Value?.MarkAccepted(balances, transactionConfirmation);
        }

        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutHandlerBase.PersistPaymentsAsync", failure: ex);
            throw new PayoutOutcomeUncertainException(
                "Wallet submission succeeded but its payment records could not be persisted", ex);
        }
    }

    protected async Task PersistPaymentsAsync(Dictionary<Balance, string> balances)
    {
        Contract.RequiresNonNull(balances);
        Contract.Requires<ArgumentException>(balances.Count > 0);

        foreach(var payment in balances)
            activePayout.Value?.MarkSubmitted(new[] { payment.Key }, payment.Value);

        var coin = poolConfig.Template.As<CoinTemplate>();

        try
        {
            await faultPolicy.ExecuteAsync(async () =>
            {
                await cf.RunTx(async (con, tx) =>
                {
                    await BindPaymentLedgerAsync(con,tx,balances.Keys);
                    foreach(var group in balances.GroupBy(x => x.Value))
                    {
                        var transactionConfirmation = group.Key;

                        if(string.IsNullOrEmpty(transactionConfirmation))
                            throw new InvalidOperationException(
                                "Refusing to persist a payment batch without a wallet transaction id");

                        if(!await paymentRepo.TryBeginPaymentBatchAsync(con, tx, poolConfig.Id,
                               transactionConfirmation, clock.Now))
                        {
                            logger.Warn(() => $"[{LogCategory}] Payment batch {transactionConfirmation} was already persisted; skipping duplicate balance reset");
                            continue;
                        }

                        foreach(var kvp in group)
                        {
                            var balance = kvp.Key;

                            if(!string.IsNullOrEmpty(transactionConfirmation) &&
                                !IsActiveRewardRecipient(balance.Address))
                            {
                                // record payment
                                var payment = new Payment
                                {
                                    PoolId = poolConfig.Id,
                                    Coin = coin.Symbol,
                                    Address = balance.Address,
                                    Amount = balance.Amount,
                                    Created = clock.Now,
                                    TransactionConfirmationData = transactionConfirmation
                                };

                                await paymentRepo.InsertAsync(con, tx, payment);
                            }

                            // reset balance
                            logger.Info(() => $"[{LogCategory}] Resetting balance of {balance.Address}");
                            await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, balance.Address, -balance.Amount, "Balance reset after payment");
                        }
                    }
                });
            });

            foreach(var payment in balances)
                activePayout.Value?.MarkAccepted(new[] { payment.Key }, payment.Value);
        }

        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutHandlerBase.PersistPaymentsAsync", failure: ex);
            throw new PayoutOutcomeUncertainException(
                "One or more wallet submissions succeeded but their payment records could not be persisted", ex);
        }
    }

    public virtual double AdjustShareDifficulty(double difficulty)
    {
        return difficulty;
    }

    public string FormatAmount(decimal amount)
    {
        var coin = poolConfig.Template.As<CoinTemplate>();
        return $"{amount:0.#####} {coin.Symbol}";
    }

    protected virtual void NotifyPayoutSuccess(string poolId, Balance[] balances,
        string[] txHashes, decimal? txFee, decimal? submittedAmount = null,
        decimal? precisionAdjustment = null,
        PaymentRecipientTransactionChain[] recipientTransactionChains = null) =>
        PublishPayoutSuccess(poolId, balances, txHashes, txFee, submittedAmount, precisionAdjustment,
            recipientTransactionChains, null);

    private protected void PublishPayoutSuccess(string poolId, Balance[] balances,
        string[] txHashes, decimal? txFee, decimal? submittedAmount, decimal? precisionAdjustment,
        PaymentRecipientTransactionChain[] recipientTransactionChains, bool? feePaidByMiners)
    {
        var coin = poolConfig.Template.As<CoinTemplate>();

        // admin notifications
        var explorerLinks = !string.IsNullOrEmpty(coin.ExplorerTxLink) ?
            txHashes.Select(x => string.Format(coin.ExplorerTxLink, x)).ToArray() :
            Array.Empty<string>();

        PublishPayoutNotification(new PaymentNotification(poolId, null,
            balances.Sum(x => x.Amount), coin.Symbol, balances.Length, txHashes,
            explorerLinks, txFee)
        {
            SubmittedAmount = submittedAmount,
            PrecisionAdjustment = precisionAdjustment,
            RecipientTransactionChains = recipientTransactionChains,
            FeePaidByMiners = feePaidByMiners,
        });
    }

    /// <summary>
    /// Tracks the complete selected payout batch while a handler processes pages or individual
    /// wallet submissions. If a wallet outcome becomes uncertain, known persisted, failed,
    /// in-flight and untouched recipients are attached to the exception for the manager-owned
    /// uncertainty notification.
    /// </summary>
    protected Task TrackPayoutAsync(Balance[] balances, Func<Task> action) =>
        TrackPayoutAsync(balances, action, reportPartialResults: false);

    private protected async Task TrackPayoutAsync(Balance[] balances, Func<Task> action, bool reportPartialResults)
    {
        Contract.RequiresNonNull(balances);
        Contract.RequiresNonNull(action);

        var previous = activePayout.Value;
        var tracker = new PayoutReconciliationTracker(balances);
        activePayout.Value = tracker;

        try
        {
            await action();
            FlushPayoutNotifications(tracker);
        }

        catch(PayoutOutcomeUncertainException ex)
        {
            throw tracker.AttachReconciliation(ex);
        }

        catch(OperationCanceledException ex) when(tracker.HasInFlight)
        {
            throw tracker.AttachReconciliation(new PayoutOutcomeUncertainException(
                "Payout processing was cancelled while one or more wallet submissions were in flight",
                ex));
        }

        catch(OperationCanceledException)
        {
            // No submission remains in flight. Any queued subset notification therefore describes
            // a conclusive, already-persisted result and is safe to publish during shutdown.
            FlushPayoutNotifications(tracker);
            throw;
        }

        catch(AggregateException ex) when(tracker.HasInFlight)
        {
            try
            {
                WalletSubmissionOutcome.RethrowIfUnknown(ex,
                    "One or more payout wallet submissions");
            }
            catch(PayoutOutcomeUncertainException uncertain)
            {
                throw tracker.AttachReconciliation(uncertain);
            }

            throw;
        }

        catch(Exception ex) when(reportPartialResults)
        {
            if(tracker.HasInFlight)
                throw tracker.AttachReconciliation(new PayoutOutcomeUncertainException(
                    "Payout interrupted during wallet submission", ex));
            // Replace queued subset notices with one authoritative batch summary.
            if(tracker.ConclusiveResults() is { } results)
                throw new PayoutBatchInterruptedException(ex, results);
            throw;
        }

        finally
        {
            activePayout.Value = previous;
        }
    }

    private protected bool HasCommittedPayments => activePayout.Value?.HasAccepted == true;

    /// <summary>
    /// Marks balances immediately before invoking a wallet submission RPC. An interrupted or
    /// otherwise ambiguous call is therefore distinguishable from recipients not yet attempted.
    /// </summary>
    protected void TrackPayoutSubmission(CancellationToken ct, params Balance[] balances)
    {
        // Cancellation that was already requested before the wallet boundary is an ordinary
        // shutdown. Only cancellation racing with a call after this check is financially
        // ambiguous and may retain durable payout ownership for reconciliation.
        ct.ThrowIfCancellationRequested();
        activePayout.Value?.MarkAttempting(balances);
    }

    /// <summary>
    /// Clears the in-flight state after the wallet conclusively rejects a call before submission,
    /// for example when it requires an unlock followed by a retry.
    /// </summary>
    protected void TrackPayoutSubmissionNotStarted(params Balance[] balances)
    {
        activePayout.Value?.MarkNotInFlight(balances);
    }

    /// <summary>
    /// Records a conclusive per-recipient wallet rejection before other parallel submissions
    /// finish, preventing a later cancellation from reclassifying it as uncertain.
    /// </summary>
    protected void TrackPayoutFailure(Balance[] balances, string detail)
    {
        activePayout.Value?.MarkFailed(balances, detail);
    }

    /// <summary>
    /// Retains a transaction identity as soon as the wallet returns it, before deferred batch
    /// persistence. Separate per-recipient submissions must return distinct transaction ids.
    /// </summary>
    protected void TrackPayoutTransaction(Balance[] balances, string transactionId)
    {
        activePayout.Value?.MarkSubmitted(balances, transactionId);
    }

    /// <summary>
    /// Retains every ordered transaction identity returned for a logical payout while selecting
    /// the canonical identity used by payment persistence and idempotency.
    /// </summary>
    protected void TrackPayoutTransactions(Balance[] balances,
        string canonicalTransactionId, string[] transactionIds)
    {
        activePayout.Value?.MarkSubmitted(balances, canonicalTransactionId,
            transactionIds);
    }

    /// <summary>
    /// Retains identities from a malformed response before fail-closed validation attaches the
    /// reconciliation record.
    /// </summary>
    protected void TrackReturnedPayoutTransactions(Balance[] balances,
        string[] transactionIds)
    {
        activePayout.Value?.MarkReturnedTransactionIds(balances, transactionIds);
    }

    private void FlushPayoutNotifications(PayoutReconciliationTracker tracker)
    {
        tracker.FlushNotifications(ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PayoutHandlerBase.FlushPayoutNotifications", failure: ex));
    }

    protected virtual void NotifyPayoutFailure(string poolId, Balance[] balances,
        string error, Exception ex, decimal? submittedAmount = null,
        decimal? precisionAdjustment = null, int? daemonCode = null,
        PaymentFailureReason reason = PaymentFailureReason.Unknown)
    {
        var coin = poolConfig.Template.As<CoinTemplate>();

        activePayout.Value?.MarkFailed(balances, error ?? ex?.Message);

        PublishPayoutNotification(new PaymentNotification(poolId, error ?? ex?.Message,
            balances.Sum(x => x.Amount), coin.Symbol, balances.Length, null, null, null)
        {
            SubmittedAmount = submittedAmount,
            PrecisionAdjustment = precisionAdjustment,
            FailureDiagnostic = PaymentFailureDiagnostic.Create(ex, daemonCode, reason),
        });
    }

    private void PublishPayoutNotification(PaymentNotification notification)
    {
        var tracker = activePayout.Value;

        if(tracker != null)
            tracker.EnqueueNotification(() => messageBus.SendMessage(notification));
        else
            messageBus.SendMessage(notification);
    }
}
