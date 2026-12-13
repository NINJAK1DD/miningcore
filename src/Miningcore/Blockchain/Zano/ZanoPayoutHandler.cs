using System.Data;
using Autofac;
using AutoMapper;
using Miningcore.Blockchain.Zano.Configuration;
using Miningcore.Blockchain.Zano.DaemonRequests;
using Miningcore.Blockchain.Zano.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Native;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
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
    private bool walletSupportsTransferSplit;
    private bool revealPoolAddress;
    private bool hideMinerAddress;

    protected override string LogCategory => "Zano Payout Handler";

    private async Task<bool> HandleTransferResponseAsync(RpcResponse<TransferResponse> response, params Balance[] balances)
    {
        var coin = poolConfig.Template.As<ZanoCoinTemplate>();

        WalletSubmissionOutcome.ThrowIfUnknown(response.Error,
            ZanoWalletCommands.Transfer);

        if(response.Error == null)
        {
            var txHash = WalletSubmissionOutcome.RequireTransactionId(
                response.Response?.TxHash, ZanoWalletCommands.Transfer);

            logger.Info(() => $"[{LogCategory}] Payment transaction id: {txHash}");

            await PersistPaymentsAsync(balances, txHash);
            NotifyPayoutSuccess(poolConfig.Id, balances, new[] { txHash }, null);
            return true;
        }

        else
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.HandleTransferResponseAsync", code: response.Error?.Code);

            NotifyPayoutFailure(poolConfig.Id, balances, $"Daemon command '{ZanoWalletCommands.Transfer}' returned error: {response.Error.Message} code {response.Error.Code}", null, daemonCode: response.Error.Code);
            return false;
        }
    }

    internal async Task<bool> HandleTransferSplitResponseAsync(RpcResponse<TransferSplitResponse> response, params Balance[] balances)
    {
        if(response == null)
            throw new PayoutOutcomeUncertainException(
                $"{ZanoWalletCommands.TransferSplit} returned no response envelope");

        WalletSubmissionOutcome.ThrowIfUnknown(response.Error,
            ZanoWalletCommands.TransferSplit);

        if(response.Error == null)
        {
            var txHashes = ParseTransferSplitSuccess(response.Response);

            logger.Info(() => $"[{LogCategory}] Split-Payment transaction ids: {string.Join(", ", txHashes)}");

            await PersistPaymentsAsync(balances, txHashes.First());
            NotifyPayoutSuccess(poolConfig.Id, balances, txHashes, null);
            return true;
        }

        else
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.HandleTransferSplitResponseAsync", code: response.Error?.Code);

            NotifyPayoutFailure(poolConfig.Id, balances, $"Daemon command '{ZanoWalletCommands.TransferSplit}' returned error: {response.Error.Message} code {response.Error.Code}", null, daemonCode: response.Error.Code);
            return false;
        }
    }

    internal static string[] ParseTransferSplitSuccess(TransferSplitResponse payload)
    {
        try
        {
            if(payload == null)
                throw new PayoutOutcomeUncertainException(
                    $"{ZanoWalletCommands.TransferSplit} returned success without a response body");

            var transactionIds = payload.TxHashList;

            if(transactionIds == null || transactionIds.Length == 0)
                throw new PayoutOutcomeUncertainException(
                    $"{ZanoWalletCommands.TransferSplit} returned success without transaction identities");

            foreach(var transactionId in transactionIds)
                WalletSubmissionOutcome.RequireTransactionId(transactionId,
                    ZanoWalletCommands.TransferSplit);

            return transactionIds;
        }

        catch(PayoutOutcomeUncertainException)
        {
            throw;
        }

        catch(Exception ex)
        {
            throw new PayoutOutcomeUncertainException(
                $"{ZanoWalletCommands.TransferSplit} returned an unusable successful response", ex);
        }
    }

    private async Task UpdateNetworkTypeAsync(CancellationToken ct)
    {
        if(!networkType.HasValue)
        {
            var infoResponse = await rpcClient.ExecuteAsync(logger, CNC.GetInfo, ct, true);
            var info = infoResponse.Response.ToObject<GetInfoResponse>();

            if(info == null)
                throw new PoolStartupException($"{LogCategory}] Unable to determine network type", poolConfig.Id);

            // chain detection
            if(!string.IsNullOrEmpty(info.NetType))
            {
                switch(info.NetType.ToLower())
                {
                    case "mainnet":
                        networkType = ZanoNetworkType.Main;
                        break;
                    case "testnet":
                        networkType = ZanoNetworkType.Test;
                        break;
                    default:
                        throw new PoolStartupException($"Unsupported net type '{info.NetType}'", poolConfig.Id);
                }
            }

            else
                networkType = info.IsTestnet ? ZanoNetworkType.Test : ZanoNetworkType.Main;
        }
    }

    private async Task<bool> EnsureBalance(decimal requiredAmount, ZanoCoinTemplate coin, CancellationToken ct)
    {
        decimal unlockedBalance = 0.0m;
        decimal balance = 0.0m;

        var responseBalance = await rpcClientWallet.ExecuteAsync<GetBalanceResponse>(logger, ZanoWalletCommands.GetBalance, ct);

        if(responseBalance.Error != null)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.EnsureBalance", code: responseBalance.Error?.Code);
            return false;
        }

        unlockedBalance = responseBalance.Response.UnlockedBalance / coin.SmallestUnit;
        balance = responseBalance.Response.Balance / coin.SmallestUnit;

        if(unlockedBalance < requiredAmount)
        {
            logger.Info(() => $"[{LogCategory}] {FormatAmount(requiredAmount)} unlocked balance required for payment, but only have {FormatAmount(unlockedBalance)} of {FormatAmount(balance)} available yet. Will try again.");
            return false;
        }

        logger.Info(() => $"[{LogCategory}] Current balance is {FormatAmount(unlockedBalance)}");
        return true;
    }

    internal static ulong FeeShare(ulong fee, ulong count, ulong index) =>
        fee / count + (index < fee % count ? 1UL : 0UL);

    private async Task<bool> PayoutBatch(Balance[] balances, CancellationToken ct)
    {
        var coin = poolConfig.Template.As<ZanoCoinTemplate>();

        if(balances.Length == 0)
            return true;

        var fee = extraConfig.MaxFee.Value;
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
            if(!ZanoAddress.TryDestination(coin, networkType, balance.Address, out var address, out var paymentId) ||
                count != 1 && (paymentId != null || ZanoAddress.Classify(coin, networkType, address) != ZanoAddressKind.Standard))
                throw new InvalidDataException("Invalid Zano wallet destination or batch");

            // Allocate an indivisible fee once, in deterministic batch order.
            // Never floor an individual payout or debit a zero-value transfer.
            var atomic = balance.Amount * coin.SmallestUnit;
            var deduction = extraConfig.KeepTransactionFees ? FeeShare(fee, count, (ulong)i) : 0UL;
            if(atomic <= deduction || atomic > ulong.MaxValue || decimal.Truncate(atomic) != atomic)
                throw new InvalidDataException("Zano payout is not representable after fees; retain the balance");
            request.Destinations[i] = new TransferDestination { Address = address, Amount = (ulong)atomic - deduction };
            request.PaymentId = paymentId;
        }

        var required = balances.Sum(x => x.Amount) + (extraConfig.KeepTransactionFees ? 0 : fee / coin.SmallestUnit);
        if(!await EnsureBalance(required, coin, ct))
            return false;

        // send command
        TrackPayoutSubmission(ct, balances);
        var transferResponse = await rpcClientWallet.ExecuteAsync<TransferResponse>(logger, ZanoWalletCommands.Transfer, ct, request);

        // gracefully handle error -4 (transaction would be too large. try /transfer_split)
        if(transferResponse.Error?.Code == -4)
        {
            TrackPayoutSubmissionNotStarted(balances);

            if(walletSupportsTransferSplit)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ZanoPayoutHandler.PayoutBatch", code: transferResponse.Error?.Code);
                logger.Info(() => $"[{LogCategory}] Retrying transfer using {ZanoWalletCommands.TransferSplit}");

                TrackPayoutSubmission(ct, balances);
                var transferSplitResponse = await rpcClientWallet.ExecuteAsync<TransferSplitResponse>(logger, ZanoWalletCommands.TransferSplit, ct, request);

                return await HandleTransferSplitResponseAsync(transferSplitResponse, balances);
            }
        }

        return await HandleTransferResponseAsync(transferResponse, balances);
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
        await UpdateNetworkTypeAsync(ct);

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
    internal static bool ClassifyCandidate(PoolConfig pool, Block block, JToken result)
    {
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
            !Integer(header["depth"], out var depth) || depth > long.MaxValue ||
            header["orphan_status"]?.Type != JTokenType.Boolean || (bool)header["orphan_status"] ||
            header["hash"]?.Type != JTokenType.String || !Stratum.ProofHex.IsExact((string)header["hash"], 64) ||
            !Integer(header["nonce"], out var actualNonce) || !Integer(header["reward"], out var reward))
            return false;

        var matches = string.Equals((string)header["hash"], block.Hash, StringComparison.OrdinalIgnoreCase);
        if(matches && (actualNonce != nonce || reward == 0))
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

        await TrackPayoutAsync(balances, () => PayoutTrackedAsync(balances, ct));

        // save wallet
        await rpcClientWallet.ExecuteAsync<JToken>(logger, ZanoWalletCommands.Store, ct);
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
                if(ZanoAddress.TryDestination(coin, networkType, x.Address, out _, out _))
                    return true;

                logger.Warn(() => $"[{LogCategory}] Excluding payment to invalid Zano address (identity withheld)");
                return false;
            })
            .ToArray();

        if(balances.Length == 0)
            return;

        var probe = await rpcClientWallet.ExecuteAsync<TransferResponse>(logger, ZanoWalletCommands.TransferSplit, ct);
        WalletSubmissionOutcome.RequireRejectedProbe(probe.Error, ZanoWalletCommands.TransferSplit, hasNoTransferArguments: true);
        walletSupportsTransferSplit = probe.Error.Code != ZanoConstants.RpcMethodNotFound;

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
        // balances with paymentIds
        var minimumPaymentToPaymentId = Math.Max(extraConfig.MinimumPaymentToPaymentId, poolConfig.PaymentProcessing.MinimumPayment);

        var paymentIdBalances = balances.Except(simpleBalances)
            .Where(x => x.Amount >= minimumPaymentToPaymentId)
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
