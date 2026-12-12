using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Miningcore.Configuration;
using Miningcore.Mining;
using Miningcore.Persistence.Postgres.Repositories;

namespace Miningcore.Payments;

// A fingerprint is evidence of the original terms, never authority to
// reconstruct a reward or to infer the terms of an unstamped legacy row.
internal static class OrdinaryRewardPolicy
{
    internal static string Capture(PoolConfig pool)
    {
        if(pool.Template is not BitcoinTemplate coin || pool.PaymentProcessing is not { Enabled:true } payment ||
            coin.Symbol?.ToUpperInvariant() is not ("BTC" or "BCH" or "LTC" or "DOGE"))
            return null;

        var settings=payment.PayoutScheme is PayoutScheme.PPLNS or PayoutScheme.PPLNSBF
            ? PplnsSettings.Resolve(payment) : null;
        static string Number(decimal value) => value.ToString("G29",CultureInfo.InvariantCulture);
        var terms=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
            pool.Id, Coin=coin.Symbol.ToUpperInvariant(), Scheme=payment.PayoutScheme.ToString(),
            Factor=Number(settings?.Factor ?? 0), Finder=Number(settings?.BlockFinderPercentage ?? 0),
            Recipients=(pool.RewardRecipients ?? []).Select(x=>new {x.Address,x.Type,Fee=Number(x.Percentage)})
        });
        return "ordinary-v1:"+payment.PayoutScheme+":"+Convert.ToHexString(SHA256.HashData(terms));
    }

    // Include legacy NULL types. Direct coinbases and merged rows have
    // independent evidence and are not ordinary wallet allocations.
    private const string Mismatch=@"SELECT EXISTS(SELECT FROM blocks WHERE poolid=@poolId
        AND status IN ('pending','quarantined')
        AND (type IS NULL OR type NOT IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim','bitcoin-coinbase-direct'))
        AND ordinaryrewardpolicy COLLATE ""C"" IS DISTINCT FROM @policy)";

    // Include late journal imports. Take the gate only after the allocation,
    // then use a new READ COMMITTED statement while holding it through commit.
    internal static async Task<bool> SealAsync(IDbConnection con,IDbTransaction tx,string poolId,string policy) =>
        await con.ExecuteScalarAsync<bool>("SELECT pg_catalog.pg_try_advisory_xact_lock("+BlockRepository.RoundGate+")",new {poolId},tx)
        && !await HasMismatchAsync(con,tx,poolId,policy,default);

    internal static Task<bool> HasMismatchAsync(IDbConnection con,IDbTransaction tx,string poolId,string policy,CancellationToken ct) =>
        con.ExecuteScalarAsync<bool>(new CommandDefinition(Mismatch,new {poolId,policy},tx,cancellationToken:ct));

    internal static async Task VerifyAsync(IDbConnection con,string poolId,string policy,CancellationToken ct)
    {
        if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(@"SELECT EXISTS(SELECT FROM pg_catalog.pg_attribute
            WHERE attrelid=to_regclass('blocks') AND attname='ordinaryrewardpolicy' AND NOT attisdropped
            AND atttypid='text'::regtype AND NOT attnotnull AND NOT atthasdef)",cancellationToken:ct)))
            throw new PoolStartupException("Ordinary rewards require add_ordinary_reward_policy.sql. Stop writers and follow docs/database.md before upgrading.",poolId);
        if(await HasMismatchAsync(con,null,poolId,policy,ct))
            throw new PoolStartupException($"Pool '{poolId}' has unresolved ordinary rewards with different or unknown payout terms. Restore the original terms and drain or reconcile before cutover. See docs/database.md.",poolId);
    }
}
