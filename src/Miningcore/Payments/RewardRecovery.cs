using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Mining;
using Newtonsoft.Json.Linq;
using static Miningcore.Payments.OrdinaryRewardPolicy;

namespace Miningcore.Payments;

// Validation and caches are scoped to one offline import, never to live configuration.
internal sealed class RewardRecovery(IEnumerable<PoolConfig> pools, Action<string> report)
{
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

    private readonly Dictionary<PoolConfig,PoolConfig> projections = new();
    private readonly Dictionary<PoolConfig,HashSet<string>> mergedPolicies = new();

    private InvalidDataException Refuse(string message)
    {
        report(message);
        return new InvalidDataException(message);
    }

    private PoolConfig Terms(PoolConfig pool)
    {
        if(pool.RecoveryRewardTerms==null) return pool;
        if(projections.TryGetValue(pool,out var cached)) return cached;
        var projected=pool.RecoveryRewardTerms.ToObject<PoolConfig>(
            Newtonsoft.Json.JsonSerializer.Create(ConfigurationJson.CreateSerializerSettings()));
        projected.Template=pool.Template;
        return projections[pool]=projected;
    }

    private static string AuxiliaryId(PoolConfig pool)
    {
        // Do not bind a retired pool's recipient or payment fields just
        // to discover whether it belongs to this recovery operation.
        if(pool.RecoveryRewardTerms is {} raw)
            return raw["mergedMining"] is JObject route && route["enabled"]?.Type==JTokenType.Boolean &&
                route["enabled"].Value<bool>() && route["auxPoolId"]?.Type==JTokenType.String
                ? route["auxPoolId"].Value<string>() : null;
        var live=MergedMiningConfigLoader.GetNormalizedConfig(pool);
        return live is { Enabled:true } ? live.AuxPoolId : null;
    }

    private HashSet<string> Routes(PoolConfig pool)
    {
        if(mergedPolicies.TryGetValue(pool,out var cached)) return cached;
        var result=new HashSet<string>(StringComparer.Ordinal);
        foreach(var source in pools)
        {
            var auxId=AuxiliaryId(source);
            if(auxId==null || source!=pool && !string.Equals(auxId,pool.Id,StringComparison.OrdinalIgnoreCase))
                continue;
            var aux=pools.SingleOrDefault(x=>string.Equals(x.Id,auxId,StringComparison.OrdinalIgnoreCase));
            if(aux==null) continue;
            var pair=Merged(Terms(source),Terms(aux));
            result.Add(source==pool ? pair.Parent : pair.Auxiliary);
        }
        return mergedPolicies[pool]=result;
    }

    internal void Check(Blockchain.Share share,PoolConfig pool)
    {
        if(!share.IsBlockCandidate || share.BlockRecordEmitted || share.BlockType=="bitcoin-coinbase-direct")
            return;
        var merged=share.BlockType is "merged-parent" or "merged-parent-uncertain" or "auxpow" or "auxpow-claim";
        if(pool.Template==null && pool.RecoveryRewardTerms!=null)
            throw Refuse("Cannot verify block terms. Restore the original coin template before retrying journal import.");
        if(!merged && share.OrdinaryRewardPolicy==null && share.MiningOnlyPolicy==null && !IsCustodialCoin(pool) &&
            (share.BlockType!="bitcoin-direct" || pool.Template is BitcoinTemplate))
            return; // Includes ordinary BTCB2B and BTRE PPS candidates.
        if(share.MiningOnlyPolicy==null && (string.IsNullOrEmpty(share.OrdinaryRewardPolicy) ||
            share.OrdinaryRewardPolicy.StartsWith("ordinary-v1:",StringComparison.Ordinal)))
            throw Refuse("Missing or legacy reward terms. Preserve the journal and import and drain it on the previous release before cutover; do not infer payment terms.");
        try
        {
            if(merged)
            {
                if(share.MiningOnlyPolicy==null && Routes(pool).Contains(share.OrdinaryRewardPolicy)) return;
            }
            else
            {
                var target=Terms(pool);
                if(Capture(target)==share.OrdinaryRewardPolicy && MiningOnly(target)==share.MiningOnlyPolicy) return;
            }
        }
        catch(Exception ex) when(ex is Newtonsoft.Json.JsonException or InvalidDataException or InvalidOperationException or ArgumentException or PoolStartupException)
        {
            // Invalid fields can contain secrets. Report the remedy, not the raw input.
            throw Refuse("Invalid reward policy. Preserve the journal and restore the original terms and relevant merged route before retrying.");
        }
        throw Refuse("Reward policy mismatch. Preserve the journal and restore the original terms, including both sides of any merged route, before retrying.");
    }
}
