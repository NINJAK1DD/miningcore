using System.Numerics;

namespace Miningcore.Mining;

internal static class UInt256ShareTarget
{
    private static readonly BigInteger Largest = (BigInteger.One << 256) - 1;

    // A nonzero integer target exists only for difficulty <= difficultyOne.
    internal static double MaximumDifficulty(BigInteger difficultyOne)
    {
        if(difficultyOne <= 0)
            throw new ArgumentOutOfRangeException(nameof(difficultyOne));
        var maximum = Math.Min((double) difficultyOne, double.MaxValue);
        return new BigInteger(maximum) > difficultyOne ? Math.BitDecrement(maximum) : maximum;
    }

    internal static BigInteger ForDifficulty(BigInteger difficultyOne, double difficulty)
    {
        if(difficultyOne <= 0)
            throw new ArgumentOutOfRangeException(nameof(difficultyOne));
        if(!double.IsFinite(difficulty) || difficulty <= 0)
            throw new ArgumentOutOfRangeException(nameof(difficulty));

        // difficulty = significand * 2^exponent, including binary64 subnormals.
        // Divide exactly once: rounding the reciprocal first can produce target zero.
        var bits = BitConverter.DoubleToUInt64Bits(difficulty);
        var biased = (int) (bits >> 52);
        var significand = new BigInteger((bits & ((1UL << 52) - 1)) | (biased == 0 ? 0UL : 1UL << 52));
        var exponent = biased == 0 ? -1074 : biased - 1023 - 52;
        var target = exponent < 0 ? (difficultyOne << -exponent) / significand :
            difficultyOne / (significand << exponent);
        if(target.IsZero)
            throw new ArgumentOutOfRangeException(nameof(difficulty), "Difficulty requires a zero share target");
        // All possible 256-bit hashes already meet a larger target. Never wrap it.
        return BigInteger.Min(target, Largest);
    }

    internal static string Hex(BigInteger difficultyOne, double difficulty) =>
        Convert.ToHexStringLower(ForDifficulty(difficultyOne, difficulty).ToByteArray(isUnsigned: true, isBigEndian: true))
            .PadLeft(64, '0');
}
