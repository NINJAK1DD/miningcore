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
    
    protected virtual async Task<(bool IsValid, bool IsOffline)> ValidateAddress(
        string address, CancellationToken ct)
    {
        if(string.IsNullOrEmpty(address))
            return (false, false);
        
        var IsOffline = false;
        var request = new ValidateAddressRequest
        {
            Address = address
        };
        
        // address validation
        var responseWalletRpc = await rpcClientWallet.ExecuteAsync<ValidateAddressResponse>(logger, BeamWalletCommands.ValidateAddress, ct, request);
        
        // Beam wallets come with a lot of flavors
        // I tried to enable payments for most of them but there could be some margin for errors
        // https://github.com/BeamMW/beam/wiki/Beam-wallet-protocol-API-v7.1#create_address
        if (!responseWalletRpc.Response?.IsValid == false)
            return (false, IsOffline);
        
        if (responseWalletRpc.Response?.Type.ToLower() == "max_privacy")
        {
            logger.Warn(() => $"Worker {address} uses a 'Max Privacy' wallet, intended to be used only one time");
        }
        
        else if (responseWalletRpc.Response?.Type.ToLower() == "offline")
        {
            IsOffline = true;
            logger.Info(() => $"Worker {address} uses an 'Offline' wallet. Number of offline payments left: {responseWalletRpc.Response?.Payments}");
            return (responseWalletRpc.Response?.Payments > 0, IsOffline);
        }

        return (responseWalletRpc.Response?.IsValid == true, IsOffline);
    }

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
        // send transaction
        logger.Info(() => $"[{LogCategory}] Sending {FormatAmount(balance.Amount)} to {balance.Address}");

        var amount = (ulong) Math.Floor(balance.Amount * BeamConstants.SmallestUnit);
        
        var (IsValid, IsOffline) = await ValidateAddress(balance.Address, ct);

        var request = new SendTransactionRequest
        {
            From = poolConfig.Address,
            Address = balance.Address,
            Value = amount,
            Offline = IsOffline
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

        var pageSize = 100;
        var pageCount = (int) Math.Ceiling(blocks.Length / (double) pageSize);
        var result = new List<Block>();
        var lastBlock = await restClient.Get<GetStatusResponse>(BeamExplorerCommands.GetStatus, ct);

        for(var i = 0; i < pageCount; i++)
        {
            // get a page full of blocks
            var page = blocks
                .Skip(i * pageSize)
                .Take(pageSize)
                .ToArray();

            // NOTE: beam-node does not support batch-requests???
            for(var j = 0; j < page.Length; j++)
            {
                var block = page[j];
                
                var request = new GetBlockHeaderRequest
                {
                    Height = block.BlockHeight
                };
                
                var rpcResult = await rpcClientWallet.ExecuteAsync<GetBlockHeaderResponse>(logger, BeamWalletCommands.GetBlockHeaders, ct, request);

                if(rpcResult.Error != null)
                {
                    RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "BeamPayoutHandler.ClassifyBlocksAsync", code: rpcResult.Error?.Code);
                    continue;
                }

                if(await ClassifyCandidateAsync(block, lastBlock?.Height ?? 0, rpcResult.Response,
                    () => restClient.Get<GetBlockResponse>(BeamExplorerCommands.GetBlock + block.BlockHeight, ct)))
                    result.Add(block);
            }
        }

        return result.ToArray();
    }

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

        if(matches)
        {
            var reward = await loadReward();
            if(reward?.Height != block.BlockHeight || reward.Subsidy == 0 ||
                !header.BlockHash.Equals(reward.Hash, StringComparison.OrdinalIgnoreCase)) return false;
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
