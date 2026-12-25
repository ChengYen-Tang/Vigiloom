namespace Vigiloom.Network;

internal static class PublicPingEndpoints
{
    public static void MapPublicPingEndpoints(this WebApplication app)
    {
        app.MapPost("/internal/v1/public-ping", async (Guid[] ids, PublicPing reader, CancellationToken token) =>
        {
            if (ids.Length > PublicPingReads.MaximumBatchSize || ids.Distinct().Count() != ids.Length) return Results.BadRequest();
            return Results.Ok(await reader.ReadBatchAsync(ids, token));
        });
        RouteGroupBuilder group = app.MapGroup("/api/v1/public/devices/{id:guid}/ping");
        group.MapGet("/", async (Guid id, PublicPing reader, PublicPingReads reads, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await reads.ReadAsync(id, reader, token) is { } result ? Results.Ok(result) : Results.NotFound();
        }).RequireRateLimiting("api-client");
        group.MapGet("/history", async (Guid id, DateTimeOffset from, DateTimeOffset to, PublicPing reader, HttpContext context, CancellationToken token) =>
        {
            if (from.Offset != TimeSpan.Zero || to.Offset != TimeSpan.Zero || from >= to || to - from > TimeSpan.FromDays(7)) return Results.BadRequest();
            context.Response.Headers.CacheControl = "no-store";
            return await reader.HistoryAsync(id, from, to, token) is { } result ? Results.Ok(result) : Results.NotFound();
        }).RequireRateLimiting("api-client");
    }
}
