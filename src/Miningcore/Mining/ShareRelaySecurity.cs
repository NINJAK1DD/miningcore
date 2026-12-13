using Miningcore.Configuration;

namespace Miningcore.Mining;

internal static class ShareRelaySecurity
{
    private static bool IsPlaceholder(string key) =>
        key?.StartsWith("CHANGE_ME", StringComparison.OrdinalIgnoreCase) == true ||
        key?.StartsWith("REPLACE_", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool HasKey(string key)
    {
        var value = key?.Trim();
        return value is { Length: >= 32 } && !IsPlaceholder(value);
    }

    internal static void Validate(ClusterConfig config, Action<string> warn = null)
    {
        // The installed policy also covers database-free edges that do not
        // execute payments. Check it after template assignment, before admission.
        var custodial = config?.Pools?.Any(pool => pool.Enabled &&
            (pool.OrdinaryRewardPolicy != null || Payments.OrdinaryRewardPolicy.IsCustodialCoin(pool))) == true;
        if(!custodial && config?.Pools?.Any(pool => pool.Enabled &&
            pool.PaymentProcessing?.PayoutScheme == PayoutScheme.PPS) != true)
        {
            if(warn != null && (IsPlaceholder(config?.ShareRelay?.SharedEncryptionKey?.Trim()) ||
                config?.ShareRelays?.Any(endpoint => IsPlaceholder(endpoint?.SharedEncryptionKey?.Trim())) == true))
                warn("Share relay sharedEncryptionKey looks like an example placeholder; replace it on both ends with a randomly generated secret");
            return;
        }
        var kind = custodial ? "protected Bitcoin-family (including mining-only and PPS)" : "PPS";
        if(config.ShareRelay is { } sender && (sender.Connect || !HasKey(sender.SharedEncryptionKey)))
            throw new PoolStartupException($"{kind} relay senders require bind mode and a sharedEncryptionKey of at least 32 characters; use a randomly generated secret, not an example placeholder");
        if(config.ShareRelays?.Any(endpoint => endpoint == null || !HasKey(endpoint.SharedEncryptionKey)) == true)
            throw new PoolStartupException($"Every {kind} receiver endpoint requires a sharedEncryptionKey of at least 32 characters; use a randomly generated secret, not an example placeholder");
        if(custodial && config.ShareRelays?.GroupBy(x => x.Url, StringComparer.Ordinal).Any(g => g.Count() > 1) == true)
            throw new PoolStartupException("Custodial relay endpoints must have distinct URLs and a single authenticated publisher each");
    }
}
