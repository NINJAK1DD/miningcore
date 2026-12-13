using Autofac;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.Progpow.Custom.Firo;
using Miningcore.Blockchain.Progpow.Custom.Kiiro;
using Miningcore.Blockchain.Progpow.Custom.Realichain;
using Miningcore.Blockchain.Progpow.Custom.Telestai;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Crypto;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Rpc;
using Miningcore.Stratum;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;

namespace Miningcore.Blockchain.Progpow;

public class ProgpowJobManager : BitcoinJobManagerBase<ProgpowJob>
{
    public ProgpowJobManager(
        IComponentContext ctx,
        IMasterClock clock,
        IMessageBus messageBus,
        IExtraNonceProvider extraNonceProvider) :
        base(ctx, clock, messageBus, extraNonceProvider)
    {
    }

    private ProgpowCoinTemplate coin;

    private async Task<RpcResponse<BlockTemplate>> GetBlockTemplateAsync(CancellationToken ct)
    {
        var result = await rpc.ExecuteAsync<BlockTemplate>(logger,
            BitcoinCommands.GetBlockTemplate, ct, extraPoolConfig?.GBTArgs ?? (object) GetBlockTemplateParams());

        return result;
    }

    private RpcResponse<BlockTemplate> GetBlockTemplateFromJson(string json)
    {
        var result = JsonConvert.DeserializeObject<JsonRpcResponse>(json);

        return new RpcResponse<BlockTemplate>(result!.ResultAs<BlockTemplate>());
    }

    internal static ProgpowJob CreateJob(string symbol)
    {
        switch(symbol)
        {
            case "FIRO":
                return new FiroJob();
            case "KIIRO":
                return new KiiroJob();
            case "REALI":
                return new RealichainJob();
            case "TLS":
                return new TelestaiJob();
        }
        
        return new ProgpowJob();
    }

    private double ShareMultiplier => coin.ShareMultiplier;


    protected override void PostChainIdentifyConfigure()
    {
        base.PostChainIdentifyConfigure();

        if(poolConfig.EnableInternalStratum == false || coin.HeaderHasherValue is not IHashAlgorithmInit hashInit)
            return;

        if(!hashInit.DigestInit(poolConfig))
            logger.Error(() => $"{hashInit.GetType().Name} initialization failed");
    }

    protected override async Task PostStartInitAsync(CancellationToken ct)
    {
        if(poolConfig.EnableInternalStratum == true)
        {
            // make sure we have a current light cache
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

            do
            {
                var blockTemplate = await GetBlockTemplateAsync(ct);

                if(blockTemplate?.Response != null)
                {
                    logger.Info(() => "Loading current light cache ...");

                    await coin.ProgpowHasher.GetCacheAsync(logger, (int) blockTemplate.Response.Height, ct);

                    logger.Info(() => "Loaded current light cache");
                    break;
                }

                logger.Info(() => "Waiting for first valid block template");
            } while(await timer.WaitForNextTickAsync(ct));
        }
        await base.PostStartInitAsync(ct);
    }

    protected override async Task<(bool IsNew, bool Force)> UpdateJob(CancellationToken ct, bool forceUpdate, string via = null, string json = null)
    {
        try
        {
            if(forceUpdate)
                lastJobRebroadcast = clock.Now;

            var response = string.IsNullOrEmpty(json) ?
                await GetBlockTemplateAsync(ct) :
                GetBlockTemplateFromJson(json);

            // may happen if daemon is currently not connected to peers
            if(response.Error != null || response.Response == null)
            {
                RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Warn, "ProgpowJobManager.UpdateJob", code: response.Error?.Code);
                return (false, PreserveForceForVerifiedJob(forceUpdate, ct));
            }

            var blockTemplate = response.Response;
            var job = currentJob;

            var isNew = job == null ||
                (blockTemplate != null &&
                    (job.BlockTemplate?.PreviousBlockhash != blockTemplate.PreviousBlockhash ||
                        blockTemplate.Height > job.BlockTemplate?.Height));

            if(isNew)
                messageBus.NotifyChainHeight(poolConfig.Id, blockTemplate.Height, poolConfig.Template);

            if(isNew || forceUpdate)
            {
                job = CreateJob(coin.Symbol);

                var blockHeight = blockTemplate?.Height ?? currentJob.BlockTemplate.Height;

                var progpowHasher = await coin.ProgpowHasher.GetCacheAsync(logger, (int) blockHeight, ct);

                job.Init(blockTemplate, NextJobId(),
                    poolConfig, extraPoolConfig, clusterConfig, clock, poolAddressDestination, network, isPoS,
                    ShareMultiplier, coin.CoinbaseHasherValue, coin.HeaderHasherValue, coin.BlockHasherValue, progpowHasher);

                if(isNew)
                {
                    if(via != null)
                        logger.Info(() => $"Detected new block {blockTemplate.Height} [{via}]");
                    else
                        logger.Info(() => $"Detected new block {blockTemplate.Height}");

                    // update stats
                    BlockchainStats.LastNetworkBlockTime = clock.Now;
                    BlockchainStats.BlockHeight = blockTemplate.Height;
                    BlockchainStats.NetworkDifficulty = job.Difficulty;
                    BlockchainStats.NextNetworkTarget = blockTemplate.Target;
                    BlockchainStats.NextNetworkBits = blockTemplate.Bits;
                }

                else
                {
                    if(via != null)
                        logger.Debug(() => $"Template update {blockTemplate?.Height} [{via}]");
                    else
                        logger.Debug(() => $"Template update {blockTemplate?.Height}");
                }

                currentJob = job;
            }

            return (isNew, forceUpdate);
        }

        catch(OperationCanceledException)
        {
            // ignored
        }

        catch(Exception ex)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "ProgpowJobManager.UpdateJob", failure: ex);
        }

        return (false, PreserveForceForVerifiedJob(forceUpdate, ct));
    }

    protected override object GetJobParamsForStratum(bool isNew)
    {
        var job = currentJob;
        return job?.GetJobParams(isNew);
    }

    public override ProgpowJob GetJobForStratum()
    {
        var job = currentJob;
        return job;
    }

    #region API-Surface

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<ProgpowCoinTemplate>();

        if(pc.EnableInternalStratum == true)
        {
            coin.ProgpowHasher.Setup(3);
        }

        base.Configure(pc, cc);
    }

    public object[] GetSubscriberData(StratumConnection worker)
    {
        Contract.RequiresNonNull(worker);

        var context = worker.ContextAs<ProgpowWorkerContext>();

        // assign unique ExtraNonce1 to worker (miner)
        context.ExtraNonce1 = extraNonceProvider.Next();

        // setup response data
        var responseData = new object[]
        {
            context.ExtraNonce1,
        };

        return responseData;
    }

    public void PrepareWorkerJob(ProgpowWorkerJob workerJob, out string headerHash)
    {
        headerHash = null;

        var job = currentJob;

        if(job != null)
            job.PrepareWorkerJob(workerJob, out headerHash);
    }

    public async ValueTask<Share> SubmitShareAsync(StratumConnection worker, object submission,
        CancellationToken ct)
    {
        Contract.RequiresNonNull(worker);

        // Validate raw JSON without coercing numbers, objects or nested arrays to
        // strings. Null and malformed shapes must follow the recoverable wire path.
        var submitParams = submission switch
        {
            object[] { Length: 5 } values when values.All(x => x is string) => values,
            JArray { Count: 5 } values when values.All(x => x.Type == JTokenType.String) =>
                values.Select(x => (object) x.Value<string>()).ToArray(),
            _ => throw new StratumException(StratumError.Other, "invalid params")
        };

        var context = worker.ContextAs<ProgpowWorkerContext>();

        // extract params
        var workerValue = (submitParams[0] as string)?.Trim();
        var jobId = submitParams[1] as string;
        var nonce = ProofHex.StripRequiredPrefix(submitParams[2] as string, 16, "nonce");
        var headerHash = ProofHex.StripRequiredPrefix(submitParams[3] as string, 64, "header hash");
        var mixHash = ProofHex.StripRequiredPrefix(submitParams[4] as string, 64, "mix hash");

        if(string.IsNullOrEmpty(workerValue))
            throw new StratumException(StratumError.Other, "missing or invalid workername");

        ProgpowWorkerJob job;

        lock(context)
        {
            if((job = context.GetJob(jobId)) == null)
                throw new StratumException(StratumError.MinusOne, "invalid jobid");
        }

        if(job == null)
            throw new StratumException(StratumError.JobNotFound, "job not found");


        // validate & process
        var (share, blockHex) = job.ProcessShare(logger, worker, nonce, headerHash, mixHash);

        // enrich share with common data
        share.PoolId = poolConfig.Id;
        share.IpAddress = worker.RemoteEndpoint.Address.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Source = clusterConfig.ClusterName;
        share.Created = clock.Now;

        // if block candidate, submit & check if accepted by network
        if(share.IsBlockCandidate)
        {
            logger.Info(() => $"Submitting block {share.BlockHeight} [{share.BlockHash}]");

            var acceptResponse = await SubmitBlockAsync(share, blockHex, ct);

            // is it still a block candidate?
            share.IsBlockCandidate = acceptResponse.Accepted;

            if(share.IsBlockCandidate)
            {
                logger.Info(() => $"Daemon accepted block {share.BlockHeight} [{share.BlockHash}] (miner identity withheld)");

                OnBlockFound();

                // persist the coinbase transaction-hash to allow the payment processor
                // to verify later on that the pool has received the reward for the block
                share.TransactionConfirmationData = acceptResponse.CoinbaseTx;
            }

            else
            {
                // clear fields that no longer apply
                share.TransactionConfirmationData = null;
            }
        }

        return share;
    }

    #endregion // API-Surface
}
