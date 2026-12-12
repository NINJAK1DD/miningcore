using System.Data;
using Autofac;
using AutoMapper;
using Miningcore.Blockchain.Beam.Configuration;
using Miningcore.Blockchain.Beam.DaemonRequests;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Native;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rest;
using Miningcore.Rpc;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using Contract = Miningcore.Contracts.Contract;
using Newtonsoft.Json.Linq;

namespace Miningcore.Blockchain.Beam;

[CoinFamily(CoinFamily.Beam)]
public class BeamPayoutHandler : PayoutHandlerBase,
    IPayoutHandler
{
    public BeamPayoutHandler(
        IComponentContext ctx,
        IConnectionFactory cf,
        IMapper mapper,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo,
        IPaymentRepository paymentRepo,
        IMasterClock clock,
        IHttpClientFactory httpClientFactory,
        IMessageBus messageBus) :
        base(cf, mapper, shareRepo, blockRepo, balanceRepo, paymentRepo, clock, messageBus)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);

        this.ctx = ctx;
        this.httpClientFactory = httpClientFactory;
    }

    private readonly IComponentContext ctx;
    private IHttpClientFactory httpClientFactory;
    private SimpleRestClient restClient;
    private RpcClient rpcClientWallet;
    private BeamPoolConfigExtra extraPoolConfig;
    private string network;

    protected override string LogCategory => "Beam Payout Handler";
    
    protected virtual Task<RpcResponse<ValidateAddressResponse>> ReadWalletAddressAsync(string address, CancellationToken ct) =>
        rpcClientWallet.ExecuteAsync<ValidateAddressResponse>(logger, BeamWalletCommands.ValidateAddress, ct,
            new ValidateAddressRequest { Address = address });

    private async Task<bool> EnsureBalance(decimal requiredAmount, BeamCoinTemplate coin, CancellationToken ct)
    {
        var response = await rpcClientWallet.ExecuteAsync<GetBalanceResponse>(logger, BeamWalletCommands.GetBalance, ct, new {});
        
        if(response.Error != null)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BeamPayoutHandler.EnsureBalance", code: response.Error?.Code);
            return false;
        }

        var balance = response.Response.Balance / BeamConstants.SmallestUnit;

        if(balance < requiredAmount)
        {
            logger.Info(() => $"[{LogCategory}] {FormatAmount(requiredAmount)} required for payment, but only have {FormatAmount(balance)} available yet. Will try again.");
            return false;
        }

        logger.Info(() => $"[{LogCategory}] Current balance is {FormatAmount(balance)}");
        return true;
    }

    protected async Task<string> PayoutBalanceAsync(Balance balance,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(string.IsNullOrWhiteSpace(balance.Address))
            throw new InvalidDataException("Missing Beam payout address; no transaction submitted");
        var address = await ReadWalletAddressAsync(balance.Address, ct);
        var validation = ValidateAddressResponse.Interpret(address);
        ct.ThrowIfCancellationRequested();
        if(validation.Valid != true)
            throw new InvalidDataException(validation.Valid == null ? "Beam wallet address validation unavailable; no transaction submitted" :
                "Beam payout address is invalid or has no offline payments left; no transaction submitted");
        if(string.Equals(address.Response.Type, "max_privacy", StringComparison.OrdinalIgnoreCase))
            logger.Warn("Beam payout uses a Max Privacy address intended for one-time use (identity withheld)");
        // Callers normalize the complete batch before admission and tracking. Never
        // silently truncate here: payment persistence must debit exactly what was sent.
        var amount = checked((ulong)(balance.Amount * BeamConstants.SmallestUnit));
        if(amount == 0 || amount / BeamConstants.SmallestUnit != balance.Amount)
            throw new InvalidDataException("Beam payout is not a positive whole number of groth");

        var request = new SendTransactionRequest
        {
            From = poolConfig.Address,
            Address = balance.Address,
            Value = amount,
            Offline = validation.Offline
        };
        
        // send command
        TrackPayoutSubmission(ct, balance);
        var response = await SubmitTransactionAsync(request, ct);
        
        WalletSubmissionOutcome.ThrowIfUnknown(response.Error,
            BeamWalletCommands.SendTransaction);

        if(response.Error != null)
            throw new Exception($"{BeamWalletCommands.SendTransaction} returned error: {response.Error.Message} code {response.Error.Code}");
        
        var txHash = WalletSubmissionOutcome.RequireTransactionId(
            response.Response?.TxId, BeamWalletCommands.SendTransaction);
        logger.Info(() => $"[{LogCategory}] Payment transaction id: {txHash}");

        // update db
        await PersistPaymentsAsync(new[] { balance }, txHash);

        // done
        return txHash;
    }

    protected virtual Task<RpcResponse<SendTransactionResponse>> SubmitTransactionAsync(
        SendTransactionRequest request, CancellationToken ct) =>
        rpcClientWallet.ExecuteAsync<SendTransactionResponse>(logger,
            BeamWalletCommands.SendTransaction, ct, request);

    #region IPayoutHandler

    internal static Balance[] WalletBalances(Balance[] balances) => balances
        .Where(b=>b.Amount>0)
        .Select(b=>b with { Amount=decimal.Round(b.Amount,8,MidpointRounding.ToZero) })
        .Where(b=>b.Amount>0).ToArray();

    public virtual async Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
    {
        Contract.RequiresNonNull(pc);

        poolConfig = pc;
        clusterConfig = cc;
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<BeamPoolConfigExtra>();

        logger = LogUtil.GetPoolScopedLogger(typeof(BeamPayoutHandler), pc);

        // configure standard daemon
        var jsonSerializerSettings = ctx.Resolve<JsonSerializerSettings>();
        
        // configure explorer daemon
        var daemonEndpoints = pc.Daemons
            .Where(x => x.Category?.ToLower() == BeamConstants.ExplorerDaemonCategory)
            .ToArray();
            
        var restEndpoint = daemonEndpoints.First();
        restClient = DaemonRestClient.Create(httpClientFactory, restEndpoint,
            poolConfig.Id, RpcDiagnostics.EndpointIndex(poolConfig.Daemons, restEndpoint));
        
        // configure wallet daemon
        var walletDaemonEndpoints = pc.Daemons
            .Where(x => x.Category?.ToLower() == BeamConstants.WalletDaemonCategory)
            .Select(x =>
            {
                if(string.IsNullOrEmpty(x.HttpPath))
                    x.HttpPath = BeamConstants.WalletDaemonRpcLocation;

                return x;
            })
            .ToArray();

        rpcClientWallet = new RpcClient(walletDaemonEndpoints.First(), jsonSerializerSettings, messageBus, pc.Id);
        
        // method available only since wallet API v6.1, so upgrade your node in order to enjoy that feature
        // https://github.com/BeamMW/beam/wiki/Beam-wallet-protocol-API-v6.1
        var responseNetwork = await rpcClientWallet.ExecuteAsync<GetVersionResponse>(logger, BeamWalletCommands.GetVersion, ct, new {});
        if(responseNetwork.Error != null)
        {
            network = responseNetwork.Response?.Network;
        }
        
        else
        {
            network = "N/A [>= wallet API v6.1]";
        }
    }

    public async Task<Block[]> ClassifyBlocksAsync(IMiningPool pool, Block[] blocks, CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);
        Contract.RequiresNonNull(blocks);

        GetStatusResponse lastBlock;
        try { lastBlock = await restClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct); }
        catch(Exception ex) when(IsObservationFailure(ex, ct))
        {
            logger.Warn("Beam explorer tip unavailable; block classifications remain pending");
            return Array.Empty<Block>();
        }
        // Agreement at the candidate height proves identity, not depth. Read the
        // wallet tip once for the pass; neither source can advance maturity alone.
        var status = await rpcClientWallet.ExecuteAsync<GetBalanceResponse>(logger, BeamWalletCommands.GetBalance, ct);
        ct.ThrowIfCancellationRequested();
        if(status.Error != null || status.Response == null) return Array.Empty<Block>();
        var tip = CorroboratedTip(lastBlock?.Height ?? 0, status.Response.Height);
        var (result, overdue) = await ClassifyObservedBlocksAsync(blocks, tip, async block =>
        {
            var request = new GetBlockHeaderRequest { Height = block.BlockHeight };
            var rpcResult = await rpcClientWallet.ExecuteAsync<GetBlockHeaderResponse>(logger, BeamWalletCommands.GetBlockHeaders, ct, request);
            ct.ThrowIfCancellationRequested();
            if(rpcResult.Error != null)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamPayoutHandler.ClassifyBlocksAsync", code: rpcResult.Error.Code);
                return false;
            }
            return await ClassifyCandidateAsync(block, tip, rpcResult.Response,
                () => restClient.Get<GetBlockResponse>(BeamExplorerCommands.GetBlock + block.BlockHeight, ct));
        }, ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamPayoutHandler.ClassifyBlocksAsync", failure: ex), ct);
        if(overdue > 0) logger.Warn(() => $"Beam: {overdue} blocks remain unresolved at least 60 confirmations beyond maturity; check wallet and explorer agreement before settlement");
        return result;
    }

    internal static ulong CorroboratedTip(ulong explorer, ulong wallet) => Math.Min(explorer, wallet);

    internal static async Task<(Block[] Changed, int Overdue)> ClassifyObservedBlocksAsync(Block[] blocks, ulong tip,
        Func<Block,Task<bool>> classify, Action<Exception> onUnavailable, CancellationToken ct)
    {
        var result = new List<Block>();
        var overdue = 0;
        foreach(var block in blocks)
        {
            ct.ThrowIfCancellationRequested();
            try { if(await classify(block)) result.Add(block); }
            catch(Exception ex) when(IsObservationFailure(ex, ct)) { onUnavailable(ex); }
            if(block.Status == BlockStatus.Pending && tip >= block.BlockHeight &&
                tip - block.BlockHeight >= BeamConstants.PayoutMinBlockConfirmations + 60) overdue++;
        }
        return (result.ToArray(), overdue);
    }

    private static bool IsObservationFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or System.IO.IOException or
            System.Text.Json.JsonException or Newtonsoft.Json.JsonException or OperationCanceledException;

    internal static async Task<bool> ClassifyCandidateAsync(Block block, ulong tip, GetBlockHeaderResponse header,
        Func<Task<GetBlockResponse>> loadReward)
    {
        const int proofLength = BeamConstants.SolutionSize + BeamConstants.NonceSize;
        if(block.Status != BlockStatus.Pending || tip < block.BlockHeight || block.BlockHeight == 0 ||
            header?.Height != block.BlockHeight || !Stratum.ProofHex.IsExact(header.BlockHash, 64))
            return false;

        // Stock block_details encodes the whole PoW struct: indices, nonce,
        // then four bytes of packed difficulty. Compare the proof at offset zero,
        // never a substring or the height alone.
        if(!Stratum.ProofHex.IsExact(header.Pow, proofLength + 8)) return false;
        bool matches;
        if(Stratum.ProofHex.IsExact(block.Hash, proofLength))
            matches = header.Pow.StartsWith(block.Hash, StringComparison.OrdinalIgnoreCase);
        else if(string.IsNullOrEmpty(block.Hash) && Stratum.ProofHex.IsExact(block.TransactionConfirmationData, 64))
        {
            // Legacy prefixed submissions stored SHA256(solution), not the header hash.
            var digest = System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(header.Pow[..BeamConstants.SolutionSize]));
            matches = Convert.ToHexString(digest).Equals(block.TransactionConfirmationData, StringComparison.OrdinalIgnoreCase);
        }
        else return false;

        var depth = tip - block.BlockHeight;
        if(depth < BeamConstants.PayoutMinBlockConfirmations)
        {
            if(!matches) return false;
            block.ConfirmationProgress = (double)depth / BeamConstants.PayoutMinBlockConfirmations;
            block.NotifyBlockConfirmationProgressOnUpdate = block.Type != BeamConstants.UncertainBlockType;
            return true;
        }

        var reward = await loadReward();
        if(reward?.Height != block.BlockHeight ||
            !header.BlockHash.Equals(reward.Hash, StringComparison.OrdinalIgnoreCase)) return false;
        block.CustodialClassificationIdentity = CustodialBlockIdentity.Capture(block);
        block.BeamObservedTip = tip;
        if(matches)
        {
            if(reward.Subsidy == 0) return false;
            block.BeamWinningProof = header.Pow[..proofLength].ToLowerInvariant();
            if(block.Type == BeamConstants.UncertainBlockType)
            {
                block.Type = null;
                block.NotifyBlockFoundOnUpdate = true;
            }
            block.Status = BlockStatus.Confirmed;
            block.Hash = header.BlockHash;
            block.Reward = (decimal)reward.Subsidy / BeamConstants.SmallestUnit;
        }
        else
        {
            block.Status = BlockStatus.Orphaned;
            block.Reward = 0;
        }
        block.ConfirmationProgress = 1;
        block.NotifyBlockUnlockedOnUpdate = block.Type != BeamConstants.UncertainBlockType;
        return true;
    }

    public async Task PayoutAsync(IMiningPool pool, Balance[] balances, CancellationToken ct)
    {
        Contract.RequiresNonNull(balances);

        balances=WalletBalances(balances);
        if(balances.Length==0) return;
        var coin = poolConfig.Template.As<BeamCoinTemplate>();
        var infoResponse = await restClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);

        if (infoResponse.PeersCount < 3)
        {
            logger.Warn(() => $"[{LogCategory}] Payout aborted. Not enough peers (4 required)");
            return;
        }
        
        // ensure there's enough balance
        if(!await EnsureBalance(balances.Sum(x => x.Amount), coin, ct))
            return;
        
        await TrackPayoutAsync(balances, () => PayoutTrackedAsync(balances, ct));
    }

    protected virtual async Task PayoutTrackedAsync(Balance[] balances,
        CancellationToken ct)
    {
        var successfulBalances = new List<Balance>();
        var txHashes = new List<string>();

        try
        {
            foreach(var balance in balances)
            {
                try
                {
                    var txHash = await PayoutBalanceAsync(balance, ct);
                    successfulBalances.Add(balance);
                    txHashes.Add(txHash);
                }

                catch(OperationCanceledException) when(ct.IsCancellationRequested)
                {
                    // TrackPayoutSubmission rejected cancellation before the wallet boundary.
                    // RpcClient reports cancellation during the wallet call as transport error
                    // -500, so a direct cancellation here is still pre-submission.
                    throw;
                }
                catch(Exception ex)
                {
                    WalletSubmissionOutcome.RethrowIfUnknown(ex,
                        BeamWalletCommands.SendTransaction);

                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "BeamPayoutHandler.PayoutTrackedAsync", failure: ex);

                    NotifyPayoutFailure(poolConfig.Id, new[] { balance }, ex.Message, ex);
                }
            }
        }
        finally
        {
            // TrackPayoutAsync flushes this on conclusive completion or ordinary cancellation,
            // and discards it if a later wallet outcome is genuinely uncertain.
            if(txHashes.Any())
                NotifyPayoutSuccess(poolConfig.Id, successfulBalances.ToArray(),
                    txHashes.ToArray(), null);
        }
    }

    public double AdjustBlockEffort(double effort)
    {
        return effort;
    }

    #endregion // IPayoutHandler
}
