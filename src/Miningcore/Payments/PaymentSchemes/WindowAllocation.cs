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
        group.Add(last.Weight,last.Lower,last.Error);
        total.Add(last.Weight,last.Lower,last.Error);
        return false;
    }

    internal void Allocate(decimal reward, decimal bonus, string finder, Dictionary<string,decimal> credits)
    {
        if(window is <= 0 || reward < 0 || bonus is < 0 or > 100)
            throw new InvalidDataException("Invalid window allocation");
        if(total.Upper.IsZero && !window.HasValue) return;
        var budget = Scaled(reward) / Subunits;
        var hundred = 100 * Scale;
        var finderNumerator = budget * Scaled(bonus);
        var minerNumerator = budget * hundred - finderNumerator;
        var earned = new Lazy<Ratio>(total.Exact);
        var limit = new Lazy<Ratio>(() => window.HasValue ? Ratio.Reduced(capacity,Precision) : earned.Value);
        var limitLow = window.HasValue ? capacity : total.Lower;
        var limitHigh = window.HasValue ? capacity : total.Upper;
        var unit = BigInteger.One << 96; // subunits of one ledger unit, for comparisons only

        // Compute outward bounds before dividing. Pay from the exact rational
        // only if the bounds cannot prove the same floor or winning remainder.
        Part Measure(string address, BigInteger low, BigInteger high, bool getsFinder, Func<Ratio> exactWork)
        {
            var fee = getsFinder ? finderNumerator : BigInteger.Zero;
            var exact = new Lazy<Ratio>(() => (exactWork() / limit.Value * new Ratio(minerNumerator,1)
                + new Ratio(fee,1)) / new Ratio(hundred,1));
            var lo = ((low * minerNumerator + fee * limitHigh) * unit) / (hundred * limitHigh);
            var hi = limitLow.IsZero ? budget * unit :
                ((high * minerNumerator + fee * limitLow) * unit + hundred * limitLow-1) / (hundred * limitLow);
            var floor = lo / unit;
            if(floor != hi / unit) floor = exact.Value.N / exact.Value.D;
            return new Part(address,floor,BigInteger.Max(0,lo-floor*unit),BigInteger.Min(unit,hi-floor*unit),
                new Lazy<Ratio>(()=>exact.Value-new Ratio(floor,1)));
        }

        if(closer != null) work.TryAdd(closer,new WorkGroups());
        if(finderNumerator > 0) work.TryAdd(finder,new WorkGroups());
        var parts = work.Select(pair => {
            var group = pair.Value;
            if(pair.Key != closer)
                return Measure(pair.Key,group.Lower,group.Upper,pair.Key==finder,group.Exact);
            // The closer receives the entire residual after all OTHER miners.
            return Measure(pair.Key,BigInteger.Max(0,capacity-(total.Upper-group.Upper)),
                capacity-(total.Lower-group.Lower),pair.Key==finder,()=>group.Exact()+(limit.Value-earned.Value));
        }).OrderByDescending(p=>p.Low).ToArray();
        var target = closer != null || !window.HasValue ? budget :
            Measure(null,total.Lower,total.Upper,true,()=>earned.Value).Floor;
        var extras = checked((int)(target - parts.Aggregate(BigInteger.Zero,(sum,p)=>sum+p.Floor)));
        if(target > budget || extras < 0 || extras > parts.Length)
            throw new InvalidDataException("Invalid earned reward for allocation");

        void Credit(Part p,bool extra)
        {
            var units = p.Floor + (extra ? 1 : 0);
            if(!units.IsZero) credits.Add(p.Address,FromUnits(units));
        }
        if(extras == 0 || extras == parts.Length)
        {
            foreach(var p in parts) Credit(p,extras!=0);
            return;
        }
        // The true kth largest remainder lies between the kth lower and
        // kth upper bound. Only overlapping intervals can change the split.
        var lowerCut = parts[extras-1].Low;
        var upperCut = parts.Select(p=>p.High).OrderDescending().ElementAt(extras-1);
        var tied = new List<Part>();
        foreach(var p in parts)
        {
            if(p.Low > upperCut) { Credit(p,true); extras--; }
            else if(p.High < lowerCut) Credit(p,false);
            else tied.Add(p);
        }
        if(extras == 0 || extras == tied.Count)
        {
            foreach(var p in tied) Credit(p,extras!=0);
        }
        else
        {
            foreach(var p in tied.OrderByDescending(p=>p.Remainder.Value).ThenBy(p=>p.Address,StringComparer.Ordinal))
                Credit(p,extras-- > 0);
        }
    }

    private sealed record Part(string Address,BigInteger Floor,BigInteger Low,BigInteger High,Lazy<Ratio> Remainder);

    internal static decimal Fee(decimal gross, decimal percentage) =>
        FromUnits(Scaled(gross) * Scaled(percentage) / (Subunits * 100 * Scale));

    private static decimal FromUnits(BigInteger units)
    {
        if(units.Sign < 0 || units >= Scale) throw new InvalidDataException("Credit exceeds NUMERIC(28,12)");
        return (decimal)units / 1_000_000_000_000m;
    }
}
