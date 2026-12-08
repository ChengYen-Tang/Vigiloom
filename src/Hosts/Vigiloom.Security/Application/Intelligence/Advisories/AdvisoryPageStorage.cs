using System.IO.Compression;

namespace Vigiloom.Security.Application.Intelligence.Advisories;

internal static class AdvisoryPageStorage
{
    internal static byte[] Encode(byte[] payload)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(payload);
        return output.Length < payload.Length ? output.ToArray() : payload;
    }

    internal static byte[] Decode(byte[] payload)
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
            if (output.Length + count > AdvisoryClient.MaximumPageBytes)
                throw new InvalidDataException("Advisory page exceeds the maximum size.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
