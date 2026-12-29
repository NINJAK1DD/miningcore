using System.Numerics;
using System.Text;

namespace Miningcore.Extensions;

public static class ArrayExtensions
{
    public static BigInteger ToBigInteger(this Span<byte> value)
    {
        return new(value, true);
    }

    public static string ToHexString(this IEnumerable<byte> byteArray)
    {
        return ToHexString(byteArray.ToArray());
    }

    public static string ToHexString(this byte[] value, bool withPrefix = false)
    {
        return ToHexString(value, null, null, withPrefix);
    }

    public static string ToHexString(this Span<byte> value, bool withPrefix = false)
    {
        return ToHexString(value, null, null, withPrefix);
    }

    public static string ToByteArrayBase64(this string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    public static string ToHexString(this Span<byte> value, int? off, int? len, bool withPrefix = false)
    {
        // A solved block can be several MB. Encode directly into the result;
        // never size a stack buffer from the payload before it can be reserved.
        var bytes = value[(off ?? 0)..];
        if(len.HasValue)
            bytes = bytes[..len.Value];

        if(!withPrefix || bytes.IsEmpty)
            return Convert.ToHexStringLower(bytes);

        return string.Create(checked(2 + bytes.Length * 2), bytes, static (result, source) =>
        {
            result[0] = '0';
            result[1] = 'x';
            if(!Convert.TryToHexStringLower(source, result[2..], out _))
                throw new InvalidOperationException("Incorrect hex buffer size");
        });
    }


    public static byte[] ReverseByteOrder(this byte[] bytes)
    {
        using(var stream = new MemoryStream())
        {
            using(var writer = new BinaryWriter(stream))
            {
                for(var i = 0; i < 8; i++)
                {
                    var value = BitConverter.ToUInt32(bytes, i * 4).ToBigEndian();
                    writer.Write(value);
                }

                writer.Flush();
                return stream.ToArray().ReverseInPlace();
            }
        }
    }

    public static T[] ToNewReverseArray<T>(this IEnumerable<T> bytes)
    {
        var arr = bytes.ToArray();
        Array.Reverse(arr);
        return arr;
    }

    public static Span<T> ToNewReverseArray<T>(this Span<T> bytes)
    {
        var arr = bytes.ToArray();
        Array.Reverse(arr);
        return arr;
    }

    public static T[] ReverseInPlace<T>(this T[] arr)
    {
        Array.Reverse(arr);
        return arr;
    }

    public static byte[] PadFront(this byte[] bytes, byte padValue, int desiredLength)
    {
        if(bytes.Length >= desiredLength)
            return bytes;

        var result = Enumerable.Repeat(padValue, desiredLength - bytes.Length)
            .Concat(bytes)
            .ToArray();

        return result;
    }
}
