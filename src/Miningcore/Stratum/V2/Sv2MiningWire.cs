using System.Text;

namespace Miningcore.Stratum.V2;

// SV2 integers (including U256) use little-endian wire order. Strings have a
// single byte length prefix, unlike BinaryReader's variable-length strings.
internal static class Sv2MiningWire
{
    internal const ushort Channel = 0x8000;
    private static readonly UTF8Encoding utf8 = new(false, true);

    internal static BinaryReader Read(Sv2Connection.Frame frame, int maximum)
    {
        if(frame.Payload.Length > maximum)
            throw new InvalidDataException("SV2 payload too large");
        return new BinaryReader(new MemoryStream(frame.Payload.ToArray(), writable: false));
    }

    internal static byte[] Bytes(BinaryReader reader, int count)
    {
        var data = reader.ReadBytes(count);
        if(data.Length != count)
            throw new EndOfStreamException();
        return data;
    }

    internal static string String(BinaryReader reader)
    {
        try { return utf8.GetString(Bytes(reader, reader.ReadByte())); }
        catch(DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8", ex); }
    }

    internal static void End(BinaryReader reader)
    {
        if(reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Trailing SV2 payload");
    }

    internal static Sv2Connection.Frame Frame(ushort extension, byte message, Action<BinaryWriter> payload)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        payload(writer);
        return new(extension, message, buffer.ToArray());
    }

    internal static void WriteBytes(BinaryWriter writer, byte[] data)
    {
        writer.Write(checked((byte) data.Length));
        writer.Write(data);
    }

    internal static void Error(BinaryWriter writer, string code) => WriteBytes(writer, utf8.GetBytes(code));

    internal static Sv2Connection.Frame Negotiate(Sv2Connection.Frame setup)
    {
        using var reader = Read(setup, 1291);
        var protocol = reader.ReadByte();
        var min = reader.ReadUInt16();
        var max = reader.ReadUInt16();
        var flags = reader.ReadUInt32();
        String(reader); // advertised endpoint is never used for routing
        reader.ReadUInt16();
        for(var i = 0; i < 4; i++)
            String(reader); // device telemetry is untrusted
        End(reader);

        var unsupported = flags & ~1u;
        var error = protocol != 0 ? "unsupported-protocol" :
            min > 2 || max < 2 ? "protocol-version-mismatch" :
            unsupported != 0 ? "unsupported-feature-flags" : null;
        if(error != null)
            return Frame(0, 2, w =>
            {
                w.Write(error == "unsupported-feature-flags" ? unsupported : 0u);
                Error(w, error);
            });
        return Frame(0, 1, w =>
        {
            w.Write((ushort) 2);
            w.Write(1u); // REQUIRES_FIXED_VERSION
        });
    }
}
