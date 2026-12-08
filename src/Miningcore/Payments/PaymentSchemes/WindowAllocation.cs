using System.Numerics;

namespace Miningcore.Payments.PaymentSchemes;

// Keep work and money separate. Rounding each share (or each address at INSERT)
// can mint money, discard a tiny full window, or strand an otherwise valid block.
internal sealed class WindowAllocation(decimal window)
{
    internal static readonly BigInteger Scale = BigInteger.Pow(10, 28);
    private static readonly BigInteger Subunits = BigInteger.Pow(10, 16);
    private const decimal LedgerScale = 1_000_000_000_000m;
    private BigInteger denominator = Scale;
    private BigInteger capacity = Scaled(window);
    private BigInteger filled;
    private readonly Dictionary<string, (BigInteger Units, BigInteger Den)> work = new(StringComparer.Ordinal);
    private (double Difficulty, double Network, BigInteger Weight) last;

    // Exact decimal coefficient in units of 10^-28, independent of input scale.
    internal static BigInteger Scaled(decimal value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        var bits = decimal.GetBits(value);
        var coefficient = (BigInteger)(uint)bits[0] + ((BigInteger)(uint)bits[1] << 32) + ((BigInteger)(uint)bits[2] << 64);
        return coefficient * BigInteger.Pow(10, 28 - ((bits[3] >> 16) & 0xff));
    }

    internal bool Add(string miner, double difficulty, double network)
    {
        ShareRewardMath.Validate(difficulty, network);
        // Binary64 inputs are integers times powers of two. Divide those
        // integers, never their floating-point approximations (including 1/3).
        if(last.Difficulty != difficulty || last.Network != network)
        {
            var d = Math.ILogB(difficulty);
            var n = Math.ILogB(network);
            var num = (BigInteger)Math.ScaleB(difficulty, 52 - d) << Math.Max(0, d - n);
            var den = (BigInteger)Math.ScaleB(network, 52 - n) << Math.Max(0, n - d);
            var gcd = BigInteger.GreatestCommonDivisor(num, den);
            num /= gcd;
            den /= gcd;
            // Expand the common unit only when a new denominator requires it.
            // Existing miners are rescaled lazily, not revisited for every share.
            var multiplier = den / BigInteger.GreatestCommonDivisor(denominator, den);
            denominator *= multiplier;
            capacity *= multiplier;
            filled *= multiplier;
            last = (difficulty, network, num * (denominator / den));
        }
        var weight = BigInteger.Min(last.Weight, capacity - filled);
        var previous = work.TryGetValue(miner, out var saved)
            ? saved.Den == denominator ? saved.Units : saved.Units * (denominator / saved.Den)
            : BigInteger.Zero;
        work[miner] = (previous + weight, denominator);
        filled += weight;
        return filled == capacity;
    }

    internal void Allocate(decimal reward, decimal bonus, string finder, Dictionary<string, decimal> credits)
    {
        if(window <= 0 || reward < 0 || bonus is < 0 or > 100)
            throw new InvalidDataException("Invalid window allocation");
        var percent = Scaled(bonus);
        var hundred = 100 * Scale;
        var weights = work.ToDictionary(x => x.Key, x => x.Value.Units * (denominator / x.Value.Den) * (hundred - percent), StringComparer.Ordinal);
        if(percent > 0) weights[finder] = weights.GetValueOrDefault(finder) + capacity * percent;
        Apportion(reward, weights, capacity * hundred, filled == capacity, credits);
    }

    internal static decimal Fee(decimal gross, decimal percentage) =>
        FromUnits(Scaled(gross) * Scaled(percentage) / (Subunits * 100 * Scale));

    private static decimal FromUnits(BigInteger units)
    {
        if(units.Sign < 0 || units >= Scale) throw new InvalidDataException("Credit exceeds NUMERIC(28,12)");
        return (decimal)units / LedgerScale;
    }

    internal static void Apportion(decimal reward, Dictionary<string, BigInteger> weights, BigInteger denominator,
        bool full, Dictionary<string, decimal> credits)
    {
        var budget = Scaled(reward) / Subunits;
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
            credits.Add(part.Address, FromUnits(units));
            booked += units;
        }
        if(booked > budget || full && booked != budget)
            throw new InvalidDataException("Window allocation does not match the distributable reward");
    }
}
