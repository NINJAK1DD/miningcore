using System.Collections.Concurrent;
using System.Globalization;
using Autofac;
using AutoMapper;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.Bitcoin.MergedMining;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Block = Miningcore.Persistence.Model.Block;
using DaemonBlock = Miningcore.Blockchain.Bitcoin.DaemonResponses.Block;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Bitcoin;

internal sealed class BitcoinDirectSettlementMismatchException : Exception
{
    public BitcoinDirectSettlementMismatchException(string message) :
        base(message)
    {
    }
}

[CoinFamily(CoinFamily.Bitcoin, CoinFamily.Nexa)]
public class BitcoinPayoutHandler : PayoutHandlerBase,
    IPayoutHandler
{
    internal enum BlockActivity
    {
        Active,
        Inactive,
        Unavailable,
    }

    public BitcoinPayoutHandler(
        IComponentContext ctx,
        IConnectionFactory cf,
        IMapper mapper,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo,
        IPaymentRepository paymentRepo,
        IMasterClock clock,
        IMessageBus messageBus,
        IActiveBlockGracePeriodTracker activeBlockGracePeriodTracker) :
        base(cf, mapper, shareRepo, blockRepo, balanceRepo, paymentRepo, clock, messageBus)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);
        Contract.RequiresNonNull(activeBlockGracePeriodTracker);

        this.ctx = ctx;
        this.activeBlockGracePeriodTracker = activeBlockGracePeriodTracker;
    }

    protected readonly IComponentContext ctx;
    private readonly IActiveBlockGracePeriodTracker activeBlockGracePeriodTracker;
    protected RpcClient rpcClient;
    protected BitcoinPoolConfigExtra extraPoolConfig;
    protected BitcoinDaemonEndpointConfigExtra extraPoolEndpointConfig;
    protected BitcoinPoolPaymentProcessingConfigExtra extraPoolPaymentProcessingConfig;

    private int payoutDecimalPlaces = 4;
    private CoinTemplate coin;
    private int minConfirmations;
    private static readonly TimeSpan UncertainBlockLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan PayoutVerificationRetryDelay = TimeSpan.FromSeconds(1);
    private const int MinimumDefinitiveMisses = 3;
    private const int PayoutVerificationAttempts = 3;

    internal static bool IsUnknownWalletSubmission(JsonRpcError error) =>
        WalletSubmissionOutcome.IsUnknown(error);

    protected virtual Task<RpcResponse<string>> SendManyAsync(object[] args,
        CancellationToken ct) =>
        rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.SendMany, ct, args);

    protected virtual Task<RpcResponse<string>> SendToAddressAsync(object[] args,
        CancellationToken ct) =>
        rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.SendToAddress, ct, args);

    protected virtual Task<RpcResponse<JToken>> UnlockWalletAsync(string password,
        CancellationToken ct) =>
        rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.WalletPassphrase, ct,
            new object[]
            {
                password,
                5, // unlock for N seconds
            });

    protected virtual Task<RpcResponse<JToken>> GetMempoolEntryAsync(string txId,
        CancellationToken ct) =>
        rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.GetMempoolEntry, ct,
            new object[] { txId });

    protected virtual Task<RpcResponse<Transaction>> GetWalletTransactionAsync(string txId,
        CancellationToken ct) =>
        rpcClient.ExecuteAsync<Transaction>(logger, BitcoinCommands.GetTransaction, ct,
            new object[] { txId });

    protected virtual Task DelayPayoutVerificationAsync(TimeSpan delay, CancellationToken ct) =>
        Task.Delay(delay, ct);

    // Acceptance checks share one additional budget once persistence completes and shutdown is observed.
    protected virtual TimeSpan PostCancellationVerificationGracePeriod =>
        TimeSpan.FromSeconds(15);

    protected override string LogCategory => "Bitcoin Payout Handler";

    #region IPayoutHandler

    public virtual Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
    {
        Contract.RequiresNonNull(pc);

        poolConfig = pc;
        clusterConfig = cc;

        extraPoolConfig = pc.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>();
        extraPoolEndpointConfig = pc.Extra.SafeExtensionDataAs<BitcoinDaemonEndpointConfigExtra>();
        extraPoolPaymentProcessingConfig = pc.PaymentProcessing.Extra.SafeExtensionDataAs<BitcoinPoolPaymentProcessingConfigExtra>();

        coin = poolConfig.Template.As<CoinTemplate>();
        // Derived families such as BLAKE2b have their own maturity policy, where
        // zero means no additional operator delay. Validate only shared classifiers.
        minConfirmations = BitcoinConfirmationPolicy.UsesSharedClassification(coin)
            ? BitcoinConfirmationPolicy.Resolve(pc)
            : extraPoolConfig?.MinimumConfirmations ??
                (coin as BitcoinTemplate)?.CoinbaseMinConfimations ?? BitcoinConstants.CoinbaseMinConfimations;
        if(coin is BitcoinTemplate bitcoinTemplate)
        {
            payoutDecimalPlaces = bitcoinTemplate.PayoutDecimalPlaces ?? 4;
        }

        logger = LogUtil.GetPoolScopedLogger(typeof(BitcoinPayoutHandler), pc);

        var jsonSerializerSettings = ctx.Resolve<JsonSerializerSettings>();
        rpcClient = new RpcClient(pc.Daemons.First(), jsonSerializerSettings, messageBus, pc.Id);

        return Task.CompletedTask;
    }

    public virtual async Task<Block[]> ClassifyBlocksAsync(IMiningPool pool, Block[] blocks, CancellationToken ct)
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

            var directBlocks = page.Where(IsDirectCoinbaseSettlement)
                .ToArray();
            foreach(var directBlock in directBlocks)
            {
                try
                {
                    var classified = await ClassifyDirectCoinbaseBlockAsync(
                        directBlock, ct);
                    if(classified)
                        result.Add(directBlock);
                }
                catch(TimeoutException ex) when(poolConfig?.Coin == "bitcoin-cash")
                {
                    if(RotateCashScan(directBlock, clock.Now))
                        result.Add(directBlock);
                    // A warming-up or temporarily unreachable BCHN cannot
                    // establish a contradictory settlement fact for this row.
                    if(ex is not BitcoinCashDirect.RpcDisabledException)
                        logger.Warn(() => $"[{LogCategory}] BCH settlement lookup temporarily unavailable; retaining block {directBlock.BlockHeight} for retry");
                }
                catch(Exception ex) when(IsCorruptPersistedDirectEvidence(ex) ||
                    poolConfig?.Coin == "bitcoin-cash" && ex is BitcoinDirectSettlementMismatchException)
                {
                    ClearDirectSettlementMismatchGrace(directBlock);
                    directBlock.Status = BlockStatus.Quarantined;
                    if(!string.Equals(directBlock.DirectSubmissionState,
                           BitcoinDirectSubmission.LegacyObserved,
                           StringComparison.Ordinal))
                        directBlock.DirectSubmissionState =
                            BitcoinDirectSubmission.Quarantined;
                    directBlock.DirectSettlementLastChecked = clock.Now;
                    directBlock.NotifyBlockFoundOnUpdate = false;
                    directBlock.NotifyBlockConfirmationProgressOnUpdate = false;
                    directBlock.NotifyBlockUnlockedOnUpdate = false;
                    if(poolConfig?.Coin == "bitcoin-cash")
                        NotifyCashQuarantine(directBlock);
                    result.Add(directBlock);
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.ClassifyBlocksAsync", failure: ex);
                }
            }

            page = page.Where(block => !IsDirectCoinbaseSettlement(block))
                .ToArray();
            if(page.Length == 0)
                continue;

            // These records were handled by marker reconciliation this cycle,
            // including unavailable lookups. Wallet classification waits for a retry.
            var deferredWalletBlocks = new HashSet<Block>();

            foreach(var block in page)
            {
                block.CustodialClassificationIdentity = CustodialBlockIdentity.Capture(block);
                string blockHash=null;
                string claimedParentBlock = null;
                var definitiveMisses = 0;
                var claimMissKind = AuxPowBlockConfirmation.ClaimMissKind.Absence;
                var marker = block.TransactionConfirmationData;
                var reserved = AuxPowBlockConfirmation.IsReservation(marker);
                if(reserved)
                {
                    deferredWalletBlocks.Add(block);
                    marker = marker[AuxPowBlockConfirmation.ReservationPrefix.Length..];
                }
                const string replacedBy=":replaced-by:";
                var suffix=marker?.IndexOf(replacedBy,StringComparison.Ordinal) ?? -1;
                if(block.IsMergedReward && suffix>=0)
                {
                    // An intermediate release could persist a terminal marker as
                    // pending. It is never a wallet txid or proof on its own.
                    deferredWalletBlocks.Add(block);
                    var original=marker[..suffix];
                    var replacement=marker[(suffix+replacedBy.Length)..];
                    ResetCustodialNotificationFlags(block);
                    var valid=block.WinningAccountingId.HasValue && Stratum.ProofHex.IsExact(replacement,64) &&
                        (block.Type=="merged-parent-uncertain" && AuxPowBlockConfirmation.TryGetParentUncertain(original,out blockHash,out _) ||
                         block.Type=="auxpow-claim" && AuxPowBlockConfirmation.TryGetClaim(original,out blockHash,out claimedParentBlock,out _) &&
                            Stratum.ProofHex.IsExact(claimedParentBlock,160) ||
                         block.Type=="auxpow" && AuxPowBlockConfirmation.TryGetPendingBlockHash(original,out blockHash));
                    var originalBlock=valid && string.Equals(blockHash,block.Hash,StringComparison.OrdinalIgnoreCase)
                        ? await GetCustodialBlockAsync(blockHash,ct) : null;
                    if((originalBlock?.Error?.Code==-5 || IsExpectedBlock(originalBlock,blockHash) &&
                        originalBlock.Response.Height==block.BlockHeight && originalBlock.Response.Confirmations<0) &&
                        string.Equals(await MatureReplacementAsync(block,blockHash,ct),replacement,StringComparison.OrdinalIgnoreCase))
                    {
                        block.Status=BlockStatus.Orphaned;
                        block.Reward=0;
                    }
                    else DeferCustodialEvidence(block,"merged-replacement-unverified");
                    result.Add(block);
                    continue;
                }
                var isAcceptedMarker = AuxPowBlockConfirmation.TryGetPendingBlockHash(
                    marker, out blockHash, out definitiveMisses);
                var isAuxPowClaim = !isAcceptedMarker && AuxPowBlockConfirmation.TryGetClaim(
                    marker, out blockHash, out claimedParentBlock,
                    out definitiveMisses, out claimMissKind);
                var isParentUncertain = !isAcceptedMarker && !isAuxPowClaim &&
                    AuxPowBlockConfirmation.TryGetParentUncertain(
                        marker, out blockHash, out definitiveMisses);

                if(!isAcceptedMarker && !isAuxPowClaim && !isParentUncertain)
                    continue;

                // This entire pass belongs to marker reconciliation. Mutating a
                // marker into terminal evidence cannot turn it into a wallet txid.
                deferredWalletBlocks.Add(block);
                var response = await GetCustodialBlockAsync(blockHash, ct);
                if(response == null)
                {
                    ResetCustodialNotificationFlags(block);
                    DeferCustodialEvidence(block, "chain-activity-unverified");
                    result.Add(block);
                    continue;
                }
                var blockIsKnown = IsExpectedBlock(response, blockHash);
                var blockIsActive = IsActiveBlock(response, blockHash);

                if(blockIsKnown && !blockIsActive && response.Response?.Confirmations < 0)
                {
                    block.Status = BlockStatus.Orphaned;
                    block.Reward = 0;
                    result.Add(block);
                    logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} [{blockHash}] is known by the daemon but is not active");

                    if(!isAuxPowClaim && !isParentUncertain)
                        block.NotifyBlockUnlockedOnUpdate = true;

                    continue;
                }

                if((reserved || block.WinningAccountingId.HasValue) &&
                    (!blockIsActive || (isAuxPowClaim && !Stratum.ProofHex.IsExact(response.Response?.AuxPow?.ParentBlock,160))))
                {
                    ResetCustodialNotificationFlags(block);
                    // A sender may have died before issuing its RPC. A lookup miss
                    // alone proves nothing; require a different, mature active block
                    // at precisely the reserved height before advancing the round.
                    if(response.Error?.Code == -5 && await MatureReplacementAsync(block,blockHash,ct) is {} replacement)
                    {
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        block.TransactionConfirmationData += ":replaced-by:" + replacement;
                        result.Add(block);
                        continue;
                    }
                    DeferCustodialEvidence(block, "merged-submission-outcome-unverified");
                    result.Add(block);
                    continue;
                }

                if(isAuxPowClaim && blockIsActive)
                {
                    var acceptedParentBlock = response.Response?.AuxPow?.ParentBlock;
                    // A partial response is not a competing proof. Nor can repeated
                    // missing evidence release a pooled winning-share reservation.
                    if(!Stratum.ProofHex.IsExact(claimedParentBlock,160) ||
                        (!Stratum.ProofHex.IsExact(acceptedParentBlock,160) &&
                         (block.WinningAccountingId.HasValue || !string.IsNullOrEmpty(acceptedParentBlock))))
                    {
                        DeferCustodialEvidence(block,"active-block-parent-proof-missing");
                        result.Add(block);
                        continue;
                    }
                    if(string.IsNullOrEmpty(acceptedParentBlock))
                    {
                        var nextMiss = claimMissKind == AuxPowBlockConfirmation.ClaimMissKind.MissingProof
                            ? definitiveMisses + 1
                            : 1;

                        if(nextMiss >= MinimumDefinitiveMisses &&
                            clock.Now - block.Created >= UncertainBlockLifetime)
                        {
                            block.Status = BlockStatus.Orphaned;
                            block.Reward = 0;
                            result.Add(block);
                            logger.Warn(() => $"[{LogCategory}] DOGE block {block.BlockHeight} [{blockHash}] repeatedly did not expose auxpow.parentblock; expiring claim");
                        }
                        else
                        {
                            block.TransactionConfirmationData =
                                AuxPowBlockConfirmation.CreateClaim(blockHash,
                                    claimedParentBlock, nextMiss,
                                    AuxPowBlockConfirmation.ClaimMissKind.MissingProof);
                            result.Add(block);
                            logger.Warn(() => $"[{LogCategory}] DOGE block {block.BlockHeight} [{blockHash}] did not expose auxpow.parentblock; claim remains pending after proof-miss {nextMiss}");
                        }

                        continue;
                    }

                    if(!string.Equals(acceptedParentBlock, claimedParentBlock,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        result.Add(block);
                        logger.Info(() => $"[{LogCategory}] AuxPoW claim for block {block.BlockHeight} [{blockHash}] lost to a different parent proof");
                        continue;
                    }

                    var finalized = await GetFinalizedAuxPowBlockAsync(block.PoolId, blockHash, ct);
                    if(finalized != null && finalized.Id != block.Id)
                    {
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        result.Add(block);
                        logger.Info(() => $"[{LogCategory}] AuxPoW claim for block {block.BlockHeight} [{blockHash}] superseded by finalized block record {finalized.Id}");
                        continue;
                    }

                    block.Type = "auxpow";
                    block.NotifyBlockFoundOnUpdate = true;
                }

                var coinbaseTransaction = blockIsActive
                    ? response.Response?.Transactions?.FirstOrDefault()
                    : null;

                if(string.IsNullOrEmpty(coinbaseTransaction))
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ClassifyBlocksAsync", code: response.Error?.Code);

                    if(blockIsActive)
                    {
                        if(isAuxPowClaim)
                        {
                            block.TransactionConfirmationData =
                                AuxPowBlockConfirmation.CreatePending(blockHash);
                            result.Add(block);
                            logger.Warn(() => $"[{LogCategory}] AuxPoW claim for active block {block.BlockHeight} [{blockHash}] matched the accepted parent proof but coinbase transaction data is unavailable; finalized marker remains pending");
                        }
                        else if(isAcceptedMarker && definitiveMisses > 0)
                        {
                            block.TransactionConfirmationData =
                                AuxPowBlockConfirmation.CreatePending(blockHash);
                            result.Add(block);
                            logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} [{blockHash}] is active; reset historical absence miss count while coinbase transaction data remains unavailable");
                        }
                        else if(isParentUncertain && definitiveMisses > 0)
                        {
                            block.TransactionConfirmationData =
                                AuxPowBlockConfirmation.CreateParentUncertain(blockHash);
                            result.Add(block);
                            logger.Info(() => $"[{LogCategory}] Parent block {block.BlockHeight} [{blockHash}] is active; reset historical absence miss count while coinbase transaction data remains unavailable");
                        }

                        continue;
                    }

                    if((isAcceptedMarker || isAuxPowClaim || isParentUncertain) &&
                        response.Error?.Code == -5)
                    {
                        var nextMiss = isAuxPowClaim &&
                            claimMissKind != AuxPowBlockConfirmation.ClaimMissKind.Absence
                                ? 1
                                : definitiveMisses + 1;

                        if(nextMiss >= MinimumDefinitiveMisses &&
                            clock.Now - block.Created >= UncertainBlockLifetime)
                        {
                            block.Status = BlockStatus.Orphaned;
                            block.Reward = 0;
                            logger.Info(() => $"[{LogCategory}] Uncertain block {block.BlockHeight} [{blockHash}] expired after {nextMiss} definitive misses");

                            if(isAcceptedMarker)
                                block.NotifyBlockUnlockedOnUpdate = true;
                        }
                        else
                        {
                            block.TransactionConfirmationData = isAcceptedMarker
                                ? AuxPowBlockConfirmation.CreatePending(blockHash, nextMiss)
                                : isAuxPowClaim
                                    ? AuxPowBlockConfirmation.CreateClaim(blockHash,
                                        claimedParentBlock, nextMiss)
                                    : AuxPowBlockConfirmation.CreateParentUncertain(blockHash, nextMiss);
                            logger.Info(() => $"[{LogCategory}] Uncertain block {block.BlockHeight} [{blockHash}] remains pending after definitive miss {nextMiss}");
                        }

                        result.Add(block);
                    }

                    continue;
                }

                if(isParentUncertain)
                {
                    block.Type = "merged-parent";
                    block.NotifyBlockFoundOnUpdate = true;
                }

                block.TransactionConfirmationData = coinbaseTransaction;
                result.Add(block);
                logger.Info(() => $"[{LogCategory}] Reconciled accepted auxiliary block {block.BlockHeight} [{blockHash}] to coinbase transaction {coinbaseTransaction}");
            }

            var classifiablePage = page
                .Where(block => !deferredWalletBlocks.Contains(block) &&
                    !AuxPowBlockConfirmation.TryGetPendingBlockHash(
                        block.TransactionConfirmationData, out _) &&
                    !AuxPowBlockConfirmation.TryGetClaim(
                        block.TransactionConfirmationData, out _, out _, out _) &&
                    !AuxPowBlockConfirmation.TryGetParentUncertain(
                        block.TransactionConfirmationData, out _, out _))
                .ToArray();

            if(classifiablePage.Length == 0)
                continue;

            // build command batch (block.TransactionConfirmationData is the hash of the blocks coinbase transaction)
            RpcResponse<JToken>[] results;
            try
            {
                ct.ThrowIfCancellationRequested();
                results = await GetTransactionsAsync(classifiablePage, ct);
                ct.ThrowIfCancellationRequested();
                if(results == null || results.Length != classifiablePage.Length || results.Any(x => x == null))
                    throw new JsonSerializationException("Custodial wallet batch is incomplete");
                foreach(var response in results)
                    RethrowUnexpectedRpcFailure(response.Error, ct);
            }
            catch(Exception ex) when(IsRecoverableCustodialRpcFailure(ex, ct))
            {
                foreach(var block in classifiablePage)
                {
                    ResetCustodialNotificationFlags(block);
                    DeferCustodialEvidence(block, "wallet-rpc-unavailable");
                    result.Add(block);
                }
                continue;
            }

            for(var j = 0; j < results.Length; j++)
            {
                var cmdResult = results[j];

                var block = classifiablePage[j];
                ResetCustodialNotificationFlags(block);

                Transaction transactionInfo = null;
                try
                {
                    if(cmdResult.Error == null)
                        transactionInfo = cmdResult.Response?.ToObject<Transaction>();
                }
                catch(Exception ex) when(ex is JsonException or FormatException or OverflowException or ArgumentException)
                {
                    // A malformed wallet observation is not proof of an orphan.
                    // Keep previously persisted reward/coinbase evidence for retry.
                    result.Add(block);
                    DeferCustodialEvidence(block, "wallet-response-malformed");
                    continue;
                }

                // check error
                if(cmdResult.Error != null)
                {
                    // A wallet miss only proves an orphan when the chain also
                    // reports the exact block as inactive.
                    if(cmdResult.Error.Code == -5)
                    {
                        var activity = SupportsActiveBlockGrace(block)
                            ? await GetBlockActivityAsync(block.Hash, ct)
                            : BlockActivity.Unavailable;

                        if(activity == BlockActivity.Active)
                        {
                            result.Add(block);
                            DeferCustodialEvidence(block, "active-block-wallet-transaction-missing");
                            continue;
                        }

                        if(activity == BlockActivity.Unavailable)
                        {
                            result.Add(block);
                            DeferCustodialEvidence(block, "wallet-missing-chain-unavailable");
                            continue;
                        }

                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        result.Add(block);
                        ClearUnavailableActiveBlockGrace(block);

                        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Info, "BitcoinPayoutHandler.ClassifyBlocksAsync");

                        block.NotifyBlockUnlockedOnUpdate = true;
                    }

                    else
                    {
                        DeferCustodialEvidence(block, "wallet-rpc-error");
                        result.Add(block);
                    }
                }

                // Missing wallet details require the same independent chain check.
                else if(transactionInfo?.Details == null || transactionInfo.Details.Length == 0)
                {
                    var activity = SupportsActiveBlockGrace(block)
                        ? await GetBlockActivityAsync(block.Hash, ct)
                        : BlockActivity.Unavailable;

                    if(activity == BlockActivity.Active)
                    {
                        result.Add(block);
                        DeferCustodialEvidence(block, "active-block-wallet-details-missing");
                        continue;
                    }

                    if(activity == BlockActivity.Unavailable)
                    {
                        result.Add(block);
                        DeferCustodialEvidence(block, "wallet-details-missing-chain-unavailable");
                        continue;
                    }

                    block.Status = BlockStatus.Orphaned;
                    block.Reward = 0;
                    result.Add(block);
                    ClearUnavailableActiveBlockGrace(block);

                    logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned due to missing tx details");

                    block.NotifyBlockUnlockedOnUpdate = true;
                }

                else
                {
                    var category = transactionInfo.Details[0]?.Category;
                    switch(category)
                    {
                        case "immature":
                        case "generate":
                            await ClassifyCustodialRewardAsync(block, transactionInfo,
                                cmdResult.Response, category, ct);
                            result.Add(block);
                            break;

                        case "orphan":
                            if(!SupportsActiveBlockGrace(block) ||
                                await GetBlockActivityAsync(block.Hash, ct) != BlockActivity.Inactive)
                            {
                                DeferCustodialEvidence(block, "wallet-orphan-chain-unverified");
                                result.Add(block);
                                break;
                            }
                            ClearUnavailableActiveBlockGrace(block);

                            logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned. Category: {transactionInfo.Details[0].Category}");

                            block.Status = BlockStatus.Orphaned;
                            block.Reward = 0;
                            result.Add(block);

                            block.NotifyBlockUnlockedOnUpdate = true;
                            break;

                        default:
                            // Unknown or contradictory wallet categories are not
                            // authoritative evidence that the reward was orphaned.
                            DeferCustodialEvidence(block, "wallet-category-unsupported");
                            result.Add(block);
                            break;
                    }
                }
            }
        }

        // Marker reconciliation can terminate before wallet classification. Its
        // earlier transport-failure episode must not survive a terminal outcome.
        foreach(var block in result.Where(x => x.Status != BlockStatus.Pending && !IsDirectCoinbaseSettlement(x)))
        {
            // Orphans have no remaining settlement progress. Normalize every
            // terminal path, including markers that bypass wallet classification.
            if(block.Status == BlockStatus.Orphaned)
            {
                block.ConfirmationProgress = 0;
                block.NotifyBlockConfirmationProgressOnUpdate = false;
            }
            ClearUnavailableActiveBlockGrace(block);
        }
        return result.ToArray();
    }

    private async Task ClassifyCustodialRewardAsync(Block block, Transaction transaction,
        JToken evidence, string category, CancellationToken ct)
    {
        // JSON.NET accepts numeric strings and rounds fractional values for int
        // properties. Neither is valid confirmation evidence for settlement.
        block.Status = BlockStatus.Pending;
        var failure = CustodialEvidenceFailure(block, transaction, evidence, category);
        if(failure != null)
        {
            DeferCustodialEvidence(block, failure);
            return;
        }

        // Wallet top-level credit is zero until coinbase maturity. Preserve the
        // recorded candidate reward rather than erase it or infer output ownership.
        if(category == "generate")
            block.Reward = transaction.Amount;
        // Reserve 100% for actual settlement eligibility, including wallet maturity.
        var progress = Math.Min(0.999d,
            (double) transaction.Confirmations / minConfirmations);
        block.NotifyBlockConfirmationProgressOnUpdate = progress != block.ConfirmationProgress;
        block.ConfirmationProgress = progress;

        if(category != "generate" || transaction.Confirmations < minConfirmations)
        {
            ClearUnavailableActiveBlockGrace(block);
            return;
        }

        // Independently bind the wallet reward to the active block's coinbase.
        // Unavailable or contradictory observations remain retryable, never payable.
        var response = await GetCustodialBlockAsync(block.Hash, ct);
        failure = ClassifyBlockActivity(response, block.Hash) != BlockActivity.Active
            ? "chain-activity-unverified"
            : response.Response.Confirmations < minConfirmations ? "chain-depth-below-policy"
            : response.Response.Height != block.BlockHeight ? "chain-height-mismatch"
            : !string.Equals(response.Response.Transactions?.FirstOrDefault(),
                block.TransactionConfirmationData, StringComparison.OrdinalIgnoreCase)
                ? "chain-coinbase-mismatch" : null;
        if(failure != null)
        {
            DeferCustodialEvidence(block, failure);
            return;
        }

        if(block.Type=="auxpow" && block.WinningAccountingId is {Version:8} expected)
        {
            var header=response.Response.AuxPow?.ParentBlock;
            if(!Stratum.ProofHex.IsExact(header,160))
            {
                DeferCustodialEvidence(block,"active-block-parent-proof-missing");
                return;
            }
            if(AuxPowBlockConfirmation.WinningProofId(header)!=expected)
            {
                block.Status=BlockStatus.Quarantined;
                block.TransactionConfirmationData=AuxPowBlockConfirmation.Conflict("accepted",
                    block.TransactionConfirmationData,"different-active-parent:"+header);
                ResetCustodialNotificationFlags(block);
                return;
            }
        }
        ClearUnavailableActiveBlockGrace(block);
        block.Status = BlockStatus.Confirmed;
        block.ConfirmationProgress = 1;
        block.NotifyBlockConfirmationProgressOnUpdate = false;
        block.NotifyBlockUnlockedOnUpdate = true;
        logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} worth {FormatAmount(block.Reward)} is eligible for custodial settlement; awaiting database commit");
    }

    private string CustodialEvidenceFailure(Block block, Transaction transaction,
        JToken evidence, string category)
    {
        // Return only fixed reason codes: daemon text and payloads may contain secrets.
        if(evidence?["confirmations"]?.Type != JTokenType.Integer || transaction.Confirmations <= 0)
            return "wallet-confirmations-invalid";
        if(minConfirmations <= 0) return "confirmation-policy-invalid";
        if(evidence?["generated"]?.Type != JTokenType.Boolean || !transaction.Generated)
            return "wallet-generated-invalid";
        if(evidence?["blockindex"]?.Type != JTokenType.Integer || transaction.BlockIndex != 0)
            return "wallet-coinbase-index-invalid";
        if(evidence?["amount"]?.Type is not (JTokenType.Integer or JTokenType.Float) ||
           transaction.Amount < 0 || (category == "generate" && transaction.Amount == 0))
            return "wallet-amount-invalid";
        if(transaction.WalletConflicts is { Length: > 0 }) return "wallet-conflicts";
        if(string.IsNullOrEmpty(block.TransactionConfirmationData) ||
            !string.Equals(transaction.TxId, block.TransactionConfirmationData, StringComparison.OrdinalIgnoreCase))
            return "wallet-transaction-identity-mismatch";
        if(string.IsNullOrEmpty(block.Hash) ||
            !string.Equals(transaction.BlockHash, block.Hash, StringComparison.OrdinalIgnoreCase))
            return "wallet-block-identity-mismatch";
        if(transaction.Details.Any(detail => detail == null || detail.Category != category))
            return "wallet-categories-inconsistent";
        return null;
    }

    internal static bool IsDirectCoinbaseSettlement(Block block) =>
        string.Equals(block?.SettlementMode,
            BitcoinDirectCoinbaseSettlement.Mode,
            StringComparison.Ordinal);

    protected virtual Task<RpcResponse<JToken>> GetDirectSettlementBlockAsync(
        string blockHash, CancellationToken ct) =>
        rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.GetBlock, ct,
            new object[] { blockHash, 2 });

    protected virtual Task<RpcResponse<JToken>> SubmitDirectSettlementBlockAsync(
        string blockHex, CancellationToken ct) =>
        rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.SubmitBlock, ct,
            new object[] { blockHex });

    // At most 4 MB of transactions (at least 65 bytes each) fit in our BCH
    // candidates. Allow space for that many hex IDs, not a fully decoded
    // block. The coinbase has at most 64 recipients plus the finder.
    private static readonly RpcResponseLimits CashBlockLimits = new(8 * 1024 * 1024, 128);
    private static readonly RpcResponseLimits CashCoinbaseLimits = new(256 * 1024, 128);

    internal static Task<(bool Changed, int? ActiveDepth)> ResolveCashFromNodeAsync(
        Block block, RpcClient rpc, NLog.ILogger logger, Func<Task<RpcResponse<JToken>>> submit,
        DateTime now, CancellationToken ct) =>
        ResolveCashAsync(block,
            () => rpc.ExecuteBoundedAsync<JToken>(logger, BitcoinCommands.GetBlock, ct,
                CashBlockLimits, new object[] { block.Hash, 1 }),
            txid => rpc.ExecuteBoundedAsync<JToken>(logger, "getrawtransaction", ct,
                CashCoinbaseLimits, new object[] { txid, true, block.Hash }),
            submit, now, logger, ct);

    // Startup and periodic recovery use the same lookup-first decision. The
    // caller validates the persisted projection before entering this method.
    internal static async Task<(bool Changed, int? ActiveDepth)> ResolveCashAsync(
        Block block, Func<Task<RpcResponse<JToken>>> lookup,
        Func<string, Task<RpcResponse<JToken>>> lookupCoinbase,
        Func<Task<RpcResponse<JToken>>> submit, DateTime now, NLog.ILogger logger, CancellationToken ct)
    {
        var replay = BitcoinDirectSubmission.RequiresReplay(block.DirectSubmissionState);
        var response = await lookup();
        ct.ThrowIfCancellationRequested();
        var attempted = false;
        var expired = block.DirectSubmissionAttempts >= BitcoinDirectSubmission.MinimumDefinitiveMisses &&
            now - block.Created >= BitcoinDirectSubmission.UncertainLifetime;
        RpcResponse<JToken> sent = null;
        if(replay && MissingCashBody(response))
        {
            if(expired)
            {
                block.Status = BlockStatus.Quarantined;
                block.DirectSubmissionState = BitcoinDirectSubmission.Quarantined;
                block.DirectSettlementLastChecked = now;
                return (true, null);
            }
            attempted = true;
            sent = await submit();
            response = await lookup();
            ct.ThrowIfCancellationRequested();
        }

        int? depth = null;
        RpcResponse<JToken> transaction = null;
        Exception incomplete = null;
        if(response is { Error: null, Response: JObject document })
        {
            try
            {
                var value = ReadCashConfirmationDepth(block, document);
                if(value != 0)
                {
                    if(document["tx"] is not JArray { Count: > 0 } ids ||
                       ids[0].Type != JTokenType.String || ids[0].Value<string>() is not { Length: 64 } id ||
                       !IsCanonicalLowerHex(id) || id.All(c => c == '0'))
                        throw new InvalidDataException("BCHN did not supply a coinbase ID");
                    if(!string.Equals(id, block.TransactionConfirmationData, StringComparison.OrdinalIgnoreCase))
                        throw new BitcoinDirectSettlementMismatchException("BCHN coinbase ID differs from the reserved candidate");

                    // Only the block lookup can justify replay or count a miss.
                    // A transaction error (including -5) or reorg between the
                    // two reads leaves evidence incomplete until the next pass.
                    transaction = await lookupCoinbase(id);
                    ct.ThrowIfCancellationRequested();
                    if(transaction is not { Error: null, Response: JObject coinbase } ||
                       coinbase["txid"]?.Type != JTokenType.String || coinbase.Value<string>("txid") != id ||
                       coinbase["blockhash"]?.Type != JTokenType.String ||
                       !string.Equals(coinbase.Value<string>("blockhash"), block.Hash, StringComparison.OrdinalIgnoreCase) ||
                       coinbase["in_active_chain"]?.Type != JTokenType.Boolean ||
                       coinbase.Value<bool>("in_active_chain") != (value > 0) ||
                       (value > 0 && (coinbase["confirmations"]?.Type != JTokenType.Integer ||
                           coinbase.Value<int>("confirmations") != value)))
                        throw new InvalidDataException("BCHN did not corroborate the block-scoped coinbase");

                    VerifyDirectCoinbaseTransaction(block, document, coinbase);
                    depth = value;
                }
            }
            catch(Exception ex) when(IsMalformedDirectDaemonData(ex))
            {
                // Incomplete daemon data is not corrupt stored evidence. A
                // well-formed contradiction instead escapes to quarantine.
                incomplete = ex;
            }
        }

        if(!depth.HasValue)
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ResolveCashAsync",
                failure: incomplete, code: transaction?.Error?.Code ?? response?.Error?.Code,
                poolId: block.PoolId, stage: RpcConsumerDiagnostics.Stage.Unavailable);

        if(replay && (attempted || depth.HasValue))
        {
            // Prepared means a dispatch was durably reserved, but its outcome
            // was lost. Recognising that dispatch is not another RPC attempt.
            if(attempted || block.DirectSubmissionAttempts == 0)
            {
                block.DirectSubmissionAttempts = checked(block.DirectSubmissionAttempts.GetValueOrDefault() + 1);
                block.DirectSubmissionLastAttempt = now;
            }
            block.DirectSubmissionState = depth.HasValue
                ? BitcoinDirectSubmission.ObservedActive : BitcoinDirectSubmission.SubmittedUncertain;
            block.NotifyBlockFoundOnUpdate = depth > 0;
            if(!depth.HasValue)
            {
                // Only an explicit rejection string plus an unknown hash can
                // establish a miss. RPC errors and duplicates are inconclusive.
                if(response?.Error?.Code == -5 && sent is { Error: null, Response.Type: JTokenType.String } &&
                   sent.Response.Value<string>() is { Length: > 0 } reason &&
                   !BitcoinJobManagerBase<BitcoinJob>.IsDuplicateBlockSubmissionResponse(reason) &&
                   !BitcoinJobManagerBase<BitcoinJob>.IsInconclusiveBlockSubmissionResponse(reason))
                {
                    block.DirectSubmissionDefinitiveMisses = checked(block.DirectSubmissionDefinitiveMisses.GetValueOrDefault() + 1);
                    if(block.DirectSubmissionDefinitiveMisses >= BitcoinDirectSubmission.MinimumDefinitiveMisses &&
                       now - block.Created >= BitcoinDirectSubmission.UncertainLifetime)
                    {
                        block.DirectSubmissionState = BitcoinDirectSubmission.Rejected;
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        block.ConfirmationProgress = 0;
                    }
                }
                return (true, null);
            }
        }
        if(depth == -1)
        {
            block.NotifyBlockUnlockedOnUpdate = block.Status != BlockStatus.Orphaned;
            block.Status = BlockStatus.Orphaned;
            block.DirectSettlementLastChecked = now;
            block.Reward = 0;
            block.ConfirmationProgress = 0;
            return (true, null);
        }
        return (depth.HasValue, depth);
    }

    private static bool MissingCashBody(RpcResponse<JToken> response) =>
        response?.Error is { Code: -5 } or { Code: -1, Message: "Block not found on disk" };

    internal static bool RotateCashScan(Block block, DateTime now)
    {
        if(block.Status is not (BlockStatus.Confirmed or BlockStatus.Orphaned))
            return false;
        block.DirectScanOnly = true;
        block.DirectSettlementLastChecked = now;
        return true;
    }

    internal async Task<bool> ClassifyDirectCoinbaseBlockAsync(Block block,
        CancellationToken ct)
    {
        block.DirectScanOnly = false;
        BitcoinCashDirect.VerifyBinding(poolConfig, block);
        if(poolConfig?.Coin == "bitcoin-cash")
        {
            await BitcoinCashDirect.VerifyNodeAsync(poolConfig, rpcClient, logger, messageBus, ct, forMining: false);
            BitcoinCashDirect.ValidateEvidence(block.Miner, block.DirectMinerScriptPubKey,
                block.DirectMinerRewardSatoshis, block.DirectRecipientOutputs,
                block.DirectSubmissionBlock, block.GrossRewardSatoshis);
        }

        ValidatePersistedDirectSettlement(block);
        ValidatePersistedDirectRecipientEvidence(block);
        var originalStatus = block.Status;
        var wasPending = originalStatus == BlockStatus.Pending;
        block.NotifyBlockFoundOnUpdate = false;
        block.NotifyBlockConfirmationProgressOnUpdate = false;
        block.NotifyBlockUnlockedOnUpdate = false;

        if(poolConfig?.Coin == "bitcoin-cash")
        {
            var (changed, depth) = await ResolveCashFromNodeAsync(block, rpcClient, logger,
                () => SubmitDirectSettlementBlockAsync(block.DirectSubmissionBlock, ct), clock.Now, ct);
            if(block.Status == BlockStatus.Quarantined)
                NotifyCashQuarantine(block);
            if(depth.HasValue)
                return ApplyActiveDirectBlock(block, originalStatus, depth.Value);
            return changed || RotateCashScan(block, clock.Now);
        }

        RpcResponse<JToken> response;
        if(BitcoinDirectSubmission.RequiresReplay(
               block.DirectSubmissionState))
        {
            var submit = await SubmitDirectSettlementBlockAsync(block.DirectSubmissionBlock, ct);
            response = await GetDirectSettlementBlockAsync(block.Hash, ct);
            if(IsActiveDirectSettlementResponse(response, block.Hash))
            {
                // Validate while the persisted replay projection still has its
                // canonical prepared/uncertain counters. Mutating a prepared
                // row first would make its own state validator reject the
                // successful replay as malformed.
                try
                {
                    VerifyDirectCoinbaseTransaction(block,
                        (JObject) response.Response);
                }
                catch(BitcoinDirectSettlementMismatchException ex) when(poolConfig?.Coin != "bitcoin-cash")
                {
                    block.DirectSubmissionAttempts = checked(
                        block.DirectSubmissionAttempts.GetValueOrDefault() + 1);
                    block.DirectSubmissionLastAttempt = clock.Now;
                    block.DirectSubmissionState =
                        BitcoinDirectSubmission.SubmittedUncertain;
                    block.Status = BlockStatus.Pending;
                    NotifyDirectSettlementMismatchGrace(block, ex.Message);
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ClassifyDirectCoinbaseBlockAsync", failure: ex);
                    return true;
                }
                catch(Exception ex) when(IsMalformedDirectDaemonData(ex))
                {
                    block.DirectSubmissionAttempts = checked(
                        block.DirectSubmissionAttempts.GetValueOrDefault() + 1);
                    block.DirectSubmissionLastAttempt = clock.Now;
                    block.DirectSubmissionState =
                        BitcoinDirectSubmission.SubmittedUncertain;
                    block.Status = BlockStatus.Pending;
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ClassifyDirectCoinbaseBlockAsync", failure: ex);
                    return true;
                }
                block.DirectSubmissionAttempts = checked(
                    block.DirectSubmissionAttempts.GetValueOrDefault() + 1);
                block.DirectSubmissionLastAttempt = clock.Now;
                block.DirectSubmissionState =
                    BitcoinDirectSubmission.ObservedActive;
                block.NotifyBlockFoundOnUpdate = true;
            }
            else
            {
                block.DirectSubmissionAttempts = checked(
                    block.DirectSubmissionAttempts.GetValueOrDefault() + 1);
                block.DirectSubmissionLastAttempt = clock.Now;
                var submitError = submit?.Error?.Message ??
                    submit?.Error?.Code.ToString(CultureInfo.InvariantCulture) ??
                    submit?.Response?.ToString();
                var definitiveMiss = response.Error?.Code == -5 &&
                    !string.IsNullOrWhiteSpace(submitError) &&
                    submit?.Error?.Code != -500 &&
                    !BitcoinJobManagerBase<BitcoinJob>
                        .IsDuplicateBlockSubmissionResponse(submitError) &&
                    !BitcoinJobManagerBase<BitcoinJob>
                        .IsInconclusiveBlockSubmissionResponse(submitError);


                if(response.Error?.Code == -5)
                    ClearDirectSettlementMismatchGrace(block);

                if(definitiveMiss)
                {
                    block.DirectSubmissionDefinitiveMisses = checked(
                        block.DirectSubmissionDefinitiveMisses
                            .GetValueOrDefault() + 1);
                }

                if(definitiveMiss &&
                   block.DirectSubmissionDefinitiveMisses >=
                       BitcoinDirectSubmission.MinimumDefinitiveMisses &&
                   clock.Now - block.Created >=
                       BitcoinDirectSubmission.UncertainLifetime)
                {
                    block.DirectSubmissionState =
                        BitcoinDirectSubmission.Rejected;
                    block.Status = BlockStatus.Orphaned;
                    block.ConfirmationProgress = 0;
                    block.Reward = 0;
                    logger.Warn(() =>
                        $"[{LogCategory}] Direct SOLO block " +
                        $"{block.BlockHeight} [{block.Hash}] was rejected after " +
                        $"{block.DirectSubmissionDefinitiveMisses} definitive " +
                        "submission misses");
                }
                else
                {
                    block.DirectSubmissionState =
                        BitcoinDirectSubmission.SubmittedUncertain;
                    block.Status = BlockStatus.Pending;
                    logger.Warn(() =>
                        $"[{LogCategory}] Direct SOLO block " +
                        $"{block.BlockHeight} [{block.Hash}] remains replayable " +
                        "after an inconclusive durable submission attempt");
                }

                return true;
            }
        }
        else
            response = await GetDirectSettlementBlockAsync(block.Hash, ct);
        if(response.Error != null)
        {
            if(response.Error.Code == -5)
            {
                ClearDirectSettlementMismatchGrace(block);
                block.DirectSettlementLastChecked = clock.Now;
                block.Status = BlockStatus.Orphaned;
                block.ConfirmationProgress = 0;
                block.Reward = 0;
                block.NotifyBlockUnlockedOnUpdate =
                    originalStatus != BlockStatus.Orphaned;
                logger.Info(() =>
                    $"[{LogCategory}] Direct SOLO block {block.BlockHeight} [{block.Hash}] is no longer known to the active chain");
                return true;
            }

            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ClassifyDirectCoinbaseBlockAsync", code: response.Error?.Code);
            if(wasPending)
                return false;

            // Throttle an unavailable daemon response for an already-confirmed
            // settlement. Its terminal status is unchanged and it remains eligible
            // for a later bounded reconciliation pass.
            block.DirectSettlementLastChecked = clock.Now;
            return true;
        }

        JObject document;
        int confirmations;
        try
        {
            document = response.Response as JObject ??
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} returned a malformed getblock response");
            if(!string.Equals(document.Value<string>("hash"), block.Hash,
                   StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} getblock hash does not match its persisted candidate");

            confirmations = document.Value<int?>("confirmations") ??
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} has no confirmation count");
        }
        catch(Exception ex) when(IsMalformedDirectDaemonData(ex))
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ClassifyDirectCoinbaseBlockAsync", failure: ex);
            if(wasPending)
                return false;

            block.DirectSettlementLastChecked = clock.Now;
            return true;
        }
        if(confirmations < 0)
        {
            ClearDirectSettlementMismatchGrace(block);
            block.DirectSettlementLastChecked = clock.Now;
            block.Status = BlockStatus.Orphaned;
            block.ConfirmationProgress = 0;
            block.Reward = 0;
            block.NotifyBlockUnlockedOnUpdate =
                originalStatus != BlockStatus.Orphaned;
            return true;
        }

        try
        {
            VerifyDirectCoinbaseTransaction(block, document);
        }
        catch(BitcoinDirectSettlementMismatchException ex) when(poolConfig?.Coin != "bitcoin-cash")
        {
            NotifyDirectSettlementMismatchGrace(block, ex.Message);
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ClassifyDirectCoinbaseBlockAsync", failure: ex);
            if(wasPending)
                return false;

            block.DirectSettlementLastChecked = clock.Now;
            return true;
        }
        catch(Exception ex) when(IsMalformedDirectDaemonData(ex))
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "BitcoinPayoutHandler.ClassifyDirectCoinbaseBlockAsync", failure: ex);
            if(wasPending)
                return false;

            block.DirectSettlementLastChecked = clock.Now;
            return true;
        }

        return ApplyActiveDirectBlock(block, originalStatus, confirmations);
    }

    private bool ApplyActiveDirectBlock(Block block, BlockStatus originalStatus, int confirmations)
    {
        ClearDirectSettlementMismatchGrace(block);

        if(string.Equals(block.DirectSubmissionState,
               BitcoinDirectSubmission.Rejected,
               StringComparison.Ordinal))
        {
            block.DirectSubmissionState =
                BitcoinDirectSubmission.ObservedActive;
            block.NotifyBlockFoundOnUpdate = true;
        }

        block.DirectSettlementLastChecked = clock.Now;
        block.Reward = block.GrossRewardSatoshis.Value /
            BitcoinConstants.SatoshisPerBitcoin;
        // A BCH coinbase is spendable after 100 subsequent blocks. Preserve
        // longer operator delays without changing old custodial liabilities.
        var requiredDepth = poolConfig?.Coin == "bitcoin-cash"
            ? Math.Max(101, minConfirmations) : minConfirmations;
        block.ConfirmationProgress = Math.Min(1d,
            (double) confirmations / requiredDepth);
        block.Status = confirmations >= requiredDepth
            ? BlockStatus.Confirmed
            : BlockStatus.Pending;
        block.NotifyBlockConfirmationProgressOnUpdate =
            block.Status == BlockStatus.Pending;

        if(confirmations >= requiredDepth)
        {
            block.ConfirmationProgress = 1;
            block.NotifyBlockUnlockedOnUpdate =
                originalStatus != BlockStatus.Confirmed;
            logger.Info(() =>
                $"[{LogCategory}] Confirmed direct SOLO block {block.BlockHeight} with on-chain miner and fee settlement");
        }

        return true;
    }

    internal static void ValidatePersistedDirectSettlement(Block block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if(!string.Equals(block.Type,
               BitcoinDirectCoinbaseSettlement.BlockType,
               StringComparison.Ordinal) ||
           !string.Equals(block.SettlementMode,
               BitcoinDirectCoinbaseSettlement.Mode,
               StringComparison.Ordinal) ||
           block.GrossRewardSatoshis is not > 0 ||
           block.DirectMinerRewardSatoshis is not > 0 ||
           block.DirectMinerRewardSatoshis > block.GrossRewardSatoshis ||
           string.IsNullOrWhiteSpace(block.DirectMinerScriptPubKey) ||
           string.IsNullOrWhiteSpace(block.DirectRecipientOutputs) ||
           string.IsNullOrWhiteSpace(block.Hash) ||
           string.IsNullOrWhiteSpace(block.TransactionConfirmationData))
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has incomplete persisted settlement evidence");

        if(!IsCanonicalLowerHex(block.DirectMinerScriptPubKey) ||
           block.Hash.Length != 64 ||
           block.TransactionConfirmationData.Length != 64)
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has malformed persisted settlement identity");

        BitcoinDirectSubmission.ValidatePersistedProjection(block);
    }

    private static bool IsActiveDirectSettlementResponse(
        RpcResponse<JToken> response, string expectedHash)
    {
        try
        {
            return response?.Error == null &&
                response.Response is JObject document &&
                string.Equals(document.Value<string>("hash"), expectedHash,
                    StringComparison.OrdinalIgnoreCase) &&
                document.Value<int?>("confirmations") is >= 0;
        }
        catch(Exception ex) when(IsMalformedDirectDaemonData(ex))
        {
            return false;
        }
    }

    internal static int ReadCashConfirmationDepth(Block block, JObject document)
    {
        if(document["hash"]?.Type != JTokenType.String ||
           document.Value<string>("hash") is not { Length: 64 } hash ||
           !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("BCHN did not supply a valid candidate hash");
        if(!string.Equals(hash, block.Hash, StringComparison.OrdinalIgnoreCase))
            throw new BitcoinDirectSettlementMismatchException("BCHN returned a different candidate hash");
        if(document["confirmations"]?.Type != JTokenType.Integer ||
           document.Value<long>("confirmations") is < -1 or > int.MaxValue)
            throw new InvalidDataException("BCHN did not supply a valid integer confirmation count");
        return document.Value<int>("confirmations");
    }

    // Keep distinct names at the two decision boundaries: malformed daemon
    // data is retried, while the same parser failures in immutable persisted
    // evidence cause quarantine. Centralizing the type list prevents drift.
    private static bool IsMalformedDirectDaemonData(Exception ex) =>
        IsDirectSettlementDataException(ex);

    private static bool IsCorruptPersistedDirectEvidence(Exception ex) =>
        IsDirectSettlementDataException(ex);

    private static bool IsDirectSettlementDataException(Exception ex) =>
        ex is InvalidDataException or JsonException or OverflowException or
            FormatException or InvalidCastException;

    internal static void VerifyDirectCoinbaseTransaction(Block block,
        JObject document, JObject decodedCoinbase = null)
    {
        ValidatePersistedDirectSettlement(block);
        var cash = BitcoinCashDirect.IsCashFinder(block.Miner);
        if(cash)
        {
            if(document["height"]?.Type != JTokenType.Integer)
                throw new InvalidDataException("BCHN did not supply a block height");
            if(document.Value<ulong>("height") != block.BlockHeight)
                throw new BitcoinDirectSettlementMismatchException("BCHN height differs from the reserved candidate");
        }

        var coinbase = decodedCoinbase ?? (document["tx"] as JArray)?.FirstOrDefault() as
            JObject ?? throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} has no decoded coinbase transaction");
        if(cash && (coinbase["txid"]?.Type != JTokenType.String ||
            coinbase.Value<string>("txid") is not { Length: 64 } id || !IsCanonicalLowerHex(id) ||
            coinbase["vout"] is not JArray { Count: > 0 }))
            throw new InvalidDataException("BCHN did not supply a complete coinbase");
        if(!string.Equals(coinbase.Value<string>("txid"),
               block.TransactionConfirmationData,
               StringComparison.OrdinalIgnoreCase))
            throw new BitcoinDirectSettlementMismatchException(
                $"Direct SOLO block {block.BlockHeight} coinbase transaction id differs from accepted-candidate evidence");

        var expected = GetExpectedDirectCoinbaseOutputs(block);
        var actual = new List<(string Script, long Amount)>();
        foreach(var output in coinbase["vout"] as JArray ?? new JArray())
        {
            if(cash && (output is not JObject || output["value"]?.Type is not (JTokenType.Integer or JTokenType.Float) ||
                output["scriptPubKey"] is not JObject scriptObject || scriptObject["hex"]?.Type != JTokenType.String))
                throw new InvalidDataException("BCHN did not supply a decoded output");
            var value = output.Value<decimal?>("value") ??
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} contains an output without a value");
            var scaled = value * BitcoinConstants.SatoshisPerBitcoin;
            if(scaled != decimal.Truncate(scaled) || scaled < 0 ||
               scaled > long.MaxValue)
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} contains a non-satoshi output value");
            var amount = (long) scaled;
            if(amount == 0)
                continue;

            var script = output["scriptPubKey"]?.Value<string>("hex");
            if(!IsCanonicalLowerHex(script))
                throw new InvalidDataException(
                    $"Direct SOLO block {block.BlockHeight} contains a malformed output script");
            actual.Add((script, amount));
        }

        // BCH jobs serialize only the finder and the ordered recipients.
        // BTC may also contain a zero-valued witness commitment.
        if(cash)
        {
            if(coinbase["vout"] is not JArray outputs || outputs.Count != expected.Count ||
                !actual.SequenceEqual(expected))
                throw new BitcoinDirectSettlementMismatchException("BCHN outputs differ from the ordered direct settlement");
            return;
        }

        var orderedExpected = expected.OrderBy(x => x.Script,
            StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Amount).ToArray();
        var orderedActual = actual.OrderBy(x => x.Script,
            StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Amount).ToArray();
        var outputsMatch = orderedExpected.Length == orderedActual.Length &&
            orderedExpected.Zip(orderedActual).All(pair =>
                string.Equals(pair.First.Script, pair.Second.Script,
                    StringComparison.OrdinalIgnoreCase) &&
                pair.First.Amount == pair.Second.Amount);
        if(!outputsMatch ||
           SumAmounts(actual) != block.GrossRewardSatoshis)
            throw new BitcoinDirectSettlementMismatchException(
                $"Direct SOLO block {block.BlockHeight} coinbase outputs do not match the immutable accepted settlement");
    }

    private static void ValidatePersistedDirectRecipientEvidence(Block block) =>
        _ = GetExpectedDirectCoinbaseOutputs(block);

    private static List<(string Script, long Amount)>
        GetExpectedDirectCoinbaseOutputs(Block block)
    {
        BitcoinDirectCoinbaseOutput[] recipients;
        try
        {
            recipients = JsonConvert.DeserializeObject<
                BitcoinDirectCoinbaseOutput[]>(
                block.DirectRecipientOutputs) ??
                Array.Empty<BitcoinDirectCoinbaseOutput>();
        }
        catch(JsonException ex)
        {
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} recipient evidence is not valid JSON",
                ex);
        }

        if(recipients.Any(x => x == null ||
               string.IsNullOrWhiteSpace(x.Address) ||
               !IsCanonicalLowerHex(x.ScriptPubKey) ||
               x.AmountSatoshis < BitcoinDirectCoinbase.MinimumOutputSatoshis))
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} contains malformed recipient evidence");

        var expected = new List<(string Script, long Amount)>
        {
            (block.DirectMinerScriptPubKey,
                block.DirectMinerRewardSatoshis.Value),
        };
        expected.AddRange(recipients.Select(x =>
            (x.ScriptPubKey, x.AmountSatoshis)));

        if(expected.Select(x => x.Script).Distinct(
               StringComparer.OrdinalIgnoreCase).Count() != expected.Count ||
           SumAmounts(expected) != block.GrossRewardSatoshis)
            throw new InvalidDataException(
                $"Direct SOLO block {block.BlockHeight} persisted output evidence violates its exact settlement contract");

        return expected;
    }

    private static bool IsCanonicalLowerHex(string value) =>
        !string.IsNullOrEmpty(value) && value.Length % 2 == 0 &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static long SumAmounts(
        IEnumerable<(string Script, long Amount)> outputs)
    {
        long result = 0;
        foreach(var output in outputs)
            result = checked(result + output.Amount);
        return result;
    }

    protected virtual async Task<RpcResponse<DaemonBlock>> GetBlockAsync(string blockHash,
        CancellationToken ct)
    {
        if(coin.Family == CoinFamily.Nexa)
        {
            // Nexa's non-verbose block response lists full transaction IDs in
            // txid, separately from txidem. Preserve that distinction rather
            // than accepting arbitrary aliases in the Bitcoin response model.
            var response = await rpcClient.ExecuteAsync<Nexa.DaemonResponses.Block>(
                logger, BitcoinCommands.GetBlock, ct, new object[] { blockHash });
            var block = response.Response;
            return new RpcResponse<DaemonBlock>(block == null ? null : new DaemonBlock
            {
                Hash = block.Hash,
                Height = block.Height,
                Confirmations = block.Confirmations,
                Transactions = block.Transactions,
            }, response.Error);
        }

        return await rpcClient.ExecuteAsync<DaemonBlock>(logger, BitcoinCommands.GetBlock, ct,
            new object[] { blockHash });
    }

    protected virtual Task<RpcResponse<JToken>[]> GetTransactionsAsync(Block[] blocks,
        CancellationToken ct)
    {
        var batch = blocks.Select(block => new RpcRequest(BitcoinCommands.GetTransaction,
            new[] { block.TransactionConfirmationData })).ToArray();

        return rpcClient.ExecuteBatchAsync(logger, ct, batch);
    }

    private static void ResetCustodialNotificationFlags(Block block)
    {
        block.NotifyBlockUnlockedOnUpdate = false;
        block.NotifyBlockConfirmationProgressOnUpdate = false;
        block.ConfirmationProgress = double.IsFinite(block.ConfirmationProgress)
            ? Math.Clamp(block.ConfirmationProgress, 0, 0.999d) : 0;
    }

    private static bool IsRecoverableCustodialRpcFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is (System.Net.Http.HttpRequestException or
            System.IO.IOException or System.Net.Sockets.SocketException or
            System.Security.Authentication.AuthenticationException or JsonException or
            FormatException or OverflowException or TimeoutException or OperationCanceledException);

    private static void RethrowUnexpectedRpcFailure(JsonRpcError error, CancellationToken ct)
    {
        // RpcClient can return transport/cancellation failures inside an error envelope.
        ct.ThrowIfCancellationRequested();
        if(error?.InnerException is { } failure && !IsRecoverableCustodialRpcFailure(failure, ct))
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task<RpcResponse<DaemonBlock>> GetCustodialBlockAsync(string hash, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var response = await GetBlockAsync(hash, ct);
            RethrowUnexpectedRpcFailure(response?.Error, ct);
            if(response?.Error?.InnerException != null)
                return null; // Same unavailable outcome as a thrown transport failure.
            return response;
        }
        catch(Exception ex) when(IsRecoverableCustodialRpcFailure(ex, ct))
        {
            // Only this RPC await is guarded. Programming errors and shutdown
            // cancellation propagate; unavailable chain evidence cannot settle.
            return null;
        }
    }

    protected virtual Task<Block> GetFinalizedAuxPowBlockAsync(string poolId, string blockHash,
        CancellationToken ct)
    {
        return cf.ReadBlockLedgerAsync(ct, con => blockRepo.GetBlockByPoolHashAndTypeAsync(con, poolId, blockHash,
            "auxpow"));
    }

    protected virtual Task<RpcResponse<string>> GetCanonicalHashAsync(ulong height, CancellationToken ct) =>
        rpcClient.ExecuteAsync<string>(logger, "getblockhash", ct, new object[] {height});

    private async Task<string> MatureReplacementAsync(Block reservation, string proof, CancellationToken ct)
    {
        if(!Stratum.ProofHex.IsExact(proof,64) || !string.Equals(proof,reservation.Hash,StringComparison.OrdinalIgnoreCase) ||
            minConfirmations <= 0) return null;
        try
        {
            var canonical = await GetCanonicalHashAsync(reservation.BlockHeight,ct);
            RethrowUnexpectedRpcFailure(canonical?.Error,ct);
            if(canonical?.Error != null || !Stratum.ProofHex.IsExact(canonical?.Response,64) ||
                string.Equals(proof,canonical.Response,StringComparison.OrdinalIgnoreCase)) return null;
            var competing = await GetCustodialBlockAsync(canonical.Response,ct);
            return IsActiveBlock(competing,canonical.Response) && competing.Response.Height == reservation.BlockHeight &&
                competing.Response.Confirmations >= minConfirmations ? canonical.Response : null;
        }
        catch(Exception ex) when(IsRecoverableCustodialRpcFailure(ex,ct)) { return null; }
    }

    private async Task<BlockActivity> GetBlockActivityAsync(string blockHash, CancellationToken ct)
    {
        var response = await GetCustodialBlockAsync(blockHash, ct);
        return ClassifyBlockActivity(response, blockHash);
    }

    internal static BlockActivity ClassifyBlockActivity(RpcResponse<DaemonBlock> response,
        string blockHash)
    {
        if(response == null || response.Error != null || response.Response == null ||
            !string.Equals(response.Response.Hash, blockHash, StringComparison.OrdinalIgnoreCase))
            return BlockActivity.Unavailable;

        if(response.Response.Confirmations < 0)
            return BlockActivity.Inactive;

        return response.Response.Confirmations > 0
            ? BlockActivity.Active
            : BlockActivity.Unavailable;
    }

    private void NotifyCashQuarantine(Block block)
    {
        try
        {
            messageBus.SendMessage(new AdminNotification("BCH direct settlement requires reconciliation",
                $"Pool {poolConfig.Id}, block ID {block.Id}: settlement evidence failed verification. " +
                "Withhold settlement; compare the stored block, height and ordered coinbase outputs " +
                "against an independent BCHN node. Do not send a replacement wallet payment.",
                AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id));
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.NotifyCashQuarantine", failure: ex);
        }
    }

    private static bool SupportsActiveBlockGrace(Block block)
    {
        return !string.IsNullOrEmpty(block.Hash);
    }

    private void NotifyDirectSettlementMismatchGrace(Block block,
        string reason)
    {
        var episodeType = GetDirectSettlementMismatchEpisodeType(block);
        if(!activeBlockGracePeriodTracker.TryAcquireNotification(
               block.PoolId, block.Id, block.Hash, episodeType, clock.Now,
               UncertainBlockLifetime))
            return;

        var subject =
            $"[{poolConfig.Id}] direct-SOLO settlement mismatch persists";
        var message = $"Pool {poolConfig.Id} direct-SOLO block " +
            $"{block.BlockHeight} [{block.Hash}] has failed exact on-chain " +
            $"coinbase settlement verification for at least " +
            $"{(int) UncertainBlockLifetime.TotalMinutes} minutes. Sensitive verification detail is withheld. " +
            "Miningcore has not credited or paid this block and has kept the " +
            "record pending or replayable. Compare the stored block, coinbase " +
            "transaction ID and output scripts/amounts with an independent " +
            "Bitcoin node before intervening.";

        try
        {
            messageBus.SendMessage(new AdminNotification(subject, message,
                AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id));
            activeBlockGracePeriodTracker.MarkNotificationSent(block.PoolId,
                block.Id, block.Hash, episodeType);
        }
        catch(Exception ex)
        {
            activeBlockGracePeriodTracker.ReleaseNotification(block.PoolId,
                block.Id, block.Hash, episodeType);
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.NotifyDirectSettlementMismatchGrace", failure: ex);
        }
    }

    private void ClearDirectSettlementMismatchGrace(Block block)
    {
        activeBlockGracePeriodTracker.Clear(block.PoolId, block.Id,
            block.Hash, GetDirectSettlementMismatchEpisodeType(block));
    }

    private static string GetDirectSettlementMismatchEpisodeType(Block block) =>
        $"{block.Type}:direct-settlement-mismatch";

    private void DeferCustodialEvidence(Block block, string reason)
    {
        block.Status = BlockStatus.Pending;
        const string episodeType = "custodial-evidence";
        var warningType = $"{episodeType}:warning";
        // Custodial episodes belong to the persisted row. Hash and type can both
        // change during marker normalization; neither belongs in this key.
        if(activeBlockGracePeriodTracker.TryAcquireNotification(block.PoolId, block.Id,
            null, warningType, clock.Now, TimeSpan.Zero, reason: reason))
        {
            logger.Warn(() => $"[{LogCategory}] Custodial block {block.Id} at height {block.BlockHeight} remains pending: {reason}. Check daemon compatibility, wallet ownership/indexing and RPC proxy access.");
            activeBlockGracePeriodTracker.MarkNotificationSent(block.PoolId, block.Id,
                null, warningType);
        }

        if(!activeBlockGracePeriodTracker.TryAcquireNotification(block.PoolId, block.Id,
            null, episodeType, clock.Now, UncertainBlockLifetime, repeatAfter: TimeSpan.FromDays(1)))
            return;

        var subject = $"[{poolConfig.Id}] block reconciliation delayed";
        var message = $"Pool {poolConfig.Id} block {block.BlockHeight} [{block.Hash}] " +
            $"({block.Type}) has had unverifiable custodial reward evidence for at least " +
            $"{(int) UncertainBlockLifetime.TotalMinutes} minutes. Check: {reason}. " +
            "Sensitive verification detail is withheld. No credit or payment has been authorized for this block. " +
            "Check getblock/gettransaction RPC behaviour, wallet ownership and indexing, node synchronization, " +
            "and any RPC proxy before manually intervening. A node missing the block is not proof of an orphan.";

        try
        {
            messageBus.SendMessage(new AdminNotification(subject, message,
                AdminNotificationImportance.FinancialOrSecurity, poolConfig.Id));
            activeBlockGracePeriodTracker.MarkNotificationSent(block.PoolId, block.Id,
                null, episodeType);
        }

        catch(Exception ex)
        {
            activeBlockGracePeriodTracker.ReleaseNotification(block.PoolId, block.Id,
                null, episodeType);
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.DeferCustodialEvidence", failure: ex);
        }
    }

    private void ClearUnavailableActiveBlockGrace(Block block)
    {
        // The stable row key survives missing-hash and claim/parent type changes.
        activeBlockGracePeriodTracker.Clear(block.PoolId, block.Id, null,
            "custodial-evidence");
        activeBlockGracePeriodTracker.Clear(block.PoolId, block.Id, null,
            "custodial-evidence:warning");
    }

    private static bool IsExpectedBlock(RpcResponse<DaemonBlock> response, string blockHash)
    {
        return response?.Response != null && response.Error == null && string.Equals(response.Response.Hash, blockHash,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsActiveBlock(RpcResponse<DaemonBlock> response, string blockHash)
    {
        return IsExpectedBlock(response, blockHash) && response.Response.Confirmations > 0;
    }

    public virtual async Task PayoutAsync(IMiningPool pool, Balance[] balances, CancellationToken ct)
    {
        Contract.RequiresNonNull(balances);

        // build args
        var requestedAmounts = balances
            .Where(x => x.Amount > 0)
            .ToDictionary(x => x.Address, x => x.Amount);
        // Never ask the wallet to pay more than a miner is owed. Both sendmany modes
        // persist and subtract these same truncated values, leaving any sub-precision
        // remainder on the miner balance for a future payout.
        var amounts = requestedAmounts.ToDictionary(x => x.Key,
                x => TruncatePayoutAmount(x.Value, payoutDecimalPlaces))
            .Where(x => x.Value > 0)
            .ToDictionary(x => x.Key, x => x.Value);

        if(amounts.Count == 0)
        {
            if(requestedAmounts.Count > 0)
            {
                logger.Warn(() => $"[{LogCategory}] No payout submitted: all " +
                    $"{requestedAmounts.Count} selected balance(s) are below the configured " +
                    $"payout precision (payoutDecimalPlaces={payoutDecimalPlaces}). " +
                    $"Review minimumPayment");
            }

            return;
        }

        var payableBalances = balances
            .Where(x => amounts.ContainsKey(x.Address))
            .ToArray();
        var precisionSkippedBalances = balances
            .Where(x => x.Amount > 0 && !amounts.ContainsKey(x.Address))
            .ToArray();
        var submittedBalances = payableBalances.Select(x => new Balance
        {
            PoolId = x.PoolId,
            Address = x.Address,
            Amount = amounts[x.Address],
        }).ToArray();

        logger.Info(() => $"[{LogCategory}] Preparing wallet request: " +
            $"{FormatPayoutAmount(amounts.Values.Sum())} to {amounts.Count} payable address(es) " +
            $"from {FormatExactPayoutAmount(requestedAmounts.Values.Sum())} owed across " +
            $"{requestedAmounts.Count} selected balance(s)");

        object[] args;

        var identifier = !string.IsNullOrEmpty(clusterConfig.PaymentProcessing?.CoinbaseString) ?
            clusterConfig.PaymentProcessing.CoinbaseString.Trim() : "Miningcore";

        var comment = $"{identifier} Payment";

        if(!(extraPoolConfig?.HasBrokenSendMany == true || poolConfig.Template is BitcoinTemplate { HasBrokenSendMany: true }))
        {
            if(extraPoolPaymentProcessingConfig?.MinersPayTxFees == true)
            {
                var subtractFeesFrom = amounts.Keys.ToArray();

                if(!poolConfig.Template.As<BitcoinTemplate>().HasMasterNodes)
                {
                    args = new object[]
                    {
                        string.Empty, // default account
                        amounts, // addresses and associated amounts
                        1, // only spend funds covered by this many confirmations
                        comment, // tx comment
                        subtractFeesFrom, // distribute transaction fee equally over all recipients
                    };
                }

                else
                {
                    args = new object[]
                    {
                        string.Empty, // default account
                        amounts, // addresses and associated amounts
                        1, // only spend funds covered by this many confirmations
                        false, // Whether to add confirmations to transactions locked via InstantSend
                        comment, // tx comment
                        subtractFeesFrom, // distribute transaction fee equally over all recipients
                        false, // use_is: Send this transaction as InstantSend
                        false, // Use anonymized funds only
                    };
                }
            }

            else
            {
                args = new object[]
                {
                    string.Empty, // default account
                    amounts, // addresses and associated amounts
                };
            }

            var didUnlockWallet = false;

            // send command
            tryTransfer:
            ct.ThrowIfCancellationRequested();
            if(poolConfig.Coin == "bitcoin-cash" && extraPoolConfig?.SoloCoinbasePayout == true)
                await BitcoinCashDirect.VerifyNodeAsync(poolConfig, rpcClient, logger, messageBus, ct, forMining: false);
            var result = await SendManyAsync(args, ct);

            if(result.Error == null)
            {
                if(didUnlockWallet)
                {
                    // lock wallet
                    logger.Info(() => $"[{LogCategory}] Locking wallet");
                    await rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.WalletLock, ct);
                }

                // check result
                var txId = result.Response;

                if(string.IsNullOrWhiteSpace(txId))
                {
                    var detail = $"{BitcoinCommands.SendMany} returned success without a " +
                        "transaction id";
                    throw new PayoutOutcomeUncertainException(detail, null,
                        CreateSendManyUncertainReconciliation(payableBalances,
                            precisionSkippedBalances, amounts, null, detail));
                }
                else
                    logger.Info(() => $"[{LogCategory}] Payment transaction id: {txId}");

                try
                {
                    await PersistPaymentsAsync(submittedBalances, txId);
                }
                catch(PayoutOutcomeUncertainException ex)
                {
                    throw new PayoutOutcomeUncertainException(ex.Message,
                        ex.InnerException ?? ex,
                        CreateSendManyUncertainReconciliation(payableBalances,
                            precisionSkippedBalances, amounts, txId, ex.Message));
                }

                try
                {
                    await RunPayoutVerificationAsync(ct, verificationToken =>
                        EnsurePayoutTransactionAcceptedAsync(txId, verificationToken));
                }
                catch(PayoutOutcomeUncertainException ex)
                {
                    throw new PayoutOutcomeUncertainException(ex.Message,
                        ex.InnerException ?? ex,
                        CreateSendManyUncertainReconciliation(payableBalances,
                            precisionSkippedBalances, amounts, txId, ex.Message));
                }

                LogPrecisionSkippedBalances(precisionSkippedBalances);
                TryNotifyPayout(() => NotifyPayoutSuccess(poolConfig.Id, payableBalances, new[]
                {
                    txId
                }, null, amounts.Values.Sum(),
                    amounts.Values.Sum() - payableBalances.Sum(x => x.Amount)), "success");
            }

            else
            {
                if(IsUnknownWalletSubmission(result.Error))
                {
                    var detail = $"{BitcoinCommands.SendMany} outcome is unknown: " +
                        result.Error.Message;
                    throw new PayoutOutcomeUncertainException(detail, null,
                        CreateSendManyUncertainReconciliation(payableBalances,
                            precisionSkippedBalances, amounts, null, detail));
                }

                if(result.Error.Code == (int) BitcoinRPCErrorCode.RPC_WALLET_UNLOCK_NEEDED && !didUnlockWallet)
                {
                    if(!string.IsNullOrEmpty(extraPoolPaymentProcessingConfig?.WalletPassword))
                    {
                        logger.Info(() => $"[{LogCategory}] Unlocking wallet");

                        var unlockResult = await UnlockWalletAsync(
                            extraPoolPaymentProcessingConfig.WalletPassword, ct);
                        ct.ThrowIfCancellationRequested();

                        if(unlockResult.Error == null)
                        {
                            didUnlockWallet = true;
                            goto tryTransfer;
                        }

                        var failure = $"{BitcoinCommands.WalletPassphrase} returned error: " +
                            $"{unlockResult.Error.Message} code {unlockResult.Error.Code}";
                        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.PayoutAsync");
                        TryNotifyPayout(() => NotifyPayoutFailure(poolConfig.Id,
                            payableBalances, failure, null, daemonCode: unlockResult.Error.Code), "failure");
                        return;
                    }

                    else
                    {
                        const string failure = "Wallet is locked but walletPassword was not " +
                            "configured. Unable to send funds.";
                        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.PayoutAsync");
                        TryNotifyPayout(() => NotifyPayoutFailure(poolConfig.Id,
                            payableBalances, failure, null, reason: PaymentFailureReason.WalletPasswordMissing), "failure");
                        return;
                    }
                }

                else
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.PayoutAsync", code: result.Error?.Code);

                    TryNotifyPayout(() => NotifyPayoutFailure(poolConfig.Id, payableBalances,
                        $"{BitcoinCommands.SendMany} returned error: " +
                        $"{result.Error.Message} code {result.Error.Code}", null,
                        amounts.Values.Sum(),
                        amounts.Values.Sum() - payableBalances.Sum(x => x.Amount), daemonCode: result.Error.Code), "failure");
                }
            }
        }

        else
        {
            var txFailures = new ConcurrentBag<Tuple<KeyValuePair<string, decimal>, Exception>>();
            var successBalances = new ConcurrentDictionary<Balance, string>();
            var attemptedAddresses = new ConcurrentDictionary<string, byte>();
            Dictionary<Balance, string> persistedBalances = null;
            IReadOnlyDictionary<string, PayoutOutcomeUncertainException>
                acceptanceVerificationFailures =
                    new Dictionary<string, PayoutOutcomeUncertainException>();
            var startedSubmissions = 0;
            var loopCancelled = false;

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = 8,
                CancellationToken = ct
            };

            try
            {
                await Parallel.ForEachAsync(amounts, parallelOptions, async (x, _ct) =>
                {
                    var (address, amount) = x;

                    // use a common id for all log entries related to this transfer
                    var transferId = CorrelationIdGenerator.GetNextId();
                    var walletSubmissionStarted = false;

                    await Guard(async () =>
                    {
                        _ct.ThrowIfCancellationRequested();
                        if(poolConfig.Coin == "bitcoin-cash" && extraPoolConfig?.SoloCoinbasePayout == true)
                            await BitcoinCashDirect.VerifyNodeAsync(poolConfig, rpcClient, logger, messageBus, _ct, forMining: false);
                        walletSubmissionStarted = true;
                        attemptedAddresses.TryAdd(address, 0);
                        Interlocked.Increment(ref startedSubmissions);
                        logger.Info(()=> $"[{LogCategory}] [{transferId}] Sending " +
                            $"{FormatPayoutAmount(amount)} to {address}");

                        var result = await SendToAddressAsync(new object[]
                        {
                            address,
                            amount,
                        }, _ct);

                        // check result
                        var txId = result.Response;

                        if(result.Error != null)
                        {
                            if(IsUnknownWalletSubmission(result.Error))
                                throw new PayoutOutcomeUncertainException(
                                    $"[{transferId}] {BitcoinCommands.SendToAddress} outcome is unknown: {result.Error.Message}");

                            throw new Exception($"[{transferId}] {BitcoinCommands.SendToAddress} returned error: {result.Error.Message} code {result.Error.Code}");
                        }

                        if(string.IsNullOrWhiteSpace(txId))
                            throw new PayoutOutcomeUncertainException(
                                $"[{transferId}] {BitcoinCommands.SendToAddress} returned success without a transaction id");
                        else
                            logger.Info(() => $"[{LogCategory}] [{transferId}] Payment transaction id: {txId}");

                        successBalances.TryAdd(new Balance
                        {
                            PoolId = poolConfig.Id,
                            Address = address,
                            Amount = amount,
                        }, txId);
                    }, ex =>
                    {
                        if(ex is OperationCanceledException && !walletSubmissionStarted)
                            return;

                        if(ex is OperationCanceledException)
                        {
                            ex = new PayoutOutcomeUncertainException(
                                $"[{transferId}] {BitcoinCommands.SendToAddress} was interrupted after wallet submission began; its outcome is unknown",
                                ex);
                        }

                        txFailures.Add(Tuple.Create(x, ex));
                    });
                });
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested &&
                Volatile.Read(ref startedSubmissions) > 0)
            {
                loopCancelled = true;
                // Parallel.ForEachAsync drains active delegates before surfacing cancellation.
                // Continue through persistence and outcome classification so returned transaction
                // ids are never abandoned and interrupted wallet calls retain payout ownership.
                var startedCount = Volatile.Read(ref startedSubmissions);
                logger.Warn(() => $"[{LogCategory}] Payout submission was cancelled after " +
                    $"{startedCount} wallet call(s) started; " +
                    "reconciling completed outcomes before stopping");
            }

            var failedTransfers = txFailures.ToArray();
            var notAttemptedTransfers = amounts
                .Where(x => !attemptedAddresses.ContainsKey(x.Key))
                .ToArray();

            if(successBalances.Any())
            {
                persistedBalances = successBalances.ToDictionary(x => x.Key, x => x.Value);

                EnsureDistinctPayoutTransactionIds(persistedBalances,
                    failedTransfers, notAttemptedTransfers, requestedAmounts,
                    precisionSkippedBalances);

                try
                {
                    await PersistPaymentsAsync(persistedBalances);
                }
                catch(PayoutOutcomeUncertainException ex)
                {
                    throw new PayoutOutcomeUncertainException(ex.Message,
                        ex.InnerException ?? ex,
                        CreateBrokenSendManyReconciliation(persistedBalances,
                            failedTransfers, notAttemptedTransfers,
                            new Dictionary<string, PayoutOutcomeUncertainException>(),
                            requestedAmounts, precisionSkippedBalances, ex.Message));
                }

                await RunPayoutVerificationAsync(ct, async verificationToken =>
                {
                    acceptanceVerificationFailures =
                        await CollectPayoutTransactionAcceptanceFailuresAsync(
                            persistedBalances.Values.Distinct(), verificationToken);
                });
            }

            var uncertainties = failedTransfers
                .Where(x => x.Item2 is PayoutOutcomeUncertainException)
                .Select(x => new PayoutOutcomeUncertainException(
                    $"{x.Item1.Key} {FormatPayoutAmount(x.Item1.Value)} requires reconciliation: " +
                    x.Item2.Message, x.Item2))
                .Concat(acceptanceVerificationFailures.Values)
                .ToArray();
            PayoutOutcomeUncertainException uncertainFailure = null;

            if(uncertainties.Length == 1)
                uncertainFailure = uncertainties[0];
            else if(uncertainties.Length > 1)
            {
                uncertainFailure = new PayoutOutcomeUncertainException(
                    $"{uncertainties.Length} payout outcomes require reconciliation: " +
                    string.Join(" | ", uncertainties.Select(x => x.Message)),
                    new AggregateException(uncertainties));
            }

            Balance[] failureBalances = null;
            string transferFailureDetails = null;

            if(failedTransfers.Length > 0)
            {
                failureBalances = failedTransfers
                    .Select(x => new Balance
                    {
                        PoolId = poolConfig.Id,
                        Address = x.Item1.Key,
                        Amount = requestedAmounts[x.Item1.Key],
                    }).ToArray();
                transferFailureDetails = string.Join(", ", failedTransfers.Select(x =>
                    $"{x.Item1.Key} {FormatPayoutAmount(x.Item1.Value)}: {x.Item2.Message}"));

                logger.Error(() => $"[{LogCategory}] Failed to transfer the following balances: " +
                    transferFailureDetails);
            }

            // PayoutManager emits the single authoritative notification for an uncertain batch.
            // Subset notifications are useful only when every wallet outcome is conclusive.
            if(uncertainFailure != null)
            {
                var conclusiveFailures = failedTransfers
                    .Where(x => x.Item2 is not PayoutOutcomeUncertainException)
                    .Select(x => $"{x.Item1.Key} {FormatPayoutAmount(x.Item1.Value)}: " +
                        x.Item2.Message)
                    .ToArray();

                if(conclusiveFailures.Length > 0)
                {
                    uncertainFailure = new PayoutOutcomeUncertainException(
                        $"{uncertainFailure.Message} | {conclusiveFailures.Length} additional " +
                        $"payout transfer(s) failed conclusively: " +
                        string.Join(" | ", conclusiveFailures), uncertainFailure);
                }

                var reconciliation = CreateBrokenSendManyReconciliation(
                    persistedBalances, failedTransfers, notAttemptedTransfers,
                    acceptanceVerificationFailures, requestedAmounts,
                    precisionSkippedBalances);

                throw new PayoutOutcomeUncertainException(uncertainFailure.Message,
                    uncertainFailure.InnerException ?? uncertainFailure, reconciliation);
            }

            if(persistedBalances != null && acceptanceVerificationFailures.Count == 0)
            {
                var acceptedBalances = persistedBalances.Keys.Select(x => new Balance
                {
                    PoolId = x.PoolId,
                    Address = x.Address,
                    Amount = requestedAmounts[x.Address],
                }).ToArray();
                var submittedAmount = persistedBalances.Keys.Sum(x => x.Amount);

                if(!loopCancelled)
                    LogPrecisionSkippedBalances(precisionSkippedBalances);

                TryNotifyPayout(() => NotifyPayoutSuccess(poolConfig.Id,
                    acceptedBalances, persistedBalances.Values.ToArray(), null,
                    submittedAmount,
                    submittedAmount - acceptedBalances.Sum(x => x.Amount)),
                    "success");
            }

            if(failureBalances != null)
            {
                var submittedAmount = failedTransfers.Sum(x => x.Item1.Value);

                TryNotifyPayout(() => NotifyPayoutFailure(poolConfig.Id, failureBalances,
                    transferFailureDetails, null, submittedAmount,
                    submittedAmount - failureBalances.Sum(x => x.Amount)), "failure");
            }

            if(loopCancelled)
                ct.ThrowIfCancellationRequested();
        }
    }

    private async Task RunPayoutVerificationAsync(CancellationToken shutdownToken,
        Func<CancellationToken, Task> action)
    {
        using var verificationCts = new CancellationTokenSource();
        using var registration = shutdownToken.Register(() =>
        {
            logger.Warn(() => $"[{LogCategory}] Shutdown began during persisted payout " +
                $"verification; allowing up to " +
                $"{PostCancellationVerificationGracePeriod.TotalSeconds:0} additional second(s)");
            verificationCts.CancelAfter(PostCancellationVerificationGracePeriod);
        });

        await action(verificationCts.Token);
    }

    private static PayoutReconciliation CreateSendManyUncertainReconciliation(
        IEnumerable<Balance> balances, IEnumerable<Balance> precisionSkippedBalances,
        IReadOnlyDictionary<string, decimal> submittedAmounts, string txId, string detail)
    {
        return new PayoutReconciliation
        {
            Uncertain = balances
                .Where(x => submittedAmounts.ContainsKey(x.Address))
                .Select(x => new PayoutReconciliationEntry
                {
                    Address = x.Address,
                    Amount = x.Amount,
                    SubmittedAmount = submittedAmounts[x.Address],
                    TransactionId = txId,
                    Detail = detail,
                }).ToArray(),
            NotAttempted = precisionSkippedBalances
                .Select(x => new PayoutReconciliationEntry
                {
                    Address = x.Address,
                    Amount = x.Amount,
                    Detail = "Wallet request omitted because the amount is below wallet precision",
                }).ToArray(),
        };
    }

    internal static decimal TruncatePayoutAmount(decimal amount, int decimalPlaces)
    {
        if(decimalPlaces is < 0 or > 28)
            throw new ArgumentOutOfRangeException(nameof(decimalPlaces));

        var increment = 1m;

        for(var i = 0; i < decimalPlaces; i++)
            increment /= 10m;

        return amount - amount % increment;
    }

    private string FormatPayoutAmount(decimal amount)
    {
        var format = payoutDecimalPlaces > 0
            ? $"0.{new string('#', payoutDecimalPlaces)}"
            : "0";
        return $"{amount.ToString(format, CultureInfo.InvariantCulture)} {coin.Symbol}";
    }

    private string FormatExactPayoutAmount(decimal amount)
    {
        return $"{PayoutAmountFormatter.FormatExact(amount)} {coin.Symbol}";
    }

    private void LogPrecisionSkippedBalances(Balance[] precisionSkippedBalances)
    {
        if(precisionSkippedBalances.Length == 0)
            return;

        logger.Debug(() => $"[{LogCategory}] Conclusive payout processing retained " +
            $"{precisionSkippedBalances.Length} precision-skipped balance(s) for a future " +
            $"payout because they are below the configured payout precision " +
            $"(payoutDecimalPlaces={payoutDecimalPlaces}): " +
            string.Join(", ", precisionSkippedBalances.Select(x =>
                $"{x.Address} {FormatExactPayoutAmount(x.Amount)}")));
    }

    private static PayoutReconciliation CreateBrokenSendManyReconciliation(
        IReadOnlyDictionary<Balance, string> submittedBalances,
        Tuple<KeyValuePair<string, decimal>, Exception>[] failedTransfers,
        KeyValuePair<string, decimal>[] notAttemptedTransfers,
        IReadOnlyDictionary<string, PayoutOutcomeUncertainException>
            acceptanceVerificationFailures,
        IReadOnlyDictionary<string, decimal> requestedAmounts,
        IEnumerable<Balance> precisionSkippedBalances,
        string persistenceFailure = null)
    {
        var submitted = submittedBalances ?? new Dictionary<Balance, string>();
        var persistenceFailed = !string.IsNullOrEmpty(persistenceFailure);

        return new PayoutReconciliation
        {
            Accepted = persistenceFailed
                ? Array.Empty<PayoutReconciliationEntry>()
                : submitted
                    .Where(x => !acceptanceVerificationFailures.ContainsKey(x.Value))
                    .Select(x => new PayoutReconciliationEntry
                    {
                        Address = x.Key.Address,
                        Amount = requestedAmounts[x.Key.Address],
                        SubmittedAmount = x.Key.Amount,
                        TransactionId = x.Value,
                    }).ToArray(),
            Failed = failedTransfers
                .Where(x => x.Item2 is not PayoutOutcomeUncertainException)
                .Select(x => new PayoutReconciliationEntry
                {
                    Address = x.Item1.Key,
                    Amount = requestedAmounts[x.Item1.Key],
                    SubmittedAmount = x.Item1.Value,
                    Detail = x.Item2.Message,
                }).ToArray(),
            Uncertain = submitted
                .Where(x => persistenceFailed ||
                    acceptanceVerificationFailures.ContainsKey(x.Value))
                .Select(x => new PayoutReconciliationEntry
                {
                    Address = x.Key.Address,
                    Amount = requestedAmounts[x.Key.Address],
                    SubmittedAmount = x.Key.Amount,
                    TransactionId = x.Value,
                    Detail = persistenceFailed
                        ? persistenceFailure
                        : acceptanceVerificationFailures[x.Value].Message,
                })
                .Concat(failedTransfers
                    .Where(x => x.Item2 is PayoutOutcomeUncertainException)
                    .Select(x => new PayoutReconciliationEntry
                    {
                        Address = x.Item1.Key,
                        Amount = requestedAmounts[x.Item1.Key],
                        SubmittedAmount = x.Item1.Value,
                        Detail = x.Item2.Message,
                    }))
                .ToArray(),
            NotAttempted = notAttemptedTransfers
                .Select(x => new PayoutReconciliationEntry
                {
                    Address = x.Key,
                    Amount = requestedAmounts[x.Key],
                    Detail = "Wallet submission was not started because payout processing was cancelled",
                })
                .Concat(precisionSkippedBalances.Select(x => new PayoutReconciliationEntry
                {
                    Address = x.Address,
                    Amount = x.Amount,
                    Detail = "Wallet request omitted because the amount is below wallet precision",
                }))
                .ToArray(),
        };
    }

    private static void EnsureDistinctPayoutTransactionIds(
        IReadOnlyDictionary<Balance, string> submittedBalances,
        Tuple<KeyValuePair<string, decimal>, Exception>[] failedTransfers,
        KeyValuePair<string, decimal>[] notAttemptedTransfers,
        IReadOnlyDictionary<string, decimal> requestedAmounts,
        IEnumerable<Balance> precisionSkippedBalances)
    {
        var duplicateTransactionIds = submittedBalances.Values
            .GroupBy(x => x, StringComparer.Ordinal)
            .Where(x => x.Count() > 1)
            .Select(x => x.Key)
            .ToArray();

        if(duplicateTransactionIds.Length == 0)
            return;

        var detail = "Separate wallet submissions returned duplicate transaction id(s): " +
            string.Join(", ", duplicateTransactionIds);
        var reconciliation = CreateBrokenSendManyReconciliation(submittedBalances,
            failedTransfers, notAttemptedTransfers,
            new Dictionary<string, PayoutOutcomeUncertainException>(), requestedAmounts,
            precisionSkippedBalances, detail);

        throw new PayoutOutcomeUncertainException(detail, null, reconciliation);
    }

    private void TryNotifyPayout(Action notify, string outcome)
    {
        try
        {
            notify();
        }
        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BitcoinPayoutHandler.TryNotifyPayout", failure: ex);
        }
    }

    private async Task<IReadOnlyDictionary<string, PayoutOutcomeUncertainException>>
        CollectPayoutTransactionAcceptanceFailuresAsync(IEnumerable<string> txIds,
        CancellationToken ct)
    {
        var failures = new Dictionary<string, PayoutOutcomeUncertainException>();

        foreach(var txId in txIds)
        {
            try
            {
                await EnsurePayoutTransactionAcceptedAsync(txId, ct);
            }
            catch(PayoutOutcomeUncertainException ex)
            {
                failures[txId] = ex;
            }
        }

        return failures;
    }

    private async Task EnsurePayoutTransactionAcceptedAsync(string txId, CancellationToken ct)
    {
        var attempt = 0;

        try
        {
            for(attempt = 1; ; attempt++)
            {
                var mempoolResponse = await GetMempoolEntryAsync(txId, ct);
                string mempoolStatus;

                if(mempoolResponse.Error == null)
                {
                    // Local mempool membership is sufficient acceptance evidence. Bitcoin Core's
                    // unbroadcast flag only means that no peer has acknowledged initial relay yet;
                    // the node retains the transaction and continues attempting relay.
                    if(mempoolResponse.Response is JObject)
                        return;

                    mempoolStatus = $"{BitcoinCommands.GetMempoolEntry} returned no valid entry";
                }
                else
                {
                    if(mempoolResponse.Error.Code == (int) BitcoinRPCErrorCode.RPC_METHOD_NOT_FOUND)
                    {
                        logger.Warn(() => $"[{LogCategory}] Daemon does not support {BitcoinCommands.GetMempoolEntry}; " +
                            $"cannot verify local acceptance of payout transaction {txId}");
                        return;
                    }

                    mempoolStatus = $"{BitcoinCommands.GetMempoolEntry} returned {mempoolResponse.Error.Code}: " +
                        mempoolResponse.Error.Message;
                }

                var walletResponse = await GetWalletTransactionAsync(txId, ct);

                if(walletResponse.Error == null && walletResponse.Response?.Confirmations > 0)
                    return;

                var verificationError = walletResponse.Error != null
                    ? $"{BitcoinCommands.GetTransaction} returned {walletResponse.Error.Code}: {walletResponse.Error.Message}"
                    : $"wallet confirmations: {walletResponse.Response?.Confirmations ?? 0}";

                if(attempt >= PayoutVerificationAttempts)
                {
                    throw new PayoutOutcomeUncertainException(
                        $"Wallet accepted payout transaction {txId}, but it remained absent from the local mempool " +
                        $"and unconfirmed after {PayoutVerificationAttempts} verification attempts " +
                        $"({mempoolStatus}; {verificationError}). Its payment record was persisted to prevent a " +
                        "duplicate payout. Confirm wallet broadcasting is enabled, then broadcast or reconcile " +
                        "the transaction manually");
                }

                logger.Warn(() => $"[{LogCategory}] Payout transaction {txId} could not be verified on " +
                    $"attempt {attempt} of {PayoutVerificationAttempts} ({mempoolStatus}; {verificationError}); " +
                    $"retrying in {PayoutVerificationRetryDelay.TotalSeconds:0} second(s)");

                await DelayPayoutVerificationAsync(PayoutVerificationRetryDelay, ct);
            }
        }
        catch(OperationCanceledException ex)
        {
            // Once a payout is persisted, interrupted verification is financially uncertain.
            // Preserve that classification so PayoutManager retains durable ownership.
            throw new PayoutOutcomeUncertainException(
                $"Payout verification for persisted transaction {txId} was interrupted after " +
                $"attempt {attempt} of {PayoutVerificationAttempts}", ex);
        }
    }

    public double AdjustBlockEffort(double effort)
    {
        return effort;
    }

    #endregion // IPayoutHandler
}
