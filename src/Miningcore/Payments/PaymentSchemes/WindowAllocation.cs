using System.Numerics;
using Ratio = Miningcore.Payments.PaymentSchemes.WorkGroups.Ratio;

namespace Miningcore.Payments.PaymentSchemes;

// Null window is PROP (all work is eligible). For a finite window the cheap
// outward interval decides almost every cutoff; only ambiguous boundaries
// require an exact sum. No approximation enters the monetary split.
internal sealed class WindowAllocation(decimal? window = null)
{
    internal static readonly BigInteger Scale = BigInteger.Pow(10,28);
    private static readonly BigInteger Subunits = BigInteger.Pow(10,16);
    private static readonly BigInteger Precision = Scale << 192;
    private readonly BigInteger capacity = window.HasValue ? Scaled(window.Value) << 192 : 0;
    private readonly WorkGroups total = new();
    private readonly Dictionary<string,WorkGroups> work = new(StringComparer.Ordinal);
    private BigInteger lower, error;
    private string closer;
    private (double Difficulty,double Network,Ratio Weight,BigInteger Lower,int Error) last;

    internal static BigInteger Scaled(decimal value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        var bits = decimal.GetBits(value);
        var coefficient = (BigInteger)(uint)bits[0] + ((BigInteger)(uint)bits[1] << 32) + ((BigInteger)(uint)bits[2] << 64);
        return coefficient * BigInteger.Pow(10, 28 - ((bits[3] >> 16) & 0xff));
    }

    internal bool Add(string miner, double difficulty, double network)
    {
        if(closer != null) throw new InvalidOperationException("Window already closed");
        if(last.Weight.D.IsZero || last.Difficulty != difficulty || last.Network != network)
        {
            var weight = Ratio.FromShare(difficulty,network);
            var floor = BigInteger.DivRem(weight.N * Precision, weight.D, out var rem);
            last = (difficulty,network,weight,floor,rem.IsZero ? 0 : 1);
        }
        if(window.HasValue)
        {
            lower += last.Lower;
            error += last.Error;
            if(lower >= capacity || (lower + error > capacity &&
                (total.Exact() + last.Weight).CompareTo(new(capacity,Precision)) >= 0))
            {
                // Add only the exact residual to this miner at allocation.
                closer = miner;
                return true;
            }
        }
        if(!work.TryGetValue(miner,out var group)) work[miner] = group = new();
        group.Add(last.Weight);
        total.Add(last.Weight);
        return false;
    }

    internal void Allocate(decimal reward, decimal bonus, string finder, Dictionary<string,decimal> credits)
    {
        if(window is <= 0 || reward < 0 || bonus is < 0 or > 100)
            throw new InvalidDataException("Invalid window allocation");
        var earned = total.Exact();
        var limit = window.HasValue ? Ratio.Reduced(capacity,Precision) : earned;
        if(limit.N.IsZero) return; // PROP, no shares.
        var budget = Scaled(reward) / Subunits;
        var finderUnits = Ratio.Reduced(budget * Scaled(bonus),100 * Scale);
        var minerRate = (new Ratio(budget,1) - finderUnits) / limit;
        var amounts = work.ToDictionary(x => x.Key,x => x.Value.Exact() * minerRate,StringComparer.Ordinal);
        void AddAmount(string address,Ratio amount) => amounts[address] =
            amounts.TryGetValue(address,out var previous) ? previous + amount : amount;
        if(closer != null) AddAmount(closer,(limit-earned) * minerRate);
        if(finderUnits.N > 0) AddAmount(finder,finderUnits);

        var bookable = closer != null || !window.HasValue ? new Ratio(budget,1) : earned * minerRate + finderUnits;
        var target = bookable.N / bookable.D;
        var floors = BigInteger.Zero;
        var parts = amounts.Select(x => {
            var units = BigInteger.DivRem(x.Value.N,x.Value.D,out var remainder);
            floors += units;
            // An exact comparison is needed only within the same sort bucket.
            return (Address:x.Key,Units:units,Bucket:(ulong)((remainder << 64)/x.Value.D),Remainder:new Ratio(remainder,x.Value.D));
        }).ToArray();
        var extras = checked((int)(target - floors));
        if(target > budget || extras < 0 || extras > parts.Length)
            throw new InvalidDataException("Invalid earned reward for allocation");
        foreach(var part in parts.OrderByDescending(x=>x.Bucket).ThenByDescending(x=>x.Remainder).ThenBy(x=>x.Address,StringComparer.Ordinal))
        {
            var units = part.Units + (extras-- > 0 ? 1 : 0);
            if(!units.IsZero) credits.Add(part.Address,FromUnits(units));
        }
    }

    internal static decimal Fee(decimal gross, decimal percentage) =>
        FromUnits(Scaled(gross) * Scaled(percentage) / (Subunits * 100 * Scale));

    private static decimal FromUnits(BigInteger units)
    {
        if(units.Sign < 0 || units >= Scale) throw new InvalidDataException("Credit exceeds NUMERIC(28,12)");
        return (decimal)units / 1_000_000_000_000m;
    }
}
