using System.IO.Compression;

namespace Vigiloom.Security.Application.Intelligence.Advisories;

internal static class AdvisoryPageStorage
{
    internal static byte[] Encode(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(payload);
        return output.Length < payload.Length ? output.ToArray() : payload;
    }

    internal static byte[] Decode(byte[] payload)
    {
        if (payload.Length < 3 || payload[0] != 0x1f || payload[1] != 0x8b || payload[2] != 0x08)
            return payload;
        using var input = new MemoryStream(payload, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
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
