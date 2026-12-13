using System;
using System.Numerics;
using Miningcore.Blockchain.Equihash;
using Miningcore.Blockchain.Progpow;
using Miningcore.Configuration;
using Miningcore.Mining;
using Xunit;

namespace Miningcore.Tests.Blockchain;

public class WireTargetTests
{
    [Theory]
    [InlineData(100000, "000000000000a7c504816f0068db8bac710cb295e9e1b089a027525460aa64c2",
        "000000000000a71de69ad42c3c9eecbfb15b573eab367a0f9096bb98c7e28240")]
    [InlineData(800000, "00000000000014f8a0902de00d1b71758e219652bd3c36113404ea4a8c154c98",
        "00000000000014e3bcd35a858793dd97f62b6ae7d566cf41f212d77318fc5048")]
    public void ProgpowHighDifficultiesUseFamilyTarget(double difficulty, string firo, string rvn)
    {
        Assert.Equal(firo, ProgpowUtils.FiroEncodeTarget(difficulty));
        Assert.Equal(rvn, ProgpowUtils.RavencoinEncodeTarget(difficulty));
    }

    [Fact]
    public void EquihashFractionalDifficultiesPreserveTheFullQuotient()
    {
        var chain = new EquihashCoinTemplate.EquihashNetworkParams { Diff1 = "ff" };
        foreach(var d in new[] { 0.001, Math.BitDecrement(1d / 255), 1d / 255, Math.BitIncrement(1d / 255) })
            AssertTarget(255, d, EquihashUtils.EncodeTarget(d, chain));
        Assert.Equal(new string('f', 64), EquihashUtils.EncodeTarget(double.Epsilon, chain));
    }

    [Fact]
    public void NonzeroTargetBoundaryIsEnforced()
    {
        var difficultyOne = (BigInteger.One << 220) - 1;
        var maximum = UInt256ShareTarget.MaximumDifficulty(difficultyOne);
        Assert.Equal(BigInteger.One, UInt256ShareTarget.ForDifficulty(difficultyOne, maximum));
        foreach(var invalid in new[] { 0, -1, double.NaN, double.PositiveInfinity, Math.BitIncrement(maximum) })
            Assert.Throws<ArgumentOutOfRangeException>(() => UInt256ShareTarget.ForDifficulty(difficultyOne, invalid));
    }

    // Independent wire oracle: prove the defining inequalities of floor division
    // rather than computing the expected string using the encoder under test.
    internal static void AssertTarget(BigInteger unit, double difficulty, string wire)
    {
        Assert.Equal(64, wire.Length);
        var target = new BigInteger(Convert.FromHexString(wire), isUnsigned: true, isBigEndian: true);
        var shift = 52 - Math.ILogB(difficulty);
        var numerator = new BigInteger(Math.ScaleB(difficulty, shift));
        var scaledUnit = (unit << Math.Max(0, shift));
        numerator <<= Math.Max(0, -shift);
        Assert.True(target > 0 && target * numerator <= scaledUnit);
        Assert.True((target + 1) * numerator > scaledUnit || target == (BigInteger.One << 256) - 1);
    }
}
