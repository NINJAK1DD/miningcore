using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Miningcore.Contracts;

namespace Miningcore.Native;

public static unsafe class ZanonoteBindings
{
    [DllImport("libzanonote", EntryPoint = "convert_blob_export", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool convert_blob(byte* input, int inputSize, byte* output, ref int outputSize);

    [DllImport("libzanonote", EntryPoint = "convert_block_export", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool convert_block(byte* input, int inputSize, byte* output, ref int outputSize, ulong nonce);

    [DllImport("libzanonote", EntryPoint = "get_blob_id_export", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool get_blob_id(byte* input, int inputSize, byte* output);

    [DllImport("libzanonote", EntryPoint = "get_block_id_export", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool get_block_id(byte* input, int inputSize, byte* output);

    [DllImport("libzanonote", EntryPoint = "verify_template_export", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool verify_template(byte* input, int inputSize, byte* parent, uint height);

    [DllImport("libzanonote", EntryPoint = "decode_zano_address_export", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong decode_address(byte* input, int length, byte* payload, int capacity, out int size);

    internal static ulong DecodeAddress(string address, Span<byte> payload, out int size)
    {
        Span<byte> bytes = stackalloc byte[119];
        var length = Encoding.ASCII.GetBytes(address, bytes);
        fixed(byte* input = bytes, output = payload)
            return decode_address(input, length, output, payload.Length, out size);
    }

    internal static bool VerifyTemplate(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> parent, uint height)
    {
        fixed(byte* input = blob, expected = parent)
            return parent.Length == 32 && verify_template(input, blob.Length, expected, height);
    }

    public static byte[] ConvertBlob(ReadOnlySpan<byte> data, int size)
    {
        Contract.Requires<ArgumentException>(size > 0 && size <= data.Length);

        fixed (byte* input = data)
        {
            // provide reasonable large output buffer
            var outputBuffer = ArrayPool<byte>.Shared.Rent(0x100);

            try
            {
                var outputBufferLength = outputBuffer.Length;

                var success = false;
                fixed (byte* output = outputBuffer)
                {
                    success = convert_blob(input, size, output, ref outputBufferLength);
                }

                if(!success)
                {
                    // if we get false, the buffer might have been too small
                    if(outputBufferLength == 0)
                        return null; // nope, other error

                    // retry with correctly sized buffer
                    ArrayPool<byte>.Shared.Return(outputBuffer);
                    outputBuffer = ArrayPool<byte>.Shared.Rent(outputBufferLength);

                    fixed (byte* output = outputBuffer)
                    {
                        success = convert_blob(input, size, output, ref outputBufferLength);
                    }

                    if(!success)
                        return null; // sorry
                }

                // build result buffer
                var result = new byte[outputBufferLength];
                Buffer.BlockCopy(outputBuffer, 0, result, 0, outputBufferLength);

                return result;
            }

            finally
            {
                ArrayPool<byte>.Shared.Return(outputBuffer);
            }
        }
    }

    public static byte[] ConvertBlock(ReadOnlySpan<byte> data, int size, ulong nonce)
    {
        Contract.Requires<ArgumentException>(size > 0 && size <= data.Length);

        fixed (byte* input = data)
        {
            // provide reasonable large output buffer
            var outputBuffer = ArrayPool<byte>.Shared.Rent(0x100);

            try
            {
                var outputBufferLength = outputBuffer.Length;

                var success = false;
                fixed (byte* output = outputBuffer)
                {
                    success = convert_block(input, size, output, ref outputBufferLength, nonce);
                }

                if(!success)
                {
                    // if we get false, the buffer might have been too small
                    if(outputBufferLength == 0)
                        return null; // nope, other error

                    // retry with correctly sized buffer
                    ArrayPool<byte>.Shared.Return(outputBuffer);
                    outputBuffer = ArrayPool<byte>.Shared.Rent(outputBufferLength);

                    fixed (byte* output = outputBuffer)
                    {
                        success = convert_block(input, size, output, ref outputBufferLength, nonce);
                    }

                    if(!success)
                        return null; // sorry
                }

                // build result buffer
                var result = new byte[outputBufferLength];
                Buffer.BlockCopy(outputBuffer, 0, result, 0, outputBufferLength);

                return result;
            }

            finally
            {
                ArrayPool<byte>.Shared.Return(outputBuffer);
            }
        }
    }

    public static void GetBlobId(ReadOnlySpan<byte> data, Span<byte> result)
    {
        Contract.Requires<ArgumentException>(result.Length >= 32);

        fixed (byte* input = data)
        {
            fixed (byte* output = result)
            {
                if(data.IsEmpty || !get_blob_id(input, data.Length, output))
                    throw new InvalidDataException("Native Zano blob ID calculation failed");
            }
        }
    }

    public static void GetBlockId(ReadOnlySpan<byte> data, Span<byte> result)
    {
        Contract.Requires<ArgumentException>(result.Length >= 32);

        fixed (byte* input = data)
        {
            fixed (byte* output = result)
            {
                if(data.IsEmpty || !get_block_id(input, data.Length, output))
                    throw new InvalidDataException("Native Zano block ID calculation failed");
            }
        }
    }
}
