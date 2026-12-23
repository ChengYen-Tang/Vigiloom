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
        using MemoryStream output = new();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = gzip.Read(buffer)) != 0)
        {
            if (output.Length + count > maximumBytes)
                throw new InvalidDataException("Stored payload exceeds its maximum size.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
