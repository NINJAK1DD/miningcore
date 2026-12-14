using System.Data;
using Autofac;
using AutoMapper;
using Dapper;
using Miningcore.Blockchain.Zano.Configuration;
using Miningcore.Blockchain.Zano.DaemonRequests;
using Miningcore.Blockchain.Zano.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using Contract = Miningcore.Contracts.Contract;
using CNC = Miningcore.Blockchain.Zano.ZanoCommands;
using Newtonsoft.Json.Linq;

namespace Miningcore.Blockchain.Zano;

[CoinFamily(CoinFamily.Zano)]
public class ZanoPayoutHandler : PayoutHandlerBase,
    IPayoutHandler
{
    public ZanoPayoutHandler(
        IComponentContext ctx,
        IConnectionFactory cf,
        IMapper mapper,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo,
        IPaymentRepository paymentRepo,
        IMasterClock clock,
        IMessageBus messageBus) :
        base(cf, mapper, shareRepo, blockRepo, balanceRepo, paymentRepo, clock, messageBus)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);

        this.ctx = ctx;
    }

    private readonly IComponentContext ctx;
    private RpcClient rpcClient;
    private RpcClient rpcClientWallet;
    private ZanoNetworkType? networkType;
    private ZanoPoolPaymentProcessingConfigExtra extraConfig;
    private bool revealPoolAddress;
    private bool hideMinerAddress;
    // PoolConfig lives across payout scopes; do not keep retired pools alive.
    private sealed class FeeOutage { internal int Notified; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PoolConfig, FeeOutage> FeeOutages = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PoolConfig, FeeOutage> IdentityOutages = new();
    private static readonly Prometheus.Counter ReserveDeferrals = Prometheus.Metrics.CreateCounter(
        "miningcore_zano_fee_reserve_deferrals_total",
        "Pool-funded Zano payment pages deferred to protect outstanding balances", "pool");
    internal static double ReserveDeferralCount(string poolId) => ReserveDeferrals.WithLabels(poolId).Value;

    protected override string LogCategory => "Zano Payout Handler";

    internal static string RequireTransferId(JToken result)
    {
        if(result is not JObject body || body["tx_hash"] is not { Type: JTokenType.String } hash ||
            !Stratum.ProofHex.IsExact((string)hash, 64) || ((string)hash).All(c => c == '0') ||
            body["tx_unsigned_hex"] is { Type: not JTokenType.Null } unsigned &&
                (unsigned.Type != JTokenType.String || !string.IsNullOrEmpty((string)unsigned)))
            throw new PayoutOutcomeUncertainException("Zano transfer lacks valid transaction evidence");
        return (string)hash;
    }

    internal async Task<bool> HandleTransferResponseAsync(RpcResponse<JToken> response, TransferRequest request,
        params Balance[] balances)
    {
        // Only the pinned wallet's pre-construction validation errors prove no
        // broadcast. In particular -4 is generic, NOT permission to split/retry.
        if(response?.Error is { Code: -2 or -5 or -6 } error && response.Response == null)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.HandleTransferResponseAsync", code: error.Code);
            NotifyPayoutFailure(poolConfig.Id, balances, "Zano wallet rejected transfer arguments", null, daemonCode: error.Code);
            return false;
        }
        if(response == null || response.Error != null)
            throw new PayoutOutcomeUncertainException("Zano transfer outcome unknown; reconcile wallet history before retrying");

        var txHash = RequireTransferId(response.Response);
        // The pinned wallet only sometimes includes transaction details. A
        // contradictory fee after a possible broadcast is not a safe retry.
        if(response.Response["tx_details"] is { Type: not JTokenType.Null } details &&
            (details is not JObject || details["fee"] is { } reported &&
                (reported.Type != JTokenType.Integer || !ulong.TryParse(reported.ToString(), out var actual) ||
                    actual != request.Fee)))
        {
            TrackPayoutTransaction(balances, txHash);
            throw new PayoutOutcomeUncertainException("Zano wallet fee evidence conflicts with the request; reconcile the transaction");
        }
        await PersistPaymentsAsync(balances, txHash);
        // Report the wire amounts, not a reconstruction from post-debit balances.
        var unit = ((ZanoCoinTemplate)poolConfig.Template).SmallestUnit;
        var delivered = request.Destinations.Sum(x => (decimal)x.Amount) / unit;
        PublishPayoutSuccess(poolConfig.Id, balances, [txHash], request.Fee / unit, delivered,
            precisionAdjustment: null, recipientTransactionChains: null, feePaidByMiners: extraConfig.KeepTransactionFees);
        return true;
    }

    private async Task VerifyDaemonAsync(CancellationToken ct)
    {
        var reply = await rpcClient.ExecuteAsync<JToken>(logger, CNC.GetInfo, ct);
        var outage = FeeOutages.GetValue(poolConfig, static _ => new FeeOutage());
        try
        {
            ZanoDeployment.VerifyNetworkFee(poolConfig, reply.Error == null ? reply.Response : null, extraConfig.MaxFee.Value);
            Interlocked.Exchange(ref outage.Notified, 0);
        }
        catch(PoolStartupException)
        {
            if(Interlocked.Exchange(ref outage.Notified, 1) == 0)
            {
                try
                {
                    messageBus.SendMessage(new AdminNotification("Zano settlement held",
                        $"Pool {poolConfig.Id}: verify daemon minimum_fee and bound maxFee. Do not rewrite historical terms."));
                }
                catch(Exception notification)
                {
                    Interlocked.Exchange(ref outage.Notified, 0);
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.FeeAlert", failure: notification);
                }
            }
            throw;
        }
        networkType = await ZanoDeployment.VerifyChainAsync(poolConfig, rpcClient, logger, ct, reply.Response);
    }

    private bool WalletAlert(string subject, string guidance)
    {
        try
        {
            messageBus.SendMessage(new AdminNotification(subject, $"Pool {poolConfig.Id}: {guidance}",
                AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id));
            return true;
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.WalletAlert", failure: ex);
            return false;
        }
    }

    private async Task VerifyWalletAsync(CancellationToken ct)
    {
        var outage = IdentityOutages.GetValue(poolConfig, static _ => new FeeOutage());
        try
        {
            await ZanoDeployment.VerifyWalletAsync(poolConfig, rpcClientWallet, logger, ct);
            Interlocked.Exchange(ref outage.Notified, 0);
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.WalletIdentity", failure: ex);
            if(Interlocked.Exchange(ref outage.Notified, 1) == 0 &&
                !WalletAlert("Zano wallet identity check failed",
                    "Transfer withheld. Verify the configured wallet service and loaded file before resuming."))
                Interlocked.Exchange(ref outage.Notified, 0);
            throw new TrustedPoolStartupException("Zano wallet identity check failed; verify the dedicated wallet.", poolConfig.Id);
        }
    }

    private void WarnWalletSaveUnconfirmed() =>
        WalletAlert("Zano wallet save unconfirmed",
            "The wallet file save was not confirmed. Check wallet identity, storage and wallet history before restarting. " +
            "Payment results are unchanged. Do not resend committed payments.");

    private async Task StoreWalletAsync(CancellationToken ct)
    {
        // A save failure is a wallet-maintenance incident, not evidence that
        // a conclusive transfer failed. Preserve the queued payment notices.
        try
        {
            await ZanoDeployment.VerifyWalletAsync(poolConfig, rpcClientWallet, logger, ct);
            var reply = await rpcClientWallet.ExecuteAsync<JToken>(logger, ZanoWalletCommands.Store, ct);
            if(reply.Error == null && reply.Response is JObject result &&
                result["wallet_file_size"] is { Type: JTokenType.Integer } value &&
                ulong.TryParse(value.ToString(), out var size) && size > 0)
                return;
            throw new InvalidDataException("Wallet save not confirmed");
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.StoreWallet", failure: ex);
            WarnWalletSaveUnconfirmed();
            ct.ThrowIfCancellationRequested();
        }
    }

    private sealed class ReserveRow : Block
    {
        public decimal Credited { get; set; }
        public string CandidateStatus { get; set; }
    }

    private async Task<decimal?> ProtectedLiabilitiesAsync(ZanoCoinTemplate coin, CancellationToken ct)
    {
        // Read AFTER getbalance: finder reservations commit before submission.
        // One statement sees each award either pending or credited, never a
        // gap between two reads. Do not hold database locks across daemon RPCs.
        var rows = await cf.RunTx(async (con, tx) =>
        {
            if(cf is PgConnectionFactory { RequiresWalletBinding: true } financial)
                // This scope pins the wallet tables AND blocks.
                await financial.PinWalletLedgerAsync(con, tx, ct, WalletLedger.Scope.MergedWallet);
            return (await con.QueryAsync<ReserveRow>(new CommandDefinition("""
                SELECT ledger.credited, b.status AS CandidateStatus, b.poolid, b.blockheight,
                       b.transactionconfirmationdata, b.hash, b.ordinaryrewardpolicy
                FROM (SELECT COALESCE(sum(amount), 0) AS credited
                      FROM balances WHERE poolid = @id AND amount > 0) ledger
                LEFT JOIN blocks b ON b.poolid = @id AND b.status NOT IN ('confirmed', 'orphaned')
                """, new { id = poolConfig.Id }, tx, cancellationToken: ct))).AsList();
        }, ct: ct);

        var total = rows.First().Credited;
        foreach(var row in rows)
        {
            if(row.CandidateStatus == null) // LEFT JOIN: no unallocated awards
                continue;
            if(row.CandidateStatus != "pending")
                return null;

            row.Status = BlockStatus.Pending;
            var reply = await rpcClient.ExecuteAsync<JToken>(logger, CNC.GetBlockHeaderByHeight, ct,
                new GetBlockHeaderByHeightRequest { Height = row.BlockHeight });
            ct.ThrowIfCancellationRequested();
            // Protect even immature rewards. A competing tip is not final
            // orphan evidence; only settlement may retire the reservation.
            if(reply?.Error != null ||
                !TryReadCandidateHeader(poolConfig, row, reply?.Response, out var matches, out _, out var atoms) ||
                !matches || !TryReward(atoms, coin, out var award))
                return null;
            await ZanoDeployment.VerifyChainAsync(poolConfig, rpcClient, logger, ct);
            total += award;
        }
        return total;
    }

    private async Task<bool> EnsureBalance(decimal requiredAmount, ZanoCoinTemplate coin, CancellationToken ct)
    {
        decimal unlockedBalance = 0.0m;
        decimal balance = 0.0m;

        var responseBalance = await rpcClientWallet.ExecuteAsync<GetBalanceResponse>(logger, ZanoWalletCommands.GetBalance, ct);
        ct.ThrowIfCancellationRequested();

        if(responseBalance.Error != null)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.EnsureBalance", code: responseBalance.Error?.Code);
            return false;
        }

        unlockedBalance = responseBalance.Response.UnlockedBalance / coin.SmallestUnit;
        balance = responseBalance.Response.Balance / coin.SmallestUnit;

        if(!extraConfig.KeepTransactionFees)
        {
            var required = await ProtectedLiabilitiesAsync(coin, ct) + extraConfig.MaxFee.Value / coin.SmallestUnit;
            if(!required.HasValue || unlockedBalance < required.Value)
            {
                if(!required.HasValue)
                    logger.Warn("Payment deferred: cannot verify pending Zano rewards. Check canonical headers and outstanding reservations.");
                else if(balance >= required.Value)
                    logger.Warn("Payment deferred: awaiting unlocked Zano funds. Check sync, immature rewards and change from earlier transfers.");
                else
                    logger.Warn("Payment deferred: insufficient Zano funds for positive balances, pending rewards and the pool-funded fee. Check sync and fee reserves.");
                try { ReserveDeferrals.WithLabels(poolConfig.Id).Inc(); }
                catch(Exception ex)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ZanoPayoutHandler.ReserveMetric", failure: ex);
                }
                return false;
            }
        }

        if(unlockedBalance < requiredAmount)
        {
            logger.Warn(() => $"[{LogCategory}] Payment deferred: {FormatAmount(requiredAmount)} unlocked required; " +
                $"{FormatAmount(unlockedBalance)} of {FormatAmount(balance)} available. Verify wallet sync and fee reserves.");
            return false;
        }

        logger.Info(() => $"[{LogCategory}] Current balance is {FormatAmount(unlockedBalance)}");
        return true;
    }

    internal static ulong FeeShare(ulong fee, ulong count, ulong index) =>
        fee / count + (index < fee % count ? 1UL : 0UL);

    internal static Balance[] EligibleBalances(Balance[] balances, decimal unit, ulong fee)
    {
        // Keep the original order for remainder atoms. Removing a destination
        // increases the others' fee shares, so repeat until the set is stable.
        var eligible = balances.Where(b => b.Amount > 0 && b.Amount <= ulong.MaxValue / unit &&
            decimal.Truncate(b.Amount * unit) == b.Amount * unit).ToArray();
        while(eligible.Length > 0 && fee != 0)
        {
            var count = (ulong)eligible.Length;
            var next = eligible.Where((b, i) => b.Amount * unit > FeeShare(fee, count, (ulong)i)).ToArray();
            if(next.Length == eligible.Length)
                break;
            eligible = next;
        }
        return eligible;
    }

    private async Task<bool> PayoutBatch(Balance[] balances, CancellationToken ct)
    {
        var coin = poolConfig.Template.As<ZanoCoinTemplate>();

        var fee = extraConfig.MaxFee.Value;
        var eligible = EligibleBalances(balances, coin.SmallestUnit, extraConfig.KeepTransactionFees ? fee : 0);
        var retained = balances.Length - eligible.Length;
        if(retained > 0)
            logger.Warn(() => $"[{LogCategory}] Retaining {retained} balances below fees or outside atomic precision");
        if(eligible.Length == 0)
            return true;
        balances = eligible;
        var count = (ulong) balances.Length;
        var request = new TransferRequest
        {
            Destinations = new TransferDestination[balances.Length],
            Fee = fee,
            RevealSender = revealPoolAddress,
            HideReceiver = hideMinerAddress
        };
        for(var i = 0; i < balances.Length; i++)
        {
            var balance = balances[i];
            var kind = ZanoAddress.Destination(coin, networkType, balance.Address, poolConfig.Address);
            if(kind == ZanoAddressKind.Invalid || count != 1 && kind != ZanoAddressKind.Standard)
                throw new InvalidDataException("Invalid Zano wallet destination or batch");

            // Allocate an indivisible fee once, in deterministic batch order.
            // Never floor an individual payout or debit a zero-value transfer.
            var atomic = balance.Amount * coin.SmallestUnit;
            var deduction = extraConfig.KeepTransactionFees ? FeeShare(fee, count, (ulong)i) : 0UL;
            if(atomic <= deduction || atomic > ulong.MaxValue || decimal.Truncate(atomic) != atomic)
                throw new InvalidDataException("Zano payout is not representable after fees; retain the balance");
            request.Destinations[i] = new TransferDestination { Address = balance.Address, Amount = (ulong)atomic - deduction };
        }

        var required = balances.Sum(x => x.Amount) + (extraConfig.KeepTransactionFees ? 0 : fee / coin.SmallestUnit);
        if(!await EnsureBalance(required, coin, ct))
            return false;

        await VerifyDaemonAsync(ct);
        await VerifyWalletAsync(ct);
        TrackPayoutSubmission(ct, balances);
        RpcResponse<JToken> response;
        try
        {
            response = await rpcClientWallet.ExecuteAsync<JToken>(logger, ZanoWalletCommands.Transfer, ct, request);
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.PayoutBatch", failure: ex);
            throw new PayoutOutcomeUncertainException("Zano transfer interrupted; reconcile wallet history before retrying", ex);
        }
        return await HandleTransferResponseAsync(response, request, balances);
    }

    #region IPayoutHandler

    public async Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
    {
        Contract.RequiresNonNull(pc);

        poolConfig = pc;
        clusterConfig = cc;
        extraConfig = ZanoDeployment.WalletTerms(pc);

        logger = LogUtil.GetPoolScopedLogger(typeof(ZanoPayoutHandler), pc);

        // configure standard daemon
        var jsonSerializerSettings = ctx.Resolve<JsonSerializerSettings>();

        var daemonEndpoints = pc.Daemons
            .Where(x => string.IsNullOrEmpty(x.Category))
            .Select(x =>
            {
                if(string.IsNullOrEmpty(x.HttpPath))
                    x.HttpPath = ZanoConstants.DaemonRpcLocation;

                return x;
            })
            .ToArray();

        rpcClient = new RpcClient(daemonEndpoints.First(), jsonSerializerSettings, messageBus, pc.Id);

        // configure wallet daemon
        var walletDaemonEndpoints = pc.Daemons
            .Where(x => x.Category?.ToLower() == ZanoConstants.WalletDaemonCategory)
            .Select(x =>
            {
                if(string.IsNullOrEmpty(x.HttpPath))
                    x.HttpPath = ZanoConstants.DaemonRpcLocation;

                return x;
            })
            .ToArray();

        rpcClientWallet = new RpcClient(walletDaemonEndpoints.First(), jsonSerializerSettings, messageBus, pc.Id);

        // detect network
        await VerifyDaemonAsync(ct);
        await VerifyWalletAsync(ct);

        revealPoolAddress = pc.PaymentProcessing.Extra == null || extraConfig.RevealPoolAddress;
        hideMinerAddress = extraConfig?.HideMinerAddress ?? false;
    }

    // Reject fractional atoms even when decimal multiplication of a large
    // reward would otherwise round away the remainder.
    internal static bool TryReward(ulong atoms, ZanoCoinTemplate coin, out decimal amount)
    {
        amount = 0;
        var multiplier = coin.BlockrewardMultiplier;
        var scale = System.Numerics.BigInteger.Pow(10, multiplier.Scale);
        var numerator = new System.Numerics.BigInteger(multiplier * (decimal)scale);
        var result = System.Numerics.BigInteger.DivRem(atoms * numerator, scale, out var remainder);
        if(!remainder.IsZero || result <= 0 || result > ulong.MaxValue)
            return false;
        amount = (decimal)result / coin.SmallestUnit;
        return true;
    }

    // A daemon reply to submitblock is not settlement evidence. Only a
    // well-formed canonical header at the reserved height can decide the row.
    private static bool TryReadCandidateHeader(PoolConfig pool, Block block, JToken result,
        out bool matches, out ulong depth, out ulong reward)
    {
        matches = false;
        depth = reward = 0;
        static bool Integer(JToken token, out ulong value)
        {
            value = 0;
            return token?.Type == JTokenType.Integer && ulong.TryParse(token.ToString(Formatting.None),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        if(block.Status != BlockStatus.Pending || block.PoolId != pool.Id ||
            block.OrdinaryRewardPolicy != OrdinaryRewardPolicy.Capture(pool) ||
            !ZanoJobManager.TryReadProof(block, out var nonce) ||
            result is not JObject reply || reply["status"]?.Type != JTokenType.String || (string)reply["status"] != "OK" ||
            reply["block_header"] is not JObject header ||
            !Integer(header["height"], out var height) || height != block.BlockHeight ||
            !Integer(header["depth"], out depth) || depth > long.MaxValue ||
            header["orphan_status"]?.Type != JTokenType.Boolean || (bool)header["orphan_status"] ||
            header["hash"]?.Type != JTokenType.String || !Stratum.ProofHex.IsExact((string)header["hash"], 64) ||
            !Integer(header["nonce"], out var actualNonce) || !Integer(header["reward"], out reward))
            return false;

        matches = string.Equals((string)header["hash"], block.Hash, StringComparison.OrdinalIgnoreCase);
        return !matches || actualNonce == nonce && reward != 0;
    }

    internal static bool ClassifyCandidate(PoolConfig pool, Block block, JToken result)
    {
        if(!TryReadCandidateHeader(pool, block, result, out var matches, out var depth, out var reward))
            return false;

        if(depth >= ZanoConstants.PayoutMinBlockConfirmations)
        {
            var coin = ZanoDeployment.RequireTerms(pool);
            decimal amount = 0;
            if(matches && !TryReward(reward, coin, out amount))
                return false;
            block.Reward = amount;
            block.Status = matches ? BlockStatus.Confirmed : BlockStatus.Orphaned;
            block.NotifyBlockUnlockedOnUpdate = true;
        }

        block.ConfirmationProgress = Math.Min(1d, (double) depth / ZanoConstants.PayoutMinBlockConfirmations);
        block.NotifyBlockConfirmationProgressOnUpdate = true;
        return true;
    }

    public async Task<Block[]> ClassifyBlocksAsync(IMiningPool pool, Block[] blocks, CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);
        Contract.RequiresNonNull(blocks);
        await VerifyDaemonAsync(ct);

        var pageSize = 100;
        var pageCount = (int) Math.Ceiling(blocks.Length / (double) pageSize);
        var result = new List<Block>();

        for(var i = 0; i < pageCount; i++)
        {
            // get a page full of blocks
            var page = blocks
                .Skip(i * pageSize)
                .Take(pageSize)
                .ToArray();

            // NOTE: monerod does not support batch-requests
            for(var j = 0; j < page.Length; j++)
            {
                var block = page[j];

                var rpcResult = await rpcClient.ExecuteAsync<JToken>(logger,
                    CNC.GetBlockHeaderByHeight, ct,
                    new GetBlockHeaderByHeightRequest
                    {
                        Height = block.BlockHeight
                    });

                if(rpcResult.Error != null)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "ZanoPayoutHandler.ClassifyBlocksAsync", code: rpcResult.Error?.Code);
                    continue;
                }

                // A reconnect may have occurred mid-page. Never classify
                // (including orphaning) against a replacement chain.
                await ZanoDeployment.VerifyChainAsync(poolConfig, rpcClient, logger, ct);
                if(ClassifyCandidate(poolConfig, block, rpcResult.Response))
                    result.Add(block);
                else
                    logger.Warn(() => $"[{LogCategory}] Incomplete Zano evidence for block {block.BlockHeight}; leaving pending");
            }
        }

        return result.ToArray();
    }

    public async Task PayoutAsync(IMiningPool pool, Balance[] balances, CancellationToken ct)
    {
        Contract.RequiresNonNull(balances);

        await TrackPayoutAsync(balances, async () =>
        {
            try
            {
                await PayoutTrackedAsync(balances, ct);
            }
            catch
            {
                // No further wallet RPC after cancellation, identity loss or
                // uncertain delivery. Never replace the original batch outcome.
                if(HasCommittedPayments)
                    WarnWalletSaveUnconfirmed();
                throw;
            }
            if(HasCommittedPayments)
                await StoreWalletAsync(ct);
        }, reportPartialResults: true);
    }

    private async Task PayoutTrackedAsync(Balance[] balances, CancellationToken ct)
    {
        var coin = poolConfig.Template.As<ZanoCoinTemplate>();

#if !DEBUG // ensure we have peers
            var infoResponse = await rpcClient.ExecuteAsync<GetInfoResponse>(logger, CNC.GetInfo, ct);
            if (infoResponse.Error != null || infoResponse.Response == null ||
                infoResponse.Response.IncomingConnectionsCount + infoResponse.Response.OutgoingConnectionsCount < 2)
            {
                logger.Warn(() => $"[{LogCategory}] Payout aborted. Not enough peers (2 required)");
                return;
            }
#endif
        // validate addresses
        balances = balances
            .Where(x =>
            {
                if(ZanoAddress.Destination(coin, networkType, x.Address, poolConfig.Address) != ZanoAddressKind.Invalid)
                    return true;

                logger.Warn(() => $"[{LogCategory}] Excluding payment to invalid Zano address (identity withheld)");
                return false;
            })
            .ToArray();

        if(balances.Length == 0)
            return;

        // simple balances first
        var simpleBalances = balances
            .Where(x => ZanoAddress.Classify(coin, networkType, x.Address) == ZanoAddressKind.Standard)
            .OrderByDescending(x => x.Amount)
            .ThenBy(x => x.Address, StringComparer.Ordinal)
            .ToArray();

        if(simpleBalances.Length > 0)
        {
            var pageSize = extraConfig.MaximumDestinationPerTransfer.Value;
            var pageCount = (int) Math.Ceiling((double) simpleBalances.Length / pageSize);

            logger.Info(() => $"[{LogCategory}] Maximum destinations per transfer: {pageSize}");

            for(var i = 0; i < pageCount; i++)
            {
                var page = simpleBalances
                    .Skip(i * pageSize)
                    .Take(pageSize)
                    .ToArray();

                if(!await PayoutBatch(page, ct))
                    break;
            }
        }
        // Integrated addresses each require a separate transfer.
        var minimumPaymentToPaymentId = Math.Max(extraConfig.MinimumPaymentToPaymentId, poolConfig.PaymentProcessing.MinimumPayment);

        var paymentIdBalances = balances.Except(simpleBalances)
            .Where(x => x.Amount >= minimumPaymentToPaymentId)
            .OrderBy(x => x.Address, StringComparer.Ordinal)
            .ToArray();

        foreach(var balance in paymentIdBalances)
        {
            if(!await PayoutBatch([balance], ct))
                break;
        }

    }

    public double AdjustBlockEffort(double effort)
    {
        return effort;
    }

    #endregion // IPayoutHandler
}
