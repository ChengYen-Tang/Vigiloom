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
            context.RequestServices.GetService<IHostSecurityWorkWriter>() is null ? "1, 2, 3" : "1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14";
        Microsoft.Extensions.Primitives.StringValues encodings = context.Request.Headers.ContentEncoding;
        bool gzip = encodings.Count == 1 && string.Equals(encodings[0], "gzip", StringComparison.OrdinalIgnoreCase);
        if (!context.Request.HasJsonContentType() || encodings.Count != 0 && !gzip)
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

        BatchReceiptResult result = await receiver.ReceiveDetailedAsync((RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!, body.Payload, token);
        if (result.Status == BatchReceiptStatus.Accepted)
            context.RequestServices.GetRequiredService<ChangeSignals>().Mark(ChangeArea.Host);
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
}
