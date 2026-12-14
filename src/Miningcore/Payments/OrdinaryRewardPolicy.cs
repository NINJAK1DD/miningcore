using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Miningcore.Configuration;
using Miningcore.Blockchain.Zano;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Mining;
using Miningcore.Persistence.Postgres.Repositories;

namespace Miningcore.Payments;

// A fingerprint is evidence of the original terms, never authority to
// reconstruct a reward or to infer the terms of an unstamped legacy row.
internal static class OrdinaryRewardPolicy
{
    internal static bool IsCustodialCoin(PoolConfig pool) => ZanoDeployment.IsZano(pool) || pool.Template is BitcoinTemplate coin &&
        coin.Symbol?.ToUpperInvariant() is "BTC" or "BCH" or "LTC" or "DOGE";

    private static bool RequiresTerms(PoolConfig pool) =>
        ZanoDeployment.IsZano(pool) || IsCustodialCoin(pool) && pool.PaymentProcessing?.Enabled == true;

    internal static string MiningOnly(PoolConfig pool) =>
        IsCustodialCoin(pool) && !RequiresTerms(pool)
            ? "mining-only-v1:" + Convert.ToHexString(SHA256.HashData(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {pool.Id,Coin=pool.Template.Symbol.ToUpperInvariant()})))
            : null;

    internal static void StampCandidate(PoolConfig pool, Blockchain.Share share)
    {
        share.OrdinaryRewardPolicy = pool.OrdinaryRewardPolicy;
        share.MiningOnlyPolicy = MiningOnly(pool);
    }

    internal static bool MatchesLiveCandidate(PoolConfig pool, Blockchain.Share share)
    {
        if(!share.IsBlockCandidate || share.BlockRecordEmitted || share.BlockType=="bitcoin-coinbase-direct")
            return true;
        if(share.BlockType is "merged-parent" or "merged-parent-uncertain" or "auxpow" or "auxpow-claim")
            return share.MiningOnlyPolicy==null && pool.MergedRewardPolicies.Contains(share.OrdinaryRewardPolicy,StringComparer.Ordinal);
        return share.OrdinaryRewardPolicy == pool.OrdinaryRewardPolicy && share.MiningOnlyPolicy == MiningOnly(pool)
            && (!RequiresTerms(pool) || share.OrdinaryRewardPolicy!=null);
    }

    internal static string Capture(PoolConfig pool)
    {
        if(!RequiresTerms(pool))
            return null;

        var payment=pool.PaymentProcessing;
        if(ZanoDeployment.IsZano(pool) && payment?.PayoutScheme != PayoutScheme.SOLO)
            throw new PoolStartupException("Zano requires original SOLO terms pending #334; preserve pooled receipts.", pool.Id);
        var settings=payment.PayoutScheme is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF
            ? PplnsSettings.Resolve(payment) : null;
        static string Number(decimal value) => value.ToString("G29",CultureInfo.InvariantCulture);
        var terms=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
            pool.Id, Coin=pool.Template is ZanoCoinTemplate ? "ZANO" : pool.Template.Symbol.ToUpperInvariant(), Scheme=payment.PayoutScheme.ToString(),
            Factor=Number(settings?.Factor ?? 0), Finder=Number(settings?.BlockFinderPercentage ?? 0),
            Recipients=(pool.RewardRecipients ?? []).OrderBy(x=>x.Address,StringComparer.Ordinal)
                .ThenBy(x=>x.Type).ThenBy(x=>x.Percentage)
                .Select(x=>new {x.Address,x.Type,Fee=Number(x.Percentage),Self=x.Address==pool.Address})
        });
        if(ZanoDeployment.IsZano(pool))
        {
            // Wrap only Zano: changing even one byte of the Bitcoin-family
            // encoding would strand previously commissioned reward policies.
            var coin = ZanoDeployment.RequireTerms(pool);
            var wallet = ZanoDeployment.WalletTerms(pool);
            terms = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
                Terms = terms, Chain = "zano-v3", Genesis = ZanoDeployment.ExpectedGenesis(pool), coin.Subfamily, coin.AddressPrefix,
                coin.AddressPrefixTestnet, pool.Address,
                coin.AddressPrefixIntegrated, coin.AddressPrefixIntegratedTestnet,
                coin.AddressV2PrefixIntegrated, coin.AddressV2PrefixIntegratedTestnet,
                coin.AuditableAddressPrefix, coin.AuditableAddressPrefixTestnet,
                coin.AuditableAddressIntegratedPrefix, coin.AuditableAddressIntegratedPrefixTestnet,
                wallet.KeepTransactionFees, wallet.MaxFee, wallet.MaximumDestinationPerTransfer,
                Unit = Number(coin.SmallestUnit), Multiplier = Number(coin.BlockrewardMultiplier)
            });
        }
        return "ordinary-v2:"+payment.PayoutScheme+":"+Convert.ToHexString(SHA256.HashData(terms));
    }

    // Both sides commit to the entire route. A shared SOLO auxiliary accepts
    // each configured parent, never a generic auxiliary-only fingerprint.
    internal static (string Parent,string Auxiliary) Merged(PoolConfig parent,PoolConfig auxiliary)
    {
        var route=MergedMiningConfigLoader.GetNormalizedConfig(parent);
        if(route is not { Enabled:true } || !string.Equals(route.AuxPoolId,auxiliary.Id,StringComparison.OrdinalIgnoreCase) ||
            Capture(parent) is not {} p || Capture(auxiliary) is not {} a)
            throw new InvalidDataException("Merged rewards require both original pool identities and payment terms");
        var pair=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
            Parent=p, Auxiliary=a, route.RouteRevision, route.RequireAuxAddress
        });
        var digest=Convert.ToHexString(SHA256.HashData(pair));
        return ("merged-v2:P:"+digest,"merged-v2:A:"+digest);
    }

    internal static void Install(ClusterConfig config)
    {
        foreach(var pool in config.Pools.Where(x=>x.Enabled))
        {
            pool.OrdinaryRewardPolicy=Capture(pool);
            pool.MergedRewardPolicies=[];
        }
        foreach(var (parent,aux) in ShareRelay.ActiveMergedPairs(config))
        {
            var pair=Merged(parent,aux);
            parent.MergedRewardPolicies=[pair.Parent];
            aux.MergedRewardPolicies=[..aux.MergedRewardPolicies,pair.Auxiliary];
        }
    }

    // Keep the unresolved-index predicate literal, including NULL block types.
    private const string Unresolved=@"SELECT EXISTS(SELECT FROM blocks WHERE poolid=@poolId
        AND status IN ('pending','quarantined')
        AND type IS DISTINCT FROM 'bitcoin-coinbase-direct' ";
    private const string WrongPolicy=@"AND CASE WHEN type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
            THEN (ordinaryrewardpolicy COLLATE ""C"" = ANY(@merged)) IS NOT TRUE
            ELSE ordinaryrewardpolicy COLLATE ""C"" IS DISTINCT FROM @policy END)";
    internal const string Mismatch=Unresolved+WrongPolicy;
    private const string IndependentMismatch=Unresolved+@"AND (type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
        AND status='pending' AND blockheight>@height AND created>@created
        AND NOT starts_with(transactionconfirmationdata,'merged-conflict:')) IS NOT TRUE "+WrongPolicy;

    internal enum Allocation { Allow, RetainHistory, Hold }

    internal static async Task<Allocation> EvaluateAsync(IDbConnection con, IDbTransaction tx, PoolConfig pool,
        Persistence.Model.Block stored, bool ordinary, bool allocating)
    {
        var terms = pool.OrdinaryRewardPolicy;
        var stamp = stored.OrdinaryRewardPolicy;
        if(terms != null || stamp != null)
        {
            if(ordinary && (stamp == null || stamp != Capture(pool)))
                return Allocation.Hold;
            if(stored.IsMergedReward && !pool.MergedRewardPolicies.Contains(stamp, StringComparer.Ordinal))
                return Allocation.Hold;
        }

        if(!allocating || !await HasMismatchAsync(con, tx, pool.Id, terms, default, pool.MergedRewardPolicies))
            return Allocation.Allow;

        // A later foreign merged award cannot consume an earlier independent
        // SOLO reward, but could depend on all of that finder's share history.
        if(ordinary && pool.PaymentProcessing?.PayoutScheme == PayoutScheme.SOLO &&
            !await HasMismatchAsync(con, tx, pool.Id, terms, default, pool.MergedRewardPolicies, stored))
            return Allocation.RetainHistory;
        return Allocation.Hold;
    }

    // Include late journal imports. Take the gate only after the allocation,
    // then use a new READ COMMITTED statement while holding it through commit.
    internal static async Task<bool> SealAsync(IDbConnection con,IDbTransaction tx,string poolId,string policy,string[] merged,Persistence.Model.Block independent) =>
        await con.ExecuteScalarAsync<bool>("SELECT pg_catalog.pg_try_advisory_xact_lock("+BlockRepository.RoundGate+")",new {poolId},tx)
        && !await HasMismatchAsync(con,tx,poolId,policy,default,merged,independent);

    internal static Task<bool> HasMismatchAsync(IDbConnection con,IDbTransaction tx,string poolId,string policy,CancellationToken ct,
        string[] merged,Persistence.Model.Block independent=null) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition(independent==null ? Mismatch : IndependentMismatch,
            new {poolId,policy,merged,height=checked((long?)independent?.BlockHeight),created=independent?.Created},tx,cancellationToken:ct));

    internal static readonly string IndexProbe = ReadIndexProbe();

    private static string ReadIndexProbe()
    {
        using var stream=typeof(OrdinaryRewardPolicy).Assembly.GetManifestResourceStream(
            "Miningcore.Persistence.Postgres.Scripts.add_ordinary_reward_policy.sql");
        using var reader=new StreamReader(stream);
        var sections=reader.ReadToEnd().Split(["-- BEGIN REWARD INDEX PROBE","-- END REWARD INDEX PROBE"],StringSplitOptions.None);
        return sections.Length==3 ? sections[1] : throw new InvalidDataException("Missing reward index probe");
    }

    internal static async Task VerifyAsync(IDbConnection con,string poolId,string policy,CancellationToken ct,string[] merged=null)
    {
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS(SELECT FROM pg_catalog.pg_attribute
            WHERE attrelid=to_regclass('blocks') AND attname='ordinaryrewardpolicy' AND NOT attisdropped
            AND atttypid='text'::regtype AND NOT attnotnull AND NOT atthasdef)
            AND ("+IndexProbe+")",cancellationToken:ct)))
            throw new PoolStartupException("Missing reward column or incompatible idx_blocks_custodial_credit or idx_blocks_round_unresolved. Stop writers and verify add_ordinary_reward_policy.sql per docs/database.md.",poolId);
        if(await con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS(SELECT FROM blocks WHERE poolid=@poolId
            AND type IS DISTINCT FROM 'bitcoin-coinbase-direct' AND "+BlockRepository.PaidMerged+
            " GROUP BY blockheight HAVING count(*)>1)",new {poolId},cancellationToken:ct)))
            throw new PoolStartupException($"Pool '{poolId}' has duplicate paid heights. Keep payouts paused and reconcile with check-ordinary-reward-cutover.sql.",poolId);
        if(await HasMismatchAsync(con,null,poolId,policy,ct,merged ?? []))
            throw new PoolStartupException($"Pool '{poolId}' has unresolved custodial rewards with different or unknown payout terms. Restore both original route policies and drain or reconcile before cutover. See docs/database.md.",poolId);
    }
}
