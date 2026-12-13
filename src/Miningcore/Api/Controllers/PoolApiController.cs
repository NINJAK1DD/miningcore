using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Net;
using Autofac;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Miningcore.Api.Extensions;
using Miningcore.Api.Middlewares;
using Miningcore.Api.Responses;
using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;
using NLog;

namespace Miningcore.Api.Controllers;

[Route("api/pools")]
[ApiController]
public class PoolApiController : ApiControllerBase
{
    public PoolApiController(IComponentContext ctx, IActionDescriptorCollectionProvider _adcp) : base(ctx)
    {
        statsRepo = ctx.Resolve<IStatsRepository>();
        blocksRepo = ctx.Resolve<IBlockRepository>();
        minerRepo = ctx.Resolve<IMinerRepository>();
        shareRepo = ctx.Resolve<IShareRepository>();
        paymentsRepo = ctx.Resolve<IPaymentRepository>();
        clock = ctx.Resolve<IMasterClock>();
        pools = ctx.Resolve<ConcurrentDictionary<string, IMiningPool>>();
        adcp = _adcp;
    }

    private readonly IStatsRepository statsRepo;
    private readonly IBlockRepository blocksRepo;
    private readonly IPaymentRepository paymentsRepo;
    private readonly IMinerRepository minerRepo;
    private readonly IShareRepository shareRepo;
    private readonly IMasterClock clock;
    private readonly IActionDescriptorCollectionProvider adcp;
    private readonly ConcurrentDictionary<string, IMiningPool> pools;

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();

    #region Actions

    private Task<T> FinancialRead<T>(CancellationToken ct, Func<IDbConnection,Task<T>> read) =>
        WithAccountingLedgerAsync((con,tx) => read(con), ct: ct);

    private async Task<decimal?> SummaryTotalPaidAsync(string poolId,CancellationToken ct)
    {
        try { return await FinancialRead(ct, con => statsRepo.GetTotalPoolPaymentsAsync(con,poolId,ct)); }
        catch(ApiException ex) when(ex.ResponseStatusCode == (int)HttpStatusCode.ServiceUnavailable) { return null; }
    }

    [HttpGet]
    public async Task<GetPoolsResponse> Get(CancellationToken ct, [FromQuery] uint topMinersRange = 24)
    {
        var response = new GetPoolsResponse
        {
            Pools = await Task.WhenAll(clusterConfig.Pools.Where(x => x.Enabled).Select(async config =>
            {
                // load stats
                var stats = await cf.Run(ct, con => statsRepo.GetLastPoolStatsAsync(con, config.Id, ct));

                // get pool
                pools.TryGetValue(config.Id, out var pool);

                // map
                var result = config.ToPoolInfo(mapper, stats, pool);

                // enrich
                result.TotalPaid = await SummaryTotalPaidAsync(config.Id,ct);
                result.TotalBlocks = await cf.Run(ct, con => blocksRepo.GetPoolBlockCountAsync(con, config.Id, ct));
                result.TotalConfirmedBlocks = await cf.Run(ct, con => blocksRepo.GetTotalConfirmedBlocksAsync(con, config.Id, ct));
                result.TotalPendingBlocks = await cf.Run(ct, con => blocksRepo.GetTotalPendingBlocksAsync(con, config.Id, ct));
                // get reward of the last confirmed block and set BlockReward
                result.BlockReward = await cf.Run(ct, con => blocksRepo.GetLastConfirmedBlockRewardAsync(con, config.Id, ct));
                var lastBlockTime = await cf.Run(ct, con => blocksRepo.GetLastPoolBlockTimeAsync(con, config.Id, ct));
                result.LastPoolBlockTime = lastBlockTime;

                var payoutConfig = config.PaymentProcessing;
                ConfigurePayoutSchemeConfig(result, payoutConfig);

                if(ShouldCalculatePoolEffort(lastBlockTime, pool))
                {
                    var startTime = lastBlockTime.Value;
                    var poolEffort = await cf.Run(ct, con => shareRepo.GetEffortBetweenCreatedAsync(con, config.Id, pool.ShareMultiplier, startTime, clock.Now, ct));
                    if(poolEffort.HasValue)
                        result.PoolEffort = poolEffort.Value;
                }

                var from = clock.Now.AddHours(-topMinersRange);

                var minersByHashrate = await cf.Run(ct, con => statsRepo.PagePoolMinersByHashrateAsync(con, config.Id, from, 0, 15, ct));

                result.TopMiners = minersByHashrate.Select(mapper.Map<MinerPerformanceStats>).ToArray();

                return result;
            }).ToArray())
        };

        return response;
    }

    [HttpGet("/api/help")]
    public ActionResult GetHelp()
    {
        var tmp = adcp.ActionDescriptors.Items
            .Where(x => x.AttributeRouteInfo != null &&
                IsPublicHelpRoute(x.AttributeRouteInfo.Template))
            .Select(x =>
            {
                // Get and pad http method
                var method = x.ActionConstraints?.OfType<HttpMethodActionConstraint>().FirstOrDefault()?.HttpMethods.First();
                method = $"{method,-5}";

                return $"{method} -> {x.AttributeRouteInfo.Template}";
            });

        // convert curly braces
        var result = string.Join("\n", tmp).Replace("{", "<").Replace("}", ">") + "\n";

        return Content(result);
    }

    internal static bool IsPublicHelpRoute(string template)
    {
        if(string.IsNullOrEmpty(template))
            return false;

        return !AdminApiAuthenticationMiddleware.IsAdminRequest(
            new PathString($"/{template.TrimStart('/')}"));
    }

    [HttpGet("/api/health-check")]
    public ActionResult GetHealthCheck()
    {
        return Content("👍");
    }

    [HttpGet("{poolId}")]
    public async Task<GetPoolResponse> GetPoolInfoAsync(string poolId, CancellationToken ct, [FromQuery] uint topMinersRange = 24)
    {
        var pool = GetPool(poolId);

        // load stats
        var stats = await cf.Run(ct, con => statsRepo.GetLastPoolStatsAsync(con, pool.Id, ct));

        // get pool
        pools.TryGetValue(pool.Id, out var poolInstance);

        var response = new GetPoolResponse
        {
            Pool = pool.ToPoolInfo(mapper, stats, poolInstance)
        };

        // enrich
        response.Pool.TotalPaid = await SummaryTotalPaidAsync(pool.Id,ct);
        response.Pool.TotalBlocks = await cf.Run(ct, con => blocksRepo.GetPoolBlockCountAsync(con, pool.Id, ct));
        response.Pool.TotalConfirmedBlocks = await cf.Run(ct, con => blocksRepo.GetTotalConfirmedBlocksAsync(con, pool.Id, ct));
        response.Pool.TotalPendingBlocks = await cf.Run(ct, con => blocksRepo.GetTotalPendingBlocksAsync(con, pool.Id, ct));
        // get reward of the last confirmed block and set BlockReward
        response.Pool.BlockReward = await cf.Run(ct, con => blocksRepo.GetLastConfirmedBlockRewardAsync(con, pool.Id, ct));
        var lastBlockTime = await cf.Run(ct, con => blocksRepo.GetLastPoolBlockTimeAsync(con, pool.Id, ct));
        response.Pool.LastPoolBlockTime = lastBlockTime;

        var payoutConfig = pool.PaymentProcessing;
        ConfigurePayoutSchemeConfig(response.Pool, payoutConfig);

        if(ShouldCalculatePoolEffort(lastBlockTime, poolInstance))
        {
            var startTime = lastBlockTime.Value;
            var poolEffort = await cf.Run(ct, con => shareRepo.GetEffortBetweenCreatedAsync(con, pool.Id, poolInstance.ShareMultiplier, startTime, clock.Now, ct));
            if(poolEffort.HasValue)
                response.Pool.PoolEffort = poolEffort.Value;
        }

        var from = clock.Now.AddHours(-topMinersRange);

        response.Pool.TopMiners = (await cf.Run(ct, con => statsRepo.PagePoolMinersByHashrateAsync(con, pool.Id, from, 0, 15, ct)))
            .Select(mapper.Map<MinerPerformanceStats>)
            .ToArray();

        return response;
    }

    internal static void ConfigurePayoutSchemeConfig(PoolInfo poolInfo,
        PoolPaymentProcessingConfig payoutConfig)
    {
        // Normal startup requires the runtime configuration. At this defensive
        // API boundary, the runtime source remains authoritative: discard any
        // mapped object when its source is absent instead of fabricating or
        // retaining unsupported payout state.
        if(payoutConfig == null)
        {
            poolInfo.PaymentProcessing = null;
            return;
        }

        // The mapper produced no public contract, so there is nothing to enrich.
        if(poolInfo.PaymentProcessing == null)
            return;

        if(payoutConfig.PayoutScheme is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF)
        {
            var effective = PplnsSettings.Resolve(payoutConfig);
            poolInfo.PaymentProcessing.PayoutSchemeConfig = new() { Factor = effective.Factor,
                BlockFinderPercentage = payoutConfig.PayoutScheme == PayoutScheme.PPLNSBF ? effective.BlockFinderPercentage : null };
            return;
        }

        poolInfo.PaymentProcessing.PayoutSchemeConfig =
            payoutConfig.PayoutSchemeConfig?
                .ToObject<ApiPoolPayoutSchemeConfig>() ??
            new ApiPoolPayoutSchemeConfig();

        // display block finder percentage only if PPLNSBF is activated
        poolInfo.PaymentProcessing.PayoutSchemeConfig.BlockFinderPercentage = null;
    }

    internal static bool ShouldCalculatePoolEffort(DateTime? lastBlockTime, IMiningPool pool)
    {
        return lastBlockTime.HasValue && pool != null;
    }

    [HttpGet("{poolId}/performance")]
    public async Task<GetPoolStatsResponse> GetPoolPerformanceAsync(string poolId,
        [FromQuery(Name = "r")] SampleRange range = SampleRange.Day,
        [FromQuery(Name = "i")] SampleInterval interval = SampleInterval.Hour)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        // set range
        var end = clock.Now;
        DateTime start;

        switch(range)
        {
            case SampleRange.Day:
                start = end.AddDays(-1);
                break;

            case SampleRange.Month:
                start = end.AddDays(-30);
                break;

            default:
                throw new ApiException("invalid interval");
        }

        var stats = await cf.Run(ct, con => statsRepo.GetPoolPerformanceBetweenAsync(con, pool.Id, interval, start, end, ct));

        var response = new GetPoolStatsResponse
        {
            Stats = stats.Select(mapper.Map<AggregatedPoolStats>).ToArray()
        };

        return response;
    }

    [HttpGet("{poolId}/miners")]
    public async Task<MinerPerformanceStats[]> PagePoolMinersAsync(
        string poolId, [FromQuery] int page, [FromQuery] int pageSize = 15, [FromQuery] uint topMinersRange = 24)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        // set range
        var end = clock.Now;
        var start = end.AddHours(-topMinersRange);

        var miners = (await cf.Run(ct, con => statsRepo.PagePoolMinersByHashrateAsync(con, pool.Id, start, page, pageSize, ct)))
            .Select(mapper.Map<MinerPerformanceStats>)
            .ToArray();

        return miners;
    }

    [HttpGet("{poolId}/blocks")]
    public async Task<Responses.Block[]> PagePoolBlocksAsync(
        string poolId, [FromQuery, Range(0, int.MaxValue)] int page,
        [FromQuery, Range(1, MaximumBlockPageSize)] int pageSize = 15,
        [FromQuery] BlockStatus[] state = null)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        var blockStates = state is { Length: > 0 } ?
            state :
            new[] { BlockStatus.Confirmed, BlockStatus.Pending, BlockStatus.Orphaned, BlockStatus.Quarantined };

        var blocks = (await cf.Run(ct, con => blocksRepo.PageBlocksAsync(con, pool.Id, blockStates, page, pageSize, ct)))
            .Select(mapper.Map<Responses.Block>)
            .ToArray();

        // enrich blocks
        var blockInfobaseDict = pool.Template.ExplorerBlockLinks;

        foreach(var block in blocks)
        {
            // compute infoLink
            if(blockInfobaseDict != null)
            {
                blockInfobaseDict.TryGetValue(!string.IsNullOrEmpty(block.Type) ? block.Type : "block", out var blockInfobaseUrl);

                if(!string.IsNullOrEmpty(blockInfobaseUrl))
                {
                    if(blockInfobaseUrl.Contains(CoinMetaData.BlockHeightPH))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHeightPH, block.BlockHeight.ToString(CultureInfo.InvariantCulture));
                    else if(blockInfobaseUrl.Contains(CoinMetaData.BlockHashPH) && !string.IsNullOrEmpty(block.Hash))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHashPH, block.Hash);
                }
            }
        }

        return blocks;
    }

    [HttpGet("/api/v2/pools/{poolId}/blocks")]
    public async Task<PagedResultResponse<Responses.Block[]>> PagePoolBlocksV2Async(
        string poolId, [FromQuery, Range(0, int.MaxValue)] int page,
        [FromQuery, Range(1, MaximumBlockPageSize)] int pageSize = 15,
        [FromQuery] BlockStatus[] state = null)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        var blockStates = state is { Length: > 0 } ?
            state :
            new[] { BlockStatus.Confirmed, BlockStatus.Pending, BlockStatus.Orphaned, BlockStatus.Quarantined };
            
        var (rows,itemCount) = await cf.RunTx((con,tx)=>blocksRepo.PagePublicBlockHistoryAsync(
            con,tx,pool.Id,null,blockStates,page,pageSize,ct),isolation:IsolationLevel.RepeatableRead,ct:ct);
        var pageCount = BlockHistoryPageCount(itemCount,pageSize);
        var blocks = rows
            .Select(mapper.Map<Responses.Block>)
            .ToArray();

        // enrich blocks
        var blockInfobaseDict = pool.Template.ExplorerBlockLinks;

        foreach(var block in blocks)
        {
            // compute infoLink
            if(blockInfobaseDict != null)
            {
                blockInfobaseDict.TryGetValue(!string.IsNullOrEmpty(block.Type) ? block.Type : "block", out var blockInfobaseUrl);

                if(!string.IsNullOrEmpty(blockInfobaseUrl))
                {
                    if(blockInfobaseUrl.Contains(CoinMetaData.BlockHeightPH))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHeightPH, block.BlockHeight.ToString(CultureInfo.InvariantCulture));
                    else if(blockInfobaseUrl.Contains(CoinMetaData.BlockHashPH) && !string.IsNullOrEmpty(block.Hash))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHashPH, block.Hash);
                }
            }
        }

        var response = new PagedResultResponse<Responses.Block[]>(blocks, itemCount, pageCount);
        return response;
    }

    internal static void ValidateFinancialPage(int page,int pageSize)
    {
        if(page<0 || pageSize is <1 or >MaximumBlockPageSize)
            throw new ApiException($"Financial history requires page >= 0 and pageSize between 1 and {MaximumBlockPageSize}", HttpStatusCode.BadRequest);
    }

    [HttpGet("{poolId}/payments")]
    public async Task<Responses.Payment[]> PagePoolPaymentsAsync(
        string poolId, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        var payments = (await FinancialRead(ct, con => paymentsRepo.PagePaymentsAsync(
                con, pool.Id, null, page, pageSize, ct)))
            .Select(mapper.Map<Responses.Payment>)
            .ToArray();

        // enrich payments
        var txInfobaseUrl = pool.Template.ExplorerTxLink;
        var addressInfobaseUrl = pool.Template.ExplorerAccountLink;

        foreach(var payment in payments)
        {
            // compute transaction infoLink
            if(!string.IsNullOrEmpty(txInfobaseUrl))
                payment.TransactionInfoLink = string.Format(txInfobaseUrl, payment.TransactionConfirmationData);

            // pool wallet link
            if(!string.IsNullOrEmpty(addressInfobaseUrl))
                payment.AddressInfoLink = string.Format(addressInfobaseUrl, payment.Address);
        }

        return payments;
    }

    [HttpGet("/api/v2/pools/{poolId}/payments")]
    public async Task<PagedResultResponse<Responses.Payment[]>> PagePoolPaymentsV2Async(
        string poolId, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        var (itemCount, rows) = await FinancialRead(ct, con => paymentsRepo.PaymentsPageAsync(con,pool.Id,null,page,pageSize,ct));
        uint pageCount = (uint)Math.Ceiling(itemCount / (double)pageSize);
        var payments = rows.Select(mapper.Map<Responses.Payment>).ToArray();

        // enrich payments
        var txInfobaseUrl = pool.Template.ExplorerTxLink;
        var addressInfobaseUrl = pool.Template.ExplorerAccountLink;

        foreach(var payment in payments)
        {
            // compute transaction infoLink
            if(!string.IsNullOrEmpty(txInfobaseUrl))
                payment.TransactionInfoLink = string.Format(txInfobaseUrl, payment.TransactionConfirmationData);

            // pool wallet link
            if(!string.IsNullOrEmpty(addressInfobaseUrl))
                payment.AddressInfoLink = string.Format(addressInfobaseUrl, payment.Address);
        }

        var response = new PagedResultResponse<Responses.Payment[]>(payments, itemCount, pageCount);
        return response;
    }

    [HttpGet("{poolId}/miners/{address}")]
    public async Task<Responses.MinerStats> GetMinerInfoAsync(
        string poolId, string address, [FromQuery] SampleRange perfMode = SampleRange.Day)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        // Standalone uses Serializable. The combined node needs fresh catalog
        // snapshots for verification; the financial figures share one SQL statement.
        var statsResult = await WithAccountingLedgerAsync((con, tx) =>
            statsRepo.GetMinerStatsAsync(con, tx, pool.Id, address, ct), IsolationLevel.Serializable,ct);

        Responses.MinerStats stats = null;

        if(statsResult != null)
        {
            stats = mapper.Map<Responses.MinerStats>(statsResult);

            // optional fields
            if(statsResult.LastPayment != null)
            {
                // Set timestamp of last payment
                stats.LastPayment = statsResult.LastPayment.Created;

                // Compute info link
                var baseUrl = pool.Template.ExplorerTxLink;
                if(!string.IsNullOrEmpty(baseUrl))
                    stats.LastPaymentLink = string.Format(baseUrl, statsResult.LastPayment.TransactionConfirmationData);
            }

            var lastBlockTime = await cf.Run(ct, con => blocksRepo.GetLastPoolBlockTimeAsync(con, pool.Id, ct));
            if(lastBlockTime.HasValue)
            {
                var startTime = lastBlockTime.Value;
                var minerEffort = await cf.Run(ct, con => shareRepo.GetMinerEffortBetweenCreatedAsync(con, pool.Id, address, startTime, clock.Now, ct));
                if(minerEffort.HasValue)
                    stats.MinerEffort = minerEffort.Value;
            }

            stats.PerformanceSamples = await GetMinerPerformanceInternal(perfMode, pool, address, ct);

            // Only PendingShares still needs shareMultiplier.
            // BestShare / BestSessionShare come from actualdifficulty,
            // which is already in the network-comparable scale exposed by the API.
            if(pool.Template.Family is CoinFamily.Bitcoin or
               CoinFamily.BitcoinBlake2b)
            {
                var shareMultiplier = pool.Template.As<BitcoinTemplate>().ShareMultiplier;
                stats.PendingShares *= shareMultiplier;
            }

            // add total confirmed and pending blocks
            var totalConfirmedBlocks = await cf.Run(ct, con => statsRepo.GetMinerTotalConfirmedBlocksAsync(con, pool.Id, address, ct));
            var totalPendingBlocks = await cf.Run(ct, con => statsRepo.GetMinerTotalPendingBlocksAsync(con, pool.Id, address, ct));
            stats.TotalConfirmedBlocks = totalConfirmedBlocks;
            stats.TotalPendingBlocks = totalPendingBlocks;
        }

        return stats;
    }

    [HttpGet("{poolId}/miners/{address}/blocks")]
    public async Task<Responses.Block[]> PageMinerBlocksAsync(
        string poolId, string address,
        [FromQuery, Range(0, int.MaxValue)] int page,
        [FromQuery, Range(1, MaximumBlockPageSize)] int pageSize = 15,
        [FromQuery] BlockStatus[] state = null)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var blockStates = state is { Length: > 0 } ?
            state :
            new[] { BlockStatus.Confirmed, BlockStatus.Pending, BlockStatus.Orphaned, BlockStatus.Quarantined };

        var blocks = (await cf.Run(ct, con => blocksRepo.PageMinerBlocksAsync(con, pool.Id, address, blockStates, page, pageSize, ct)))
            .Select(mapper.Map<Responses.Block>)
            .ToArray();

        // enrich blocks
        var blockInfobaseDict = pool.Template.ExplorerBlockLinks;

        foreach(var block in blocks)
        {
            // compute infoLink
            if(blockInfobaseDict != null)
            {
                blockInfobaseDict.TryGetValue(!string.IsNullOrEmpty(block.Type) ? block.Type : "block", out var blockInfobaseUrl);

                if(!string.IsNullOrEmpty(blockInfobaseUrl))
                {
                    if(blockInfobaseUrl.Contains(CoinMetaData.BlockHeightPH))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHeightPH, block.BlockHeight.ToString(CultureInfo.InvariantCulture));
                    else if(blockInfobaseUrl.Contains(CoinMetaData.BlockHashPH) && !string.IsNullOrEmpty(block.Hash))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHashPH, block.Hash);
                }
            }
        }

        return blocks;
    }

    [HttpGet("/api/v2/pools/{poolId}/miners/{address}/blocks")]
    public async Task<PagedResultResponse<Responses.Block[]>> PageMinerBlocksV2Async(
        string poolId, string address,
        [FromQuery, Range(0, int.MaxValue)] int page,
        [FromQuery, Range(1, MaximumBlockPageSize)] int pageSize = 15,
        [FromQuery] BlockStatus[] state = null)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;
        
        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var blockStates = state is { Length: > 0 } ?
            state :
            new[] { BlockStatus.Confirmed, BlockStatus.Pending, BlockStatus.Orphaned, BlockStatus.Quarantined };
        
        var (rows,itemCount) = await cf.RunTx((con,tx)=>blocksRepo.PagePublicBlockHistoryAsync(
            con,tx,pool.Id,address,blockStates,page,pageSize,ct),isolation:IsolationLevel.RepeatableRead,ct:ct);
        var pageCount = BlockHistoryPageCount(itemCount,pageSize);
        var blocks = rows
            .Select(mapper.Map<Responses.Block>)
            .ToArray();

        // enrich blocks
        var blockInfobaseDict = pool.Template.ExplorerBlockLinks;

        foreach(var block in blocks)
        {
            // compute infoLink
            if(blockInfobaseDict != null)
            {
                blockInfobaseDict.TryGetValue(!string.IsNullOrEmpty(block.Type) ? block.Type : "block", out var blockInfobaseUrl);

                if(!string.IsNullOrEmpty(blockInfobaseUrl))
                {
                    if(blockInfobaseUrl.Contains(CoinMetaData.BlockHeightPH))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHeightPH, block.BlockHeight.ToString(CultureInfo.InvariantCulture));
                    else if(blockInfobaseUrl.Contains(CoinMetaData.BlockHashPH) && !string.IsNullOrEmpty(block.Hash))
                        block.InfoLink = blockInfobaseUrl.Replace(CoinMetaData.BlockHashPH, block.Hash);
                }
            }
        }

        var response = new PagedResultResponse<Responses.Block[]>(blocks, itemCount, pageCount);
        return response;
    }

    internal static uint BlockHistoryPageCount(uint total,int pageSize) => (uint)(((long)total+pageSize-1)/pageSize);

    [HttpGet("{poolId}/miners/{address}/payments")]
    public async Task<Responses.Payment[]> PageMinerPaymentsAsync(
        string poolId, string address, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var payments = (await FinancialRead(ct, con => paymentsRepo.PagePaymentsAsync(
                con, pool.Id, address, page, pageSize, ct)))
            .Select(mapper.Map<Responses.Payment>)
            .ToArray();

        // enrich payments
        var txInfobaseUrl = pool.Template.ExplorerTxLink;
        var addressInfobaseUrl = pool.Template.ExplorerAccountLink;

        foreach(var payment in payments)
        {
            // compute transaction infoLink
            if(!string.IsNullOrEmpty(txInfobaseUrl))
                payment.TransactionInfoLink = string.Format(txInfobaseUrl, payment.TransactionConfirmationData);

            // pool wallet link
            if(!string.IsNullOrEmpty(addressInfobaseUrl))
                payment.AddressInfoLink = string.Format(addressInfobaseUrl, payment.Address);
        }

        return payments;
    }

    [HttpGet("/api/v2/pools/{poolId}/miners/{address}/payments")]
    public async Task<PagedResultResponse<Responses.Payment[]>> PageMinerPaymentsV2Async(
        string poolId, string address, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);
        
        var (itemCount, rows) = await FinancialRead(ct,con=>paymentsRepo.PaymentsPageAsync(con,pool.Id,address,page,pageSize,ct));
        uint pageCount = (uint)Math.Ceiling(itemCount / (double)pageSize);
        var payments = rows.Select(mapper.Map<Responses.Payment>).ToArray();

        // enrich payments
        var txInfobaseUrl = pool.Template.ExplorerTxLink;
        var addressInfobaseUrl = pool.Template.ExplorerAccountLink;

        foreach(var payment in payments)
        {
            // compute transaction infoLink
            if(!string.IsNullOrEmpty(txInfobaseUrl))
                payment.TransactionInfoLink = string.Format(txInfobaseUrl, payment.TransactionConfirmationData);

            // pool wallet link
            if(!string.IsNullOrEmpty(addressInfobaseUrl))
                payment.AddressInfoLink = string.Format(addressInfobaseUrl, payment.Address);
        }

        var response = new PagedResultResponse<Responses.Payment[]>(payments, itemCount, pageCount);
        return response;
    }

    [HttpGet("{poolId}/miners/{address}/balancechanges")]
    public async Task<Responses.BalanceChange[]> PageMinerBalanceChangesAsync(
        string poolId, string address, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var balanceChanges = (await FinancialRead(ct, con => paymentsRepo.PageBalanceChangesAsync(
                con, pool.Id, address, page, pageSize, ct)))
            .Select(mapper.Map<Responses.BalanceChange>)
            .ToArray();

        return balanceChanges;
    }

    [HttpGet("/api/v2/pools/{poolId}/miners/{address}/balancechanges")]
    public async Task<PagedResultResponse<Responses.BalanceChange[]>> PageMinerBalanceChangesV2Async(
        string poolId, string address, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);
        
        var (itemCount, rows) = await FinancialRead(ct,con=>paymentsRepo.BalanceChangesPageAsync(con,pool.Id,address,page,pageSize,ct));
        uint pageCount = (uint)Math.Ceiling(itemCount / (double)pageSize);
        var balanceChanges = rows.Select(mapper.Map<Responses.BalanceChange>).ToArray();

        var response = new PagedResultResponse<Responses.BalanceChange[]>(balanceChanges, itemCount, pageCount);
        return response;
    }

    [HttpGet("{poolId}/miners/{address}/earnings/daily")]
    public async Task<AmountByDate[]> PageMinerEarningsByDayAsync(
        string poolId, string address, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var earnings = (await FinancialRead(ct, con => paymentsRepo.PageMinerPaymentsByDayAsync(
                con, pool.Id, address, page, pageSize, ct)))
            .ToArray();

        return earnings;
    }

    [HttpGet("/api/v2/pools/{poolId}/miners/{address}/earnings/daily")]
    public async Task<PagedResultResponse<AmountByDate[]>> PageMinerEarningsByDayV2Async(
        string poolId, string address, [FromQuery] int page, [FromQuery] int pageSize = 15)
    {
        ValidateFinancialPage(page,pageSize);
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var (itemCount, rows) = await FinancialRead(ct, con => paymentsRepo.DailyEarningsPageAsync(con,pool.Id,address,page,pageSize,ct));
        uint pageCount = (uint)Math.Ceiling(itemCount / (double)pageSize);
        var earnings = rows.ToArray();

        var response = new PagedResultResponse<AmountByDate[]>(earnings, itemCount, pageCount);
        return response;
    }

    [HttpGet("{poolId}/miners/{address}/performance")]
    public async Task<Responses.WorkerPerformanceStatsContainer[]> GetMinerPerformanceAsync(
        string poolId, string address, [FromQuery] SampleRange mode = SampleRange.Day)
    {
        var pool = GetPool(poolId);
        var ct = HttpContext.RequestAborted;

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var result = await GetMinerPerformanceInternal(mode, pool, address, ct);

        return result;
    }

    [HttpGet("{poolId}/miners/{address}/settings")]
    public async Task<Responses.MinerSettings> GetMinerSettingsAsync(string poolId, string address)
    {
        var pool = GetPool(poolId);

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);

        var result = await WithAccountingLedgerAsync((con,tx) => minerRepo.GetSettingsAsync(con, tx, pool.Id, address), ct: HttpContext?.RequestAborted ?? default);

        if(result == null)
            throw new ApiException("No settings found", HttpStatusCode.NotFound);

        return mapper.Map<Responses.MinerSettings>(result);
    }

    #endregion // Actions

    private async Task<Responses.WorkerPerformanceStatsContainer[]> GetMinerPerformanceInternal(
        SampleRange mode, PoolConfig pool, string address, CancellationToken ct)
    {
        Persistence.Model.Projections.WorkerPerformanceStatsContainer[] stats = null;
        var end = clock.Now;
        DateTime start;

        switch(mode)
        {
            case SampleRange.Hour:
                end = end.AddSeconds(-end.Second);

                start = end.AddHours(-1);

                stats = await cf.Run(ct, con => statsRepo.GetMinerPerformanceBetweenThreeMinutelyAsync(con, pool.Id, address, start, end, ct));
                break;

            case SampleRange.Day:
                // set range
                if(end.Minute < 30)
                    end = end.AddHours(-1);

                end = end.AddMinutes(-end.Minute);
                end = end.AddSeconds(-end.Second);

                start = end.AddDays(-1);

                stats = await cf.Run(ct, con => statsRepo.GetMinerPerformanceBetweenHourlyAsync(con, pool.Id, address, start, end, ct));
                break;

            case SampleRange.Month:
                if(end.Hour < 12)
                    end = end.AddDays(-1);

                end = end.Date;

                // set range
                start = end.AddMonths(-1);

                stats = await cf.Run(ct, con => statsRepo.GetMinerPerformanceBetweenDailyAsync(con, pool.Id, address, start, end, ct));
                break;
        }

        // map
        var result = mapper.Map<Responses.WorkerPerformanceStatsContainer[]>(stats);
        return result;
    }
}
