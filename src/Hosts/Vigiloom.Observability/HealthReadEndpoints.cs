using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Observability.Application.Health;

namespace Vigiloom.Observability;

internal static class HealthReadEndpoints
{
    internal static void MapHealthReads(this WebApplication app)
    {
        app.MapPost("/internal/v1/health/changes", async (MonitoringChangeQuery query, HealthHistoryReader reader, CancellationToken token) =>
        {
            if (!query.IsValid()) return Results.BadRequest();
            try { return Results.Ok(await reader.ReadChangesAsync(query, token)); }
            catch (HealthHistoryTooLargeException) { return Results.Problem(statusCode: 422, title: "The requested history is too large."); }
        });
        app.MapPost("/internal/v1/health/overview", async (MonitoringChangeQuery query, HealthHistoryReader reader, CancellationToken token) =>
        {
            if (!query.IsValid()) return Results.BadRequest();
            try { return Results.Ok(await reader.ReadSummaryAsync(query, token)); }
            catch (HealthHistoryTooLargeException) { return Results.Problem(statusCode: 422, title: "The requested history is too large."); }
        });
        RouteGroupBuilder internalApi = app.MapGroup("/internal/v1/health/{id:guid}");
        internalApi.MapGet("/status", StatusAsync);
        internalApi.MapGet("/history", HistoryAsync);
        RouteGroupBuilder external = app.MapGroup("/api/v1/service-health/{id:guid}").RequireAuthorization("MonitoringApiRead")
            .RequireRateLimiting("api-client");
        external.MapGet("/status", StatusAsync).Produces<ServiceHealthStatus>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(429).WithSummary("Get current aggregate application health");
        external.MapGet("/history", HistoryAsync).Produces<ServiceHealthHistory>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(422).ProducesProblem(429).ProducesProblem(503).WithSummary("Get duration-based application health history");
    }

    private static async Task<IResult> StatusAsync(Guid id, HealthStatusReader reader, HttpContext context, CancellationToken token)
    {
        if (id.Version != 7) return Results.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        return await reader.ReadAsync(id, token) is { } result ? Results.Ok(result) : Results.NotFound();
    }

    private static async Task<IResult> HistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to,
        HealthHistoryReader reader, HttpContext context, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return await reader.ReadAsync(id, from.ToUniversalTime(), to.ToUniversalTime(), token) is { } result
                ? Results.Ok(result) : Results.NotFound();
        }
        catch (HealthHistoryRequestException) { return Results.BadRequest(); }
        catch (HealthHistoryTooLargeException) { return Results.Problem(statusCode: 422, title: "The requested history is too large; select a shorter time range."); }
        catch (HealthHistoryBusyException) { return Results.Problem(statusCode: 503, title: "Health history changed; retry the request."); }
    }
}
