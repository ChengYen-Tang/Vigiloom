using System.IO.Compression;

namespace Vigiloom.Observability.Application.Telemetry.Rollups;

/// <summary>Decodes stored results while keeping the public OTLP payload format unchanged.</summary>
internal static class MetricRollupStorage
{
    internal const int CompressedVersion = 2;
    internal const int MaximumPayloadBytes = 16 * 1024 * 1024;

    internal static byte[] Decode(int version, byte[] payload, int? originalLength)
    {
        if (version == MetricRollupEncoding.Version) return payload;
        if (version != CompressedVersion || originalLength is not (> 0 and <= MaximumPayloadBytes))
            throw new InvalidDataException("Invalid stored metric result.");
        using var input = new MemoryStream(payload, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        var result = new byte[originalLength.Value];
        try { gzip.ReadExactly(result); }
        catch (EndOfStreamException error) { throw new InvalidDataException("Incomplete stored metric result.", error); }
        if (gzip.ReadByte() != -1) throw new InvalidDataException("Stored metric result exceeds its expected size.");
        return result;
    }
}
