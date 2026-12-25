using System.Buffers;
using System.IO.Compression;

namespace Vigiloom.Infrastructure.Persistence;

public static class GzipPayload
{
    public static byte[] Encode(byte[] payload)
    {
        if (payload.Length < 32) return payload;
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(payload);
        return output.Length < payload.Length ? output.ToArray() : payload;
    }

    public static byte[] Decode(byte[] payload, int maximumBytes)
    {
        if (payload.Length < 3 || payload[0] != 0x1f || payload[1] != 0x8b || payload[2] != 0x08)
            return payload;
        using MemoryStream input = new(payload, writable: false);
        using GZipStream gzip = new(input, CompressionMode.Decompress);
        const int chunkSize = 8192;
        // Keep temporary blocks off the large object heap. Only the final array escapes.
        List<byte[]> blocks = [];
        int length = 0;
        try
        {
            while (true)
            {
                byte[] block = ArrayPool<byte>.Shared.Rent(chunkSize);
                blocks.Add(block);
                int count = gzip.ReadAtLeast(block.AsSpan(0, chunkSize), chunkSize, throwOnEndOfStream: false);
                if (count == 0) break;
                if (count > maximumBytes - length)
                    throw new InvalidDataException("Stored payload exceeds its maximum size.");
                length += count;
                if (count < chunkSize) break;
            }

            byte[] result = GC.AllocateUninitializedArray<byte>(length);
            Span<byte> remaining = result;
            foreach (byte[] block in blocks)
            {
                int count = Math.Min(chunkSize, remaining.Length);
                block.AsSpan(0, count).CopyTo(remaining);
                remaining = remaining[count..];
            }
            return result;
        }
        finally
        {
            foreach (byte[] block in blocks)
                ArrayPool<byte>.Shared.Return(block, clearArray: true);
        }
    }
}
