using System.Buffers;
using System.IO.Compression;
using Google.Protobuf;

namespace Vigiloom.Observability.Telemetry;

internal enum OtlpBodyStatus { Success, Invalid, TooLarge, UnsupportedEncoding }
internal sealed record OtlpBody<T>(OtlpBodyStatus Status, T? Message) where T : class;

/// <summary>Reads the entire wire body and bounds it and its decompressed form independently.</summary>
internal static class OtlpBodyReader
{
    internal const int MaximumBytes = 4 * 1024 * 1024;

    internal static async Task<OtlpBody<T>> ReadAsync<T>(HttpRequest request, MessageParser<T> parser, CancellationToken token)
        where T : class, IMessage<T>
    {
        Microsoft.Extensions.Primitives.StringValues encodings = request.Headers.ContentEncoding;
        bool gzip = encodings.Count == 1 && string.Equals(encodings[0], "gzip", StringComparison.OrdinalIgnoreCase);
        if (encodings.Count != 0 && !gzip) return new(OtlpBodyStatus.UnsupportedEncoding, null);
        if (request.ContentLength > MaximumBytes) return new(OtlpBodyStatus.TooLarge, null);

        byte[] wire = ArrayPool<byte>.Shared.Rent(MaximumBytes);
        byte[]? decoded = null;
        try
        {
            int wireLength;
            try { wireLength = await ReadBoundedAsync(request.Body, wire, token); }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
            { return new(OtlpBodyStatus.TooLarge, null); }
            if (wireLength > MaximumBytes) return new(OtlpBodyStatus.TooLarge, null);

            byte[]? buffer = wire;
            int length = wireLength;
            if (gzip)
            {
                decoded = ArrayPool<byte>.Shared.Rent(MaximumBytes);
                using MemoryStream encoded = new(wire, 0, wireLength, writable: false);
                using GZipStream decompressor = new(encoded, CompressionMode.Decompress);
                try { length = await ReadBoundedAsync(decompressor, decoded, token); }
                catch (InvalidDataException) { return new(OtlpBodyStatus.Invalid, null); }
                if (length > MaximumBytes) return new(OtlpBodyStatus.TooLarge, null);
                buffer = decoded;
            }
            // The size limit alone does not bound the number of objects the parser can allocate.
            if (!ProtobufBudget.Allows(buffer.AsSpan(0, length), parser.ParseFrom([]).Descriptor))
                return new(OtlpBodyStatus.Invalid, null);
            try { return new(OtlpBodyStatus.Success, parser.ParseFrom(buffer, 0, length)); }
            catch (InvalidProtocolBufferException) { return new(OtlpBodyStatus.Invalid, null); }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(wire, clearArray: true);
            if (decoded is not null) ArrayPool<byte>.Shared.Return(decoded, clearArray: true);
        }
    }

    private static async Task<int> ReadBoundedAsync(Stream input, byte[] buffer, CancellationToken token)
    {
        int length = 0;
        while (length < MaximumBytes)
        {
            int read = await input.ReadAsync(buffer.AsMemory(length, MaximumBytes - length), token);
            if (read == 0) return length;
            length += read;
        }
        byte[] extra = new byte[1];
        return await input.ReadAsync(extra, token) == 0 ? length : MaximumBytes + 1;
    }
}
