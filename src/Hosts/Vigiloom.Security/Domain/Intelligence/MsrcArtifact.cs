using System.IO.Compression;

namespace Vigiloom.Security.Domain.Intelligence;

/// <summary>Content-addressed upstream document shared by source revisions.</summary>
public sealed class MsrcArtifact
{
    public long RowId { get; private set; }
    public required byte[] Digest { get; set; }
    public required byte[] Content { get; set; }
    // Null means Content is the original document. Digest always covers the original bytes.
    public int? OriginalLength { get; private set; }

    internal static MsrcArtifact Create(byte[] digest, byte[] document, int cveCount)
    {
        MsrcArtifact artifact = new() { Digest = digest, Content = document, IndexedCveCount = cveCount };
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(document);
        if (output.Length >= document.Length) return artifact;
        artifact.Content = output.ToArray();
        artifact.OriginalLength = document.Length;
        return artifact;
    }

    internal async Task<byte[]> ReadAsync(CancellationToken token)
    {
        if (OriginalLength is not int length) return Content;
        using MemoryStream stream = new(Content, writable: false);
        return await ExpandAsync(stream, length, token);
    }

    internal static async Task<byte[]> ExpandAsync(Stream stream, int length, CancellationToken token)
    {
        if (length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid MSRC document length.");
        using GZipStream gzip = new(stream, CompressionMode.Decompress, leaveOpen: true);
        byte[] result = new byte[length];
        try { await gzip.ReadExactlyAsync(result, token); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Incomplete MSRC document.", ex); }
        if (await gzip.ReadAsync(new byte[1], token) != 0) throw new InvalidDataException("Unexpected MSRC document length.");
        return result;
    }
    // -1 denotes a legacy artifact whose candidate index has not been built.
    public int IndexedCveCount { get; set; } = -1;
    public int IndexedProductCount { get; set; } = -1;
    public bool ProductIndexComplete { get; set; }
}
