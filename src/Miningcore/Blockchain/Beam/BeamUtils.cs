using System;

namespace Miningcore.Blockchain.Beam;

public static class BeamUtils
{
    // Stock explorers emit Unix seconds as a JSON decimal, including whole
    // seconds with a .0 suffix. Preserve fractions and the old unsigned range.
    internal static decimal ExplorerTimestamp(decimal seconds) => seconds is >= 0 and <= ulong.MaxValue
        ? seconds : throw new System.Text.Json.JsonException("Beam explorer timestamp outside supported range");

    // https://github.com/BeamMW/beam/blob/90a8be3ba2bed3e3adac748867658e9381b3f462/core/difficulty.cpp
    // Beam core/difficulty.{h,cpp}: unsigned order, implicit leading one and 24
    // fraction bits. For 256-bit chainwork s_MaxOrder is 231; s_Inf is the last
    // valid word, and Difficulty::ToFloat reads it as 2^232.
    private const int FractionBits = 24;
    private const uint LeadingBit = 1u << FractionBits;
    private const uint LastPacked = 232u << FractionBits;
    internal static readonly double MaximumDifficulty = Math.ScaleB(1d, 232);

    internal static bool IsInRange(double difficulty) => difficulty >= 1 && difficulty <= MaximumDifficulty;

    public static double UnpackedDifficulty(long packedDifficulty)
    {
        if(packedDifficulty < 0 || packedDifficulty > LastPacked)
            throw new ArgumentOutOfRangeException(nameof(packedDifficulty), "Invalid Beam packed difficulty");
        var word = (uint) packedDifficulty;
        var significand = LeadingBit | (word & (LeadingBit - 1));
        return Math.ScaleB(significand, (int) (word >> FractionBits) - FractionBits);
    }

    public static long PackedDifficulty(double unpackedDifficulty)
    {
        if(!IsInRange(unpackedDifficulty))
            throw new ArgumentOutOfRangeException(nameof(unpackedDifficulty), "Difficulty is outside the Beam packed range");
        var order = Math.ILogB(unpackedDifficulty);
        // Scaling by a power of two is exact. Truncate only the residual bits.
        var significand = (uint) Math.ScaleB(unpackedDifficulty, FractionBits - order);
        return ((uint) order << FractionBits) | (significand - LeadingBit);
    }

    // Floors (including a miner's requested minimum) must not round downward.
    internal static double CeilingDifficulty(double value)
    {
        var word = PackedDifficulty(value);
        var lower = UnpackedDifficulty(word);
        return lower == value ? lower : UnpackedDifficulty(word + 1);
    }
}
