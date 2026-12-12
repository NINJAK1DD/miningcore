using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Miningcore.Configuration;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Mining;
using Miningcore.Persistence.Postgres.Repositories;
using Newtonsoft.Json.Linq;

namespace Miningcore.Payments;

// A fingerprint is evidence of the original terms, never authority to
// reconstruct a reward or to infer the terms of an unstamped legacy row.
internal static class OrdinaryRewardPolicy
{
    internal static bool IsCustodialCoin(PoolConfig pool) => pool.Template is BitcoinTemplate coin &&
        coin.Symbol?.ToUpperInvariant() is "BTC" or "BCH" or "LTC" or "DOGE";

    internal static string Capture(PoolConfig pool)
    {
        if(!IsCustodialCoin(pool) || pool.PaymentProcessing is not { Enabled:true } payment)
            return null;

        var settings=payment.PayoutScheme is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF
            ? PplnsSettings.Resolve(payment) : null;
        static string Number(decimal value) => value.ToString("G29",CultureInfo.InvariantCulture);
        var terms=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
            pool.Id, Coin=pool.Template.Symbol.ToUpperInvariant(), Scheme=payment.PayoutScheme.ToString(),
            Factor=Number(settings?.Factor ?? 0), Finder=Number(settings?.BlockFinderPercentage ?? 0),
            Recipients=(pool.RewardRecipients ?? []).OrderBy(x=>x.Address,StringComparer.Ordinal)
                .ThenBy(x=>x.Type).ThenBy(x=>x.Percentage)
                .Select(x=>new {x.Address,x.Type,Fee=Number(x.Percentage),Self=x.Address==pool.Address})
        });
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

    // The offline reader intentionally discards live daemon, listener and
    // wallet settings. Bind this small projection lazily: a malformed live
    // configuration must not obstruct recovery of unrelated share records.
    internal static JObject RecoveryTerms(JObject source)
    {
        static JObject Pick(JObject obj,params string[] names)
        {
            var result=new JObject();
            foreach(var name in names)
                if(obj.GetValue(name,StringComparison.OrdinalIgnoreCase) is {} token)
                    result[name]=token.DeepClone();
            return result;
        }
        var terms=Pick(source,"id","address","rewardRecipients");
        if(source.GetValue("paymentProcessing",StringComparison.OrdinalIgnoreCase) is JObject payment)
            terms["paymentProcessing"]=Pick(payment,"enabled","payoutScheme","payoutSchemeConfig");
        if(source.GetValue("mergedMining",StringComparison.OrdinalIgnoreCase) is JObject route)
            terms["mergedMining"]=Pick(route,"enabled","auxPoolId","requireAuxAddress","routeRevision");
        return terms;
    }

    internal static void CheckRecovery(Blockchain.Share share,PoolConfig pool,IEnumerable<PoolConfig> pools,Action<string> report)
    {
        InvalidDataException Refuse(string message)
        {
            report(message);
            return new InvalidDataException(message);
        }
        if(!share.IsBlockCandidate || share.BlockRecordEmitted || share.BlockType=="bitcoin-coinbase-direct")
            return;
        var merged=share.BlockType is "merged-parent" or "merged-parent-uncertain" or "auxpow" or "auxpow-claim";
        if(!merged && share.OrdinaryRewardPolicy==null && !IsCustodialCoin(pool) &&
            share.BlockType!="bitcoin-direct" && !(pool.RecoveryRewardTerms!=null && pool.Template==null))
            return;
        if(string.IsNullOrEmpty(share.OrdinaryRewardPolicy) || share.OrdinaryRewardPolicy.StartsWith("ordinary-v1:",StringComparison.Ordinal))
            throw Refuse("Missing or legacy reward terms. Preserve the journal and import and drain it on the previous release before cutover; do not infer payment terms.");

        static PoolConfig Terms(PoolConfig p)
        {
            if(p.RecoveryRewardTerms==null) return p;
            var projected=p.RecoveryRewardTerms.ToObject<PoolConfig>(
                Newtonsoft.Json.JsonSerializer.Create(ConfigurationJson.CreateSerializerSettings()));
            projected.Template=p.Template;
            return projected;
        }
        var target=Terms(pool);
        if(!merged && Capture(target)==share.OrdinaryRewardPolicy) return;
        if(merged)
        {
            var parentSide=share.BlockType is "merged-parent" or "merged-parent-uncertain";
            foreach(var source in pools)
            {
                if(parentSide && source.Id!=pool.Id) continue;
                var parent=Terms(source);
                var route=MergedMiningConfigLoader.GetNormalizedConfig(parent);
                if(route is not { Enabled:true }) continue;
                var aux=pools.SingleOrDefault(x=>string.Equals(x.Id,route.AuxPoolId,StringComparison.OrdinalIgnoreCase));
                if(aux==null || (!parentSide && aux.Id!=pool.Id)) continue;
                var pair=Merged(parent,Terms(aux));
                if((parentSide?pair.Parent:pair.Auxiliary)==share.OrdinaryRewardPolicy) return;
            }
        }
        throw Refuse("Reward policy mismatch. Preserve the journal and restore the original terms, including both sides of any merged route, before retrying.");
    }

    // Keep the unresolved-index predicate literal, including NULL block types.
    internal const string Mismatch=@"SELECT EXISTS(SELECT FROM blocks WHERE poolid=@poolId
        AND status IN ('pending','quarantined')
        AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
        AND CASE WHEN type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
            THEN (ordinaryrewardpolicy COLLATE ""C"" = ANY(@merged)) IS NOT TRUE
            ELSE ordinaryrewardpolicy COLLATE ""C"" IS DISTINCT FROM @policy END)";

    // Include late journal imports. Take the gate only after the allocation,
    // then use a new READ COMMITTED statement while holding it through commit.
    internal static async Task<bool> SealAsync(IDbConnection con,IDbTransaction tx,string poolId,string policy,string[] merged) =>
        await con.ExecuteScalarAsync<bool>("SELECT pg_catalog.pg_try_advisory_xact_lock("+BlockRepository.RoundGate+")",new {poolId},tx)
        && !await HasMismatchAsync(con,tx,poolId,policy,default,merged);

    internal static Task<bool> HasMismatchAsync(IDbConnection con,IDbTransaction tx,string poolId,string policy,CancellationToken ct,string[] merged) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition(Mismatch,new {poolId,policy,merged},tx,cancellationToken:ct));

    internal static async Task VerifyAsync(IDbConnection con,string poolId,string policy,CancellationToken ct,string[] merged=null)
    {
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS(SELECT FROM pg_catalog.pg_attribute
            WHERE attrelid=to_regclass('blocks') AND attname='ordinaryrewardpolicy' AND NOT attisdropped
            AND atttypid='text'::regtype AND NOT attnotnull AND NOT atthasdef)
            AND EXISTS(SELECT FROM pg_index i JOIN pg_class x ON x.oid=i.indexrelid
                WHERE i.indrelid='blocks'::regclass AND x.relname='idx_blocks_custodial_credit'
                AND i.indisvalid AND i.indisunique AND i.indimmediate AND i.indnkeyatts=2
                AND pg_get_indexdef(i.indexrelid,1,true)='poolid' AND pg_get_indexdef(i.indexrelid,2,true)='blockheight'
                AND i.indpred IS NOT NULL)",cancellationToken:ct)))
            throw new PoolStartupException("Ordinary rewards require add_ordinary_reward_policy.sql. Stop writers and follow docs/database.md before upgrading.",poolId);
        if(await con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS(SELECT FROM blocks WHERE poolid=@poolId
            AND type IS DISTINCT FROM 'bitcoin-coinbase-direct' AND status='confirmed'
            GROUP BY blockheight HAVING count(*)>1)",new {poolId},cancellationToken:ct)))
            throw new PoolStartupException($"Pool '{poolId}' has duplicate paid heights. Keep payouts paused and reconcile with check-ordinary-reward-cutover.sql.",poolId);
        if(await HasMismatchAsync(con,null,poolId,policy,ct,merged ?? []))
            throw new PoolStartupException($"Pool '{poolId}' has unresolved custodial rewards with different or unknown payout terms. Restore both original route policies and drain or reconcile before cutover. See docs/database.md.",poolId);
    }
}
