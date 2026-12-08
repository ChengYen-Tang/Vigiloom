using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application;


namespace Vigiloom.HostMonitoring;

internal static class AgentBatchEndpoints
{
    public static void MapAgentBatchEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/agent/batches", ReceiveAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(AgentBatchCodec.MaximumBytes))
            .Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409)
            .ProducesProblem(410).ProducesProblem(413).ProducesProblem(415).ProducesProblem(429).ProducesProblem(503)
            .WithSummary("Commit an authenticated, validated Agent batch");
    }

    private static async Task<IResult> ReceiveAsync(HttpContext context, HostObservationReceiver receiver, CancellationToken token)
    {
        context.Response.Headers[AgentMetricBatchCodec.SupportedSchemaHeader] =
            context.RequestServices.GetService<IHostSecurityWorkWriter>() is null ? "1, 2, 3" : "1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13";
        Microsoft.Extensions.Primitives.StringValues encodings = context.Request.Headers.ContentEncoding;
        bool gzip = encodings.Count == 1 && string.Equals(encodings[0], "gzip", StringComparison.OrdinalIgnoreCase);
        if (!context.Request.HasJsonContentType() || encodings.Count != 0 && !gzip)
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength > AgentBatchCodec.MaximumBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using MemoryStream encoded = new();
        using MemoryStream? decoded = gzip ? new MemoryStream() : null;
        byte[]? chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            // Read the complete wire body before decoding: a gzip decoder can stop
            // at trailing data without consuming an oversized chunked request.
            try
            {
                if (!await ReadBoundedAsync(context.Request.Body, encoded, chunk, token))
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            MemoryStream? body = encoded;
            if (gzip)
            {
                encoded.Position = 0;
                using GZipStream decompressor = new(encoded, CompressionMode.Decompress, leaveOpen: true);
                try
                {
                    if (!await ReadBoundedAsync(decompressor, decoded!, chunk, token))
                        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }
                catch (InvalidDataException) { return Results.BadRequest(); }
                body = decoded!;
            }
            BatchReceiptResult result = await receiver.ReceiveDetailedAsync((RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!, body.GetBuffer().AsMemory(0, (int)body.Length), token);
            if (result.Status == BatchReceiptStatus.RateLimited && result.RetryAfter is { } retryAfter)
                context.Response.Headers.RetryAfter = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return result.Status switch
            {
                BatchReceiptStatus.Accepted or BatchReceiptStatus.AlreadyAccepted => Results.NoContent(),
                BatchReceiptStatus.Unauthorized => Results.Unauthorized(),
                BatchReceiptStatus.Invalid => Results.BadRequest(),
                BatchReceiptStatus.Conflict => Results.Conflict(),
                BatchReceiptStatus.Expired => Results.StatusCode(StatusCodes.Status410Gone),
                BatchReceiptStatus.RateLimited => Results.StatusCode(StatusCodes.Status429TooManyRequests),
                BatchReceiptStatus.LogBatchTooLarge or BatchReceiptStatus.InventorySnapshotTooLarge => Results.StatusCode(StatusCodes.Status413PayloadTooLarge),
                BatchReceiptStatus.CapacityExceeded or BatchReceiptStatus.ClockUncertain or BatchReceiptStatus.TimestampAhead => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded.GetBuffer().AsSpan(0, (int)encoded.Length));
            if (decoded is not null) CryptographicOperations.ZeroMemory(decoded.GetBuffer().AsSpan(0, (int)decoded.Length));
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }
    }

    private static async Task<bool> ReadBoundedAsync(Stream input, MemoryStream output, byte[] buffer, CancellationToken token)
    {
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + read > AgentBatchCodec.MaximumBytes) return false;
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        return true;
    }
}
