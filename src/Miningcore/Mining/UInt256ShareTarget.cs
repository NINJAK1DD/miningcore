using System.Numerics;
using Miningcore.Configuration;

namespace Miningcore.Mining;

internal static class UInt256ShareTarget
{
    private static readonly BigInteger Largest = (BigInteger.One << 256) - 1;

    // A nonzero integer target exists only for difficulty <= difficultyOne * multiplier.
    internal static double MaximumDifficulty(BigInteger difficultyOne, double multiplier = 1)
    {
        var (unit, exponent) = ScaledUnit(difficultyOne, multiplier);
        var maximum = Math.Min(Math.ScaleB((double) unit, exponent), double.MaxValue);
        return Quotient(unit, exponent, maximum).IsZero ? Math.BitDecrement(maximum) : maximum;
    }

    internal static void ValidatePorts(PoolConfig config, double maximum)
    {
        if(config.Ports == null)
            return;
        bool Valid(double value) => double.IsFinite(value) && value > 0 && value <= maximum;
        foreach(var (port, endpoint) in config.Ports)
        {
            if(!Valid(endpoint.Difficulty))
                throw new TrustedPoolStartupException($"Port {port}: difficulty is outside the nonzero share target range", config.Id);
            if(endpoint.VarDiff is { } vd && (!Valid(vd.MinDiff) ||
                vd.MaxDiff is double max && (!Valid(max) || max < vd.MinDiff)))
                throw new TrustedPoolStartupException($"Port {port}: VarDiff bounds are outside the nonzero share target range or inverted", config.Id);
        }
    }

    private static (BigInteger Unit, int Exponent) ScaledUnit(BigInteger difficultyOne, double multiplier)
    {
        if(difficultyOne <= 0)
            throw new ArgumentOutOfRangeException(nameof(difficultyOne));
        if(multiplier == 1)
            return (difficultyOne, 0);
        if(!double.IsFinite(multiplier) || multiplier <= 0)
            throw new ArgumentOutOfRangeException(nameof(multiplier));
        var (significand, exponent) = Parts(multiplier);
        return (difficultyOne * significand, exponent);
    }

    private static (ulong Significand, int Exponent) Parts(double value)
    {
        var bits = BitConverter.DoubleToUInt64Bits(value);
        var biased = (int) (bits >> 52);
        return ((bits & ((1UL << 52) - 1)) | (biased == 0 ? 0UL : 1UL << 52), biased == 0 ? -1074 : biased - 1023 - 52);
    }

    private static BigInteger Quotient(BigInteger unit, int unitExponent, double difficulty)
    {
        var (significand, exponent) = Parts(difficulty);
        var shift = unitExponent - exponent;
        return shift >= 0 ? (unit << shift) / significand : unit / ((BigInteger) significand << -shift);
    }

    internal static BigInteger ForDifficulty(BigInteger difficultyOne, double difficulty, double multiplier = 1)
    {
        if(!double.IsFinite(difficulty) || difficulty <= 0)
            throw new ArgumentOutOfRangeException(nameof(difficulty));
        // Divide exactly once, even with a fractional ProgPoW share multiplier.
        var (unit, exponent) = ScaledUnit(difficultyOne, multiplier);
        var target = Quotient(unit, exponent, difficulty);
        if(target.IsZero)
            throw new ArgumentOutOfRangeException(nameof(difficulty), "Difficulty requires a zero share target");
        // All possible 256-bit hashes already meet a larger target. Never wrap it.
        return BigInteger.Min(target, Largest);
    }

    internal static string Hex(BigInteger difficultyOne, double difficulty, double multiplier = 1) =>
        Convert.ToHexStringLower(ForDifficulty(difficultyOne, difficulty, multiplier).ToByteArray(isUnsigned: true, isBigEndian: true))
            .PadLeft(64, '0');
}
