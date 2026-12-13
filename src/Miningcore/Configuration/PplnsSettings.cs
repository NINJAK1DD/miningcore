using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Miningcore.Configuration;

internal sealed record PplnsSettings(decimal Factor, decimal BlockFinderPercentage)
{
    internal static PplnsSettings Resolve(PoolPaymentProcessingConfig payment)
    {
        var token = payment.PayoutSchemeConfig;
        if(token != null && token.Type != JTokenType.Null && token is not JObject)
            throw new InvalidDataException("payoutSchemeConfig must be an object");
        var obj = token as JObject;
        decimal Read(string field, decimal fallback)
        {
            var matches = obj?.Properties().Where(p => string.Equals(p.Name, field, StringComparison.OrdinalIgnoreCase)).ToArray();
            if(matches == null || matches.Length == 0) return fallback;
            if(matches.Length != 1) throw new InvalidDataException($"payoutSchemeConfig.{field} must be specified only once (case-insensitive)");
            var value = matches[0].Value;
            if(value.Type is JTokenType.Integer or JTokenType.Float or JTokenType.String &&
                decimal.TryParse(Convert.ToString(((JValue)value).Value, CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return number;
            throw new InvalidDataException($"payoutSchemeConfig.{field} must be a decimal number");
        }
        var factor = Read("factor", 2m);
        var bonus = payment.PayoutScheme == PayoutScheme.PPLNSBF ? Read("blockFinderPercentage", 5m) : 0m;
        if(factor <= 0m) throw new InvalidDataException("payoutSchemeConfig.factor must be positive");
        if(bonus is < 0m or > 100m) throw new InvalidDataException("payoutSchemeConfig.blockFinderPercentage must be between 0 and 100");
        return new(factor, bonus);
    }
}
