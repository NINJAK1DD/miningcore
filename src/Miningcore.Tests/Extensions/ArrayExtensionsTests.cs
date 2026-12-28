using System;
using Miningcore.Extensions;
using Xunit;

namespace Miningcore.Tests.Extensions;

public class ArrayExtensionsTests
{
    [Fact]
    public void HexEncodingPreservesLowercasePrefixAndSlice()
    {
        byte[] bytes = [0, 0x0a, 0xbc, 0xff];
        Assert.Equal("000abcff", bytes.ToHexString());
        Assert.Equal("0x000abcff", bytes.ToHexString(true));
        Assert.Equal("0x0abc", bytes.AsSpan().ToHexString(1, 2, true));
        Assert.Equal("bcff", bytes.AsSpan().ToHexString(2, null));
        Assert.Equal(string.Empty, Array.Empty<byte>().ToHexString(true));
    }

    [Fact]
    public void HexEncodingRoundTripsFullSizeBlockWithAndWithoutPrefix()
    {
        var block = new byte[4_000_000];
        for(var i = 0; i < block.Length; i++)
            block[i] = (byte) (i & 0xff);

        var hex = block.ToHexString();
        Assert.Equal(2 * block.Length, hex.Length);
        Assert.True(block.AsSpan().SequenceEqual(Convert.FromHexString(hex)));

        var prefixed = block.AsSpan().ToHexString(true);
        Assert.StartsWith("0x", prefixed);
        Assert.True(hex.AsSpan().SequenceEqual(prefixed.AsSpan(2)));
    }
}
