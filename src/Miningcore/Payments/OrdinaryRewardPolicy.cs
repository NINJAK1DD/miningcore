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

    private static bool RequiresTerms(PoolConfig pool) =>
        IsCustodialCoin(pool) && pool.PaymentProcessing?.Enabled == true;

    private static string MiningOnly(PoolConfig pool) =>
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

    internal sealed class RecoveryChecks(IEnumerable<PoolConfig> pools, Action<string> report)
    {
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
