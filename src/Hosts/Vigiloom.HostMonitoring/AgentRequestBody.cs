using System.Buffers;

namespace Vigiloom.HostMonitoring;

/// <summary>Owns the bytes of one bounded Agent request until the receiver finishes with them.</summary>
internal sealed class AgentRequestBody : IDisposable
{
    private byte[] buffer = [];
    public ReadOnlyMemory<byte> Payload { get; private set; }

    public async ValueTask<bool> ReadAsync(Stream source, int limit, long? contentLength, CancellationToken token)
    {
        if (buffer.Length != 0) throw new InvalidOperationException("The request body has already been read.");
        if (contentLength > limit) return false;
        // Reserve room for the EOF check, but still enforce the limit on the actual stream.
        int initial = contentLength is > 0 ? (int)Math.Min(limit, contentLength.Value + 1) : Math.Min(limit, 16384);
        buffer = ArrayPool<byte>.Shared.Rent(initial);
        int count = 0;
        while (count < limit)
        {
            if (count == buffer.Length)
            {
                byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Min(limit, count * 2));
                buffer.CopyTo(larger, 0);
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                buffer = larger;
            }
            int read = await source.ReadAsync(buffer.AsMemory(count, Math.Min(limit, buffer.Length) - count), token);
            if (read == 0) break;
            count += read;
        }
        // Check for overflow without renting twice the maximum size at the exact boundary.
        if (count == limit && await source.ReadAsync(new byte[1], token) != 0) return false;
        Payload = buffer.AsMemory(0, count);
        return true;
    }

    public MemoryStream OpenRead() => new(buffer, 0, Payload.Length, writable: false);

    public void Dispose()
    {
        if (buffer.Length != 0) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        buffer = [];
        Payload = default;
    }
}
