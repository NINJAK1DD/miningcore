using System.Numerics;

namespace Miningcore.Payments.PaymentSchemes;

// Each input is an exact ratio of binary64 values. Keep like denominators
// together during the scan; a new retarget never rescales other miners' work.
internal sealed class WorkGroups
{
    internal readonly record struct Ratio(BigInteger N, BigInteger D) : IComparable<Ratio>
    {
        internal static Ratio Reduced(BigInteger n, BigInteger d)
        {
            var gcd = BigInteger.GreatestCommonDivisor(n, d);
            return new(n / gcd, d / gcd);
        }

        internal static Ratio FromShare(double difficulty, double network)
        {
            ShareRewardMath.Validate(difficulty, network);
            var d = Math.ILogB(difficulty);
            var n = Math.ILogB(network);
            return Reduced((BigInteger)Math.ScaleB(difficulty, 52-d) << Math.Max(0,d-n),
                (BigInteger)Math.ScaleB(network, 52-n) << Math.Max(0,n-d));
        }

        public int CompareTo(Ratio other) => (N * other.D).CompareTo(other.N * D);
        public static Ratio operator +(Ratio a, Ratio b)
        {
            var gcd = BigInteger.GreatestCommonDivisor(a.D, b.D);
            var left = b.D / gcd;
            var sum = a.N * left + b.N * (a.D / gcd);
            var cancel = BigInteger.GreatestCommonDivisor(sum, gcd);
            return new(sum / cancel, (a.D / cancel) * left);
        }
        public static Ratio operator -(Ratio a, Ratio b) => a + new Ratio(-b.N,b.D);
        public static Ratio operator *(Ratio a, Ratio b) => Reduced(a.N * b.N, a.D * b.D);
        public static Ratio operator /(Ratio a, Ratio b) => a * new Ratio(b.D,b.N);
    }

    private readonly Dictionary<BigInteger,BigInteger> sums = new();
    internal BigInteger Lower { get; private set; }
    internal BigInteger Upper { get; private set; }
    internal void Add(Ratio value, BigInteger floor, int error)
    {
        Lower += floor;
        Upper += floor + error;
        sums[value.D] = sums.GetValueOrDefault(value.D) + value.N;
    }
    internal Ratio Exact()
    {
        var terms = sums.Select(x => Ratio.Reduced(x.Value,x.Key)).ToArray();
        // Balanced reduction avoids repeatedly dividing a growing accumulator
        // by each of thousands of unrelated per-block difficulty mantissas.
        Ratio Sum(int start,int count)
        {
            if(count == 1) return terms[start];
            if(count == 0) return new(0,1);
            var half = count / 2;
            return Sum(start,half) + Sum(start+half,count-half);
        }
        return Sum(0,terms.Length);
    }
}
