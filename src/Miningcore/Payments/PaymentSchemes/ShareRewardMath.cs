using System.Globalization;
using Miningcore.Persistence.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;

namespace Miningcore.Payments.PaymentSchemes;

internal static class ShareRewardMath
{
    internal static void ValidateShare(Share share, double adjustedDifficulty, ulong settlementHeight, ILogger logger)
    {
        if(double.IsFinite(share.Difficulty) && share.Difficulty > 0 &&
            double.IsFinite(adjustedDifficulty) && adjustedDifficulty > 0 &&
            double.IsFinite(share.NetworkDifficulty) && share.NetworkDifficulty > 0)
            return;

        // Share identifiers are operator-owned financial diagnostics, not RPC
        // error text. JSON escapes controls; never attach arbitrary exceptions,
        // IP addresses, agents or passwords to the log event.
        var identity = new JObject
        {
            ["poolId"] = share.PoolId,
            ["miner"] = share.Miner,
            ["created"] = share.Created.ToString("O", CultureInfo.InvariantCulture),
            ["shareBlockHeight"] = share.BlockHeight,
            ["settlementBlockHeight"] = settlementHeight,
            ["storedDifficulty"] = share.Difficulty,
            ["adjustedDifficulty"] = adjustedDifficulty,
            ["networkDifficulty"] = share.NetworkDifficulty,
        }.ToString(Formatting.None);
        logger.Error("Invalid settlement share " + identity);
        throw new InvalidDataException("Settlement requires finite positive stored, adjusted and network difficulty; share=" + identity);
    }

    internal static void Validate(double difficulty, double network)
    {
        if(!double.IsFinite(difficulty) || difficulty <= 0 || !double.IsFinite(network) || network <= 0)
            throw new InvalidDataException("Settlement requires finite positive share and network difficulty");
    }
}
