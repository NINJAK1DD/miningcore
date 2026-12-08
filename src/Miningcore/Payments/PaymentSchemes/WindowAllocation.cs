using System.Numerics;

namespace Miningcore.Payments.PaymentSchemes;

// Keep work and money separate. Rounding each share (or each address at INSERT)
// can mint money, discard a tiny full window, or strand an otherwise valid block.
internal sealed class WindowAllocation(decimal window)
{
    private static readonly BigInteger Scale = BigInteger.Pow(10, 28);
    private const decimal LedgerScale = 1_000_000_000_000m;
    private readonly BigInteger capacity = Scaled(window);
    private BigInteger filled;
    private readonly Dictionary<string, BigInteger> work = new(StringComparer.Ordinal);

    // Exact decimal coefficient in units of 10^-28, independent of input scale.
    private static BigInteger Scaled(decimal value)
    {
        var bits = decimal.GetBits(value);
        var coefficient = (BigInteger)(uint)bits[0] + ((BigInteger)(uint)bits[1] << 32) + ((BigInteger)(uint)bits[2] << 64);
        return coefficient * BigInteger.Pow(10, 28 - ((bits[3] >> 16) & 0xff));
    }

    internal bool Add(string miner, double difficulty, double network)
    {
        var score = ShareRewardMath.WindowScore(difficulty, network, window);
        var weight = BigInteger.Min(Scaled(score), capacity - filled);
        if(weight > 0) work[miner] = work.GetValueOrDefault(miner) + weight;
        filled += weight;
        return filled == capacity;
    }

    internal void Allocate(decimal reward, decimal bonus, string finder, Dictionary<string, decimal> credits)
    {
        if(window <= 0 || reward < 0 || bonus is < 0 or > 100)
            throw new InvalidDataException("Invalid window allocation");
        var budget = Scaled(reward) / BigInteger.Pow(10, 16); // Whole 10^-12 ledger units only.
        var percent = Scaled(bonus);
        var hundred = 100 * Scale;
        var denominator = capacity * hundred;
        var weights = work.ToDictionary(x => x.Key, x => x.Value * (hundred - percent), StringComparer.Ordinal);
        if(percent > 0) weights[finder] = weights.GetValueOrDefault(finder) + capacity * percent;

        var parts = weights.Select(x => {
            var units = BigInteger.DivRem(budget * x.Value, denominator, out var remainder);
            return (Address: x.Key, Units: units, Remainder: remainder);
        }).ToArray();
        // Only distribute the earned part of a partial window. Largest remainder,
        // then ordinal address, makes a tied last unit independent of row order.
        var extras = (int)(parts.Aggregate(BigInteger.Zero, (sum, p) => sum + p.Remainder) / denominator);
        var booked = BigInteger.Zero;
        foreach(var part in parts.OrderByDescending(x => x.Remainder).ThenBy(x => x.Address, StringComparer.Ordinal))
        {
            var units = part.Units + (extras-- > 0 ? 1 : 0);
            if(units.IsZero) continue;
            if(units >= Scale) throw new InvalidDataException("Window credit exceeds NUMERIC(28,12)");
            credits.Add(part.Address, (decimal)units / LedgerScale);
            booked += units;
        }
        if(booked > budget || filled == capacity && booked != budget)
            throw new InvalidDataException("Window allocation does not match the distributable reward");
    }
}
