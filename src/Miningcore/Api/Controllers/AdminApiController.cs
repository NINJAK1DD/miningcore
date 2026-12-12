using Autofac;
using Microsoft.AspNetCore.Mvc;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Persistence.Repositories;
using Miningcore.Util;
using System.Collections.Concurrent;
using System.Net;
using NLog;
using NLog.Targets;

namespace Miningcore.Api.Controllers;

[Route("api/admin")]
[ApiController]
public class AdminApiController : ApiControllerBase
{
    public AdminApiController(IComponentContext ctx) : base(ctx)
    {
        gcStats = ctx.Resolve<Responses.AdminGcStats>();
        minerRepo = ctx.Resolve<IMinerRepository>();
        pools = ctx.Resolve<ConcurrentDictionary<string, IMiningPool>>();
        paymentsRepo = ctx.Resolve<IPaymentRepository>();
        balanceRepo = ctx.Resolve<IBalanceRepository>();
    }

    private readonly IPaymentRepository paymentsRepo;
    private readonly IBalanceRepository balanceRepo;
    private readonly IMinerRepository minerRepo;
    private readonly ConcurrentDictionary<string, IMiningPool> pools;

    private readonly Responses.AdminGcStats gcStats;

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();

    #region Actions

    [HttpGet("payment/wallet-control")]
    public async Task<ActionResult<Miningcore.Payments.WalletPayoutControlState>> GetWalletPayoutControl(CancellationToken ct)
    {
        try
        {
            return await Miningcore.Payments.WalletPayoutControlState.ReadAsync(
                Persistence.Postgres.PgConnectionFactory.ForLocalAccounting(cf), ct);
        }
        catch(Exception) when(!ct.IsCancellationRequested)
        {
            // Never present unavailable state as resumed, or leak database diagnostics.
            return StatusCode(503, new { state = "unknown", newWalletBatchesAllowed = false });
        }
    }

    [HttpPut("logging/level/{level}")]
    public ActionResult<string> SetLoggingLevel(string level)
    {
        if (string.IsNullOrEmpty(level))
            throw new ApiException("Invalid logging level", HttpStatusCode.BadRequest);

        var logLevel = LogLevel.FromString(level);

        if (logLevel == null)
            throw new ApiException("Invalid logging level", HttpStatusCode.BadRequest);

        foreach (var rule in LogManager.Configuration.LoggingRules)
        {
            rule.EnableLoggingForLevel(logLevel);
            rule.SetLoggingLevels(logLevel, LogLevel.Fatal); // set minimum logging level
        }

        Target target = LogManager.Configuration.FindTargetByName("console");

        if (target != null)
        {
            var loggingConfig = LogManager.Configuration;

            loggingConfig.AddRule(logLevel, LogLevel.Fatal, target);

            LogManager.Configuration = loggingConfig;
        }

        LogManager.ReconfigExistingLoggers();

        logger.Info($"Logging level set to {level}");
        return "Ok";
    }

    [HttpPut("payment/processing/enable")]
    public ActionResult<string> EnablePoolsPaymentProcessing()
    {
        var targetPools = pools.Values.Where(pool => pool.Config.Enabled).ToArray();
        ValidatePaymentProcessingToggle(targetPools, true);

        var poolIdsUpdated = new List<string>();
        foreach(var pool in targetPools)
        {
            poolIdsUpdated.Add(pool.Config.Id);
            pool.Config.PaymentProcessing.Enabled = true;
        }

        // Join the poolIdsUpdated into CSV string
        var poolIdsCsv = String.Join(",", poolIdsUpdated);
        logger.Info(()=> $"Enabled payment processing for pool {poolIdsCsv}");

        return poolIdsCsv;
    }

    [HttpPut("payment/processing/disable")]
    public ActionResult<string> DisablePoolsPaymentProcessing()
    {
        var targetPools = pools.Values.Where(pool => pool.Config.Enabled).ToArray();
        ValidatePaymentProcessingToggle(targetPools, false);

        var poolIdsUpdated = new List<string>();
        foreach(var pool in targetPools)
        {
            poolIdsUpdated.Add(pool.Config.Id);
            pool.Config.PaymentProcessing.Enabled = false;
        }

        // Join the poolIdsUpdated into CSV string
        var poolIdsCsv = String.Join(",", poolIdsUpdated);
        logger.Info(()=> $"Disabled payment processing for pool {poolIdsCsv}");

        return poolIdsCsv;
    }

    [HttpPut("payment/processing/{poolId}/enable")]
    public ActionResult<string> EnablePoolPaymentProcessing(string poolId)
    {
        if (string.IsNullOrEmpty(poolId))
            throw new ApiException("Missing pool ID", HttpStatusCode.BadRequest);

        pools.TryGetValue(poolId, out var poolInstance);
        if(poolInstance == null)
            return "-1";

        ValidatePaymentProcessingToggle(new[] { poolInstance }, true);
        poolInstance.Config.PaymentProcessing.Enabled = true;
        logger.Info(()=> $"Enabled payment processing for pool {poolId}");
        return "Ok";
    }

    [HttpPut("payment/processing/{poolId}/disable")]
    public ActionResult<string> DisablePoolPaymentProcessing(string poolId)
    {
        if (string.IsNullOrEmpty(poolId))
            throw new ApiException("Missing pool ID", HttpStatusCode.BadRequest);

        pools.TryGetValue(poolId, out var poolInstance);
        if(poolInstance == null)
            return "-1";

        ValidatePaymentProcessingToggle(new[] { poolInstance }, false);
        poolInstance.Config.PaymentProcessing.Enabled = false;
        logger.Info(()=> $"Disabled payment processing for pool {poolId}");
        return "Ok";
    }

    [HttpGet("stats/gc")]
    public ActionResult<Responses.AdminGcStats> GetGcStats()
    {
        gcStats.GcGen0 = GC.CollectionCount(0);
        gcStats.GcGen1 = GC.CollectionCount(1);
        gcStats.GcGen2 = GC.CollectionCount(2);
        gcStats.MemAllocated = FormatUtil.FormatCapacity(GC.GetTotalMemory(false));

        return gcStats;
    }

    [HttpPost("forcegc")]
    public ActionResult<string> ForceGc()
    {
        GC.Collect(2, GCCollectionMode.Forced);
        return "Ok";
    }

    [HttpGet("pools/{poolId}/miners/{address}/getbalance")]
    public async Task<decimal> GetMinerBalanceAsync(string poolId, string address)
    {
        // Balances remain queryable for configured pools that are temporarily disabled.
        var pool = FindPoolIncludingDisabled(poolId);
        if(pool == null)
            throw new ApiException($"Unknown pool {poolId}", HttpStatusCode.NotFound);

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        address = NormalizeMinerAddress(pool, address);
        return await WithAccountingLedgerAsync((con,tx) => balanceRepo.GetBalanceAsync(con, pool.Id, address), ct: HttpContext?.RequestAborted ?? default);
    }

    [HttpGet("pools/{poolId}/miners/{address}/settings")]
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

    [HttpPut("pools/{poolId}/miners/{address}/settings")]
    public async Task<Responses.MinerSettings> SetMinerSettingsAsync(string poolId, string address,
        [FromBody] Responses.MinerSettings settings)
    {
        var pool = GetPool(poolId);

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        if(settings == null)
            throw new ApiException("Invalid or missing settings", HttpStatusCode.BadRequest);

        address = NormalizeMinerAddress(pool, address);

        // map settings
        var mapped = mapper.Map<Persistence.Model.MinerSettings>(settings);

        // clamp limit
        if(pool.PaymentProcessing != null)
            mapped.PaymentThreshold = Math.Max(mapped.PaymentThreshold, pool.PaymentProcessing.MinimumPayment);

        mapped.PoolId = pool.Id;
        mapped.Address = address;

        var result = await WithAccountingLedgerAsync(async (con, tx) =>
        {
            await minerRepo.UpdateSettingsAsync(con, tx, mapped);

            return await minerRepo.GetSettingsAsync(con, tx, mapped.PoolId, mapped.Address);
        },System.Data.IsolationLevel.ReadCommitted, HttpContext?.RequestAborted ?? default);

        logger.Info(()=> $"Updated settings for pool {pool.Id}, miner {address}");

        return mapper.Map<Responses.MinerSettings>(result);
    }

    #endregion // Actions

    private void ValidatePaymentProcessingToggle(IEnumerable<IMiningPool> targetPools,
        bool enable)
    {
        if(clusterConfig.PaymentProcessing?.Paused == true)
            throw new ApiException(
                "The payout processor is paused for this process; changing payment processing requires a controlled restart",
                HttpStatusCode.Conflict);

        if(!enable)
        {
            // An auxiliary recorder need not expose a Stratum listener. Inspect the
            // configured relationship, not just the target pool's own mergedMining flag.
            var requiredPools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var parent in clusterConfig.Pools ?? Array.Empty<PoolConfig>())
            {
                if(!parent.Enabled)
                    continue;
                var merged = MergedMiningConfigLoader.GetNormalizedConfig(parent);
                if(merged?.Enabled != true)
                    continue;
                requiredPools.Add(parent.Id);
                requiredPools.Add(merged.AuxPoolId);
            }

            var required = targetPools.FirstOrDefault(pool => requiredPools.Contains(pool.Config.Id));
            if(required != null)
                throw new ApiException(
                    $"Cannot disable payment processing for active merged-mining pool '{required.Config.Id}'; " +
                    "stop Miningcore and use a controlled restart. To pause payouts, retain both pool " +
                    "payment switches and set cluster-level paymentProcessing.paused=true; " +
                    "other pools remain individually controllable through their per-pool routes",
                    HttpStatusCode.Conflict);
        }

        var protectedPool = targetPools
            .Select(pool =>
            {
                pool.Config.Extra.TryExtensionDataAs(
                    out BitcoinPoolConfigExtra extra,
                    out var bindingError);
                return new
                {
                    Pool = pool,
                    IsPps = pool.Config.PaymentProcessing?.PayoutScheme ==
                        PayoutScheme.PPS,
                    IsDirectSolo = BitcoinPoolConfigPolicy
                        .ResolveSoloCoinbasePayout(pool.Config, extra,
                            bindingError),
                };
            })
            .FirstOrDefault(x => x.Pool.Config.Enabled &&
                (x.IsPps || x.IsDirectSolo));
        if(protectedPool == null)
            return;

        var pool = protectedPool.Pool;
        var mode = protectedPool.IsPps ? "PPS" : "direct-SOLO";

        if(!enable)
            throw new ApiException(
                $"Cannot disable payment processing while {mode} pool '{pool.Config.Id}' " +
                "is accepting shares; stop Miningcore and make the change through a " +
                "controlled restart. " + (protectedPool.IsPps
                    ? "Non-PPS pools remain individually controllable through "
                    : "Other pools remain individually controllable through ") +
                "their per-pool routes",
                HttpStatusCode.Conflict);

        if(clusterConfig.PaymentProcessing?.Enabled != true)
            throw new ApiException(
                $"Cannot enable payment processing for {mode} pool '{pool.Config.Id}' " +
                "because cluster-level payment processing was not active at startup; use a " +
                $"controlled restart with a valid {mode} configuration",
                HttpStatusCode.Conflict);
    }
}
