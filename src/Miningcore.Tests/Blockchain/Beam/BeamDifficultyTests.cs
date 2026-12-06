using System;
using Miningcore.Blockchain.Beam;
using Xunit;

namespace Miningcore.Tests.Blockchain.Beam;

public class BeamDifficultyTests
{
    // Independent wire words and their decoded values. The example from Beam's
    // Stratum spec is unsigned 3441671469 = 0xcd23bd2d (19119405 * 2^181).
    [Theory]
    [InlineData(0L, 1d)]
    [InlineData(0x00000001L, 1.000000059604644775390625)]
    [InlineData(0x00800000L, 1.5)]
    [InlineData(0x00ffffffL, 1.999999940395355224609375)]
    [InlineData(0x01000000L, 2d)]
    [InlineData(0x01000001L, 2.00000011920928955078125)]
    [InlineData(0x01ffffffL, 3.99999988079071044921875)]
    [InlineData(0x02000000L, 4d)]
    [InlineData(0x02000001L, 4.0000002384185791015625)]
    [InlineData(0x1fffffffL, 4294967168d)]
    [InlineData(0x20000000L, 4294967296d)]
    [InlineData(0xcd23bd2dL, 5.860080581301796e61)]
    [InlineData(0xe7ffffffL, 6.901746141102494e69)]
    [InlineData(0xe8000000L, 6.901746346790564e69)]
    public void KnownWireWords(long word, double difficulty)
    {
        Assert.Equal(difficulty, BeamUtils.UnpackedDifficulty(word));
        Assert.Equal(word, BeamUtils.PackedDifficulty(difficulty));
    }

    [Fact]
    public void TruncationDoesNotPromoteTheExponentOrBorrowIntoIt()
    {
        Assert.Equal(0x00ffffffL, BeamUtils.PackedDifficulty(Math.BitDecrement(2)));
        Assert.Equal(0x01000000L, BeamUtils.PackedDifficulty(Math.BitIncrement(2)));
        Assert.Equal(0x1fffffffL, BeamUtils.PackedDifficulty(Math.BitDecrement(4294967296d)));
        Assert.Equal(0x20000000L, BeamUtils.PackedDifficulty(Math.BitIncrement(4294967296d)));
        Assert.Equal(0x01921fb5L, BeamUtils.PackedDifficulty(Math.PI));
        Assert.Equal(0xe7ffffffL, BeamUtils.PackedDifficulty(Math.BitDecrement(6.901746346790564e69)));
    }

    [Fact]
    public void InvalidAssignmentsAndInvalidDaemonWordsAreNotSilentlySaturated()
    {
        foreach(var value in new[] { -1d, 0, double.Epsilon, Math.BitDecrement(1), Math.BitIncrement(6.901746346790564e69),
            double.MaxValue, double.NaN, double.NegativeInfinity, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => BeamUtils.PackedDifficulty(value));
        foreach(var word in new[] { -1L, 0xe8000001L, 0xffffffffL, 0x100000000L, long.MaxValue })
            Assert.Throws<ArgumentOutOfRangeException>(() => BeamUtils.UnpackedDifficulty(word));
    }
}
