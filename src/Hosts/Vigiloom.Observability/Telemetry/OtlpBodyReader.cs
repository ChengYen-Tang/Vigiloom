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
    private const int InitialBufferSize = 4096;

    internal static async Task<OtlpBody<T>> ReadAsync<T>(HttpRequest request, MessageParser<T> parser, CancellationToken token)
        where T : class, IMessage<T>
    {
        Microsoft.Extensions.Primitives.StringValues encodings = request.Headers.ContentEncoding;
        bool gzip = encodings.Count == 1 && string.Equals(encodings[0], "gzip", StringComparison.OrdinalIgnoreCase);
        if (encodings.Count != 0 && !gzip) return new(OtlpBodyStatus.UnsupportedEncoding, null);
        long? declared = request.ContentLength;
        if (declared > MaximumBytes) return new(OtlpBodyStatus.TooLarge, null);

        byte[]? wire = null;
        byte[]? decoded = null;
        try
        {
            int wireLength;
            // Content-Length sizes the first buffer; the stream still enforces the byte limit.
            int capacity = declared is >= 0 ? Math.Min((int)declared.Value + 1, MaximumBytes) : InitialBufferSize;
            try { (wire, wireLength) = await ReadBoundedAsync(request.Body, capacity, token); }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
            { return new(OtlpBodyStatus.TooLarge, null); }
            if (wireLength > MaximumBytes) return new(OtlpBodyStatus.TooLarge, null);

            byte[] buffer = wire;
            int length = wireLength;
            if (gzip)
            {
                using MemoryStream encoded = new(wire, 0, wireLength, writable: false);
                using GZipStream decompressor = new(encoded, CompressionMode.Decompress);
                try { (decoded, length) = await ReadBoundedAsync(decompressor, InitialBufferSize, token); }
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
            if (wire is not null) ArrayPool<byte>.Shared.Return(wire, clearArray: true);
            if (decoded is not null) ArrayPool<byte>.Shared.Return(decoded, clearArray: true);
        }
    }

    private static async Task<(byte[] Buffer, int Length)> ReadBoundedAsync(Stream input, int capacity, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            int length = 0;
            while (length < MaximumBytes)
            {
                int limit = Math.Min(buffer.Length, MaximumBytes);
                if (length == limit)
                {
                    byte[] expanded = ArrayPool<byte>.Shared.Rent(Math.Min(limit * 2, MaximumBytes));
                    buffer.AsSpan(0, length).CopyTo(expanded);
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = expanded;
                    limit = Math.Min(buffer.Length, MaximumBytes);
                }
                int read = await input.ReadAsync(buffer.AsMemory(length, limit - length), token);
                if (read == 0) return (buffer, length);
                length += read;
            }
            byte[] extra = new byte[1];
            return (buffer, await input.ReadAsync(extra, token) == 0 ? length : MaximumBytes + 1);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            throw;
        }
    }
}
