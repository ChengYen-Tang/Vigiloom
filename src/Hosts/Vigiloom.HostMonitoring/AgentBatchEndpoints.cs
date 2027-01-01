using System.IO.Compression;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.HostMonitoring.Application;

namespace Vigiloom.HostMonitoring;

internal static class AgentBatchEndpoints
{
    public static void MapAgentBatchEndpoints(this WebApplication app) =>
        app.MapPost("/api/v1/agent/batches", ReceiveAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(AgentBatchCodec.MaximumBytes))
            .Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409)
            .ProducesProblem(410).ProducesProblem(413).ProducesProblem(415).ProducesProblem(429).ProducesProblem(503)
            .WithSummary("Commit an authenticated, validated Agent batch");

    private static async Task<IResult> ReceiveAsync(HttpContext context, HostObservationReceiver receiver, CancellationToken token)
    {
        context.Response.Headers[AgentMetricBatchCodec.SupportedSchemaHeader] =
            context.RequestServices.GetService<IHostSecurityWorkWriter>() is null ? "1, 2, 3, 15" : "1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16";
        string[] encodings = context.Request.Headers.GetCommaSeparatedValues("Content-Encoding");
        bool packed = encodings.Length > 0 && string.Equals(encodings[0], WindowsEventBatch.Coding, StringComparison.OrdinalIgnoreCase);
        bool gzip = encodings.Length > 0 && string.Equals(encodings[^1], "gzip", StringComparison.OrdinalIgnoreCase);
        if (!context.Request.HasJsonContentType() || encodings.Length != (packed ? 1 : 0) + (gzip ? 1 : 0))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        using AgentRequestBody body = new();
        try
        {
            if (gzip)
            {
                // Read the whole wire body first. A gzip decoder may stop before oversized trailing data.
                using AgentRequestBody encoded = new();
                if (!await encoded.ReadAsync(context.Request.Body, AgentBatchCodec.MaximumBytes, context.Request.ContentLength, token))
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                using MemoryStream stream = encoded.OpenRead();
                using GZipStream decompressor = new(stream, CompressionMode.Decompress);
                try
                {
                    if (!await body.ReadAsync(decompressor, AgentBatchCodec.MaximumBytes, null, token))
                        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }
                catch (InvalidDataException) { return Results.BadRequest(); }
            }
            else if (!await body.ReadAsync(context.Request.Body, AgentBatchCodec.MaximumBytes, context.Request.ContentLength, token))
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        ReadOnlyMemory<byte> payload = body.Payload;
        if (packed)
        {
            byte[]? expanded = WindowsEventBatch.Unpack(payload.Span);
            if (expanded is null) return Results.BadRequest();
            payload = expanded;
        }
        BatchReceiptStatus result = await receiver.ReceiveAsync((RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!, payload, token);
        if (result == BatchReceiptStatus.Accepted)
            context.RequestServices.GetRequiredService<ChangeSignals>().Mark(ChangeArea.Host);
        return result switch
        {
            BatchReceiptStatus.Accepted or BatchReceiptStatus.AlreadyAccepted => Results.NoContent(),
            BatchReceiptStatus.Unauthorized => Results.Unauthorized(),
            BatchReceiptStatus.Invalid => Results.BadRequest(),
            BatchReceiptStatus.Conflict => Results.Conflict(),
            BatchReceiptStatus.Expired => Results.StatusCode(StatusCodes.Status410Gone),
            BatchReceiptStatus.InventorySnapshotTooLarge => Results.StatusCode(StatusCodes.Status413PayloadTooLarge),
            BatchReceiptStatus.Unavailable or BatchReceiptStatus.ClockUncertain or BatchReceiptStatus.TimestampAhead => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
        };
    }
}
