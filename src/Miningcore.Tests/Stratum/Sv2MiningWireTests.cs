using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using Miningcore.Stratum.V2;
using Xunit;

namespace Miningcore.Tests.Stratum;

public class Sv2MiningWireTests
{
    private static byte[] Setup(byte protocol, ushort min, ushort max, uint flags) =>
        Sv2MiningWire.Frame(0, 0, w =>
        {
            w.Write(protocol);
            w.Write(min);
            w.Write(max);
            w.Write(flags);
            w.Write((byte) 0);
            w.Write((ushort) 3333);
            foreach(var value in new[] { "vendor", "hardware", "1", "" })
                Sv2MiningWire.WriteBytes(w, Encoding.UTF8.GetBytes(value));
        }).Payload.ToArray();

    [Theory]
    [InlineData(0, 1, 3, 0)]
    [InlineData(0, 2, 2, 1)]
    public void NegotiatesVersionTwoAndFixedVersion(byte protocol, ushort min, ushort max, uint flags)
    {
        var reply = Sv2MiningWire.Negotiate(new(0, 0, Setup(protocol, min, max, flags)));
        Assert.Equal(0, reply.Extension);
        Assert.Equal(1, reply.Message);
        Assert.Equal(new byte[] { 2, 0, 1, 0, 0, 0 }, reply.Payload.ToArray());
    }

    [Theory]
    [InlineData(1, 2, 2, 1, 0, "unsupported-protocol")]
    [InlineData(0, 3, 4, 1, 0, "protocol-version-mismatch")]
    [InlineData(0, 2, 1, 1, 0, "protocol-version-mismatch")]
    [InlineData(0, 2, 2, 7, 6, "unsupported-feature-flags")]
    public void RejectsUnsupportedNegotiation(byte protocol, ushort min, ushort max, uint flags,
        uint rejectedFlags, string code)
    {
        var reply = Sv2MiningWire.Negotiate(new(0, 0, Setup(protocol, min, max, flags)));
        Assert.Equal(2, reply.Message);
        Assert.Equal(rejectedFlags, BinaryPrimitives.ReadUInt32LittleEndian(reply.Payload.Span));
        Assert.Equal(code.Length, reply.Payload.Span[4]);
        Assert.Equal(code, Encoding.ASCII.GetString(reply.Payload.Span[5..]));
    }

    [Fact]
    public void SetupRequiresExactlyOneCompleteUtf8Payload()
    {
        var bytes = Setup(0, 2, 2, 1);
        for(var length = 0; length < bytes.Length; length++)
            Assert.Throws<EndOfStreamException>(() => Sv2MiningWire.Negotiate(new(0, 0, bytes.AsMemory(0, length))));
        Assert.Throws<InvalidDataException>(() => Sv2MiningWire.Negotiate(new(0, 0, bytes.Append((byte) 0).ToArray())));
        bytes[13] = 0xff; // first byte of vendor
        Assert.Throws<InvalidDataException>(() => Sv2MiningWire.Negotiate(new(0, 0, bytes)));
    }
}
