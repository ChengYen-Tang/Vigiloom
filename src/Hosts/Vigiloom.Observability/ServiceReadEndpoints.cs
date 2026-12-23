using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Stability;

namespace Vigiloom.Observability;

internal static class ServiceReadEndpoints
{
    internal static void MapServiceReads(this WebApplication app)
    {
        RouteGroupBuilder internalApi = app.MapGroup("/internal/v1/services/{id:guid}");
        internalApi.MapGet("/", DetailAsync);
        internalApi.MapGet("/instances", InstancesAsync);
        MapEvidence(internalApi);
        RouteGroupBuilder external = app.MapGroup("/api/v1/service-details/{id:guid}").RequireAuthorization("MonitoringApiRead")
            .RequireRateLimiting("api-client");
        external.MapGet("/", DetailAsync).Produces<Vigiloom.Contracts.Services.ServiceDetails>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).WithSummary("Get an application service");
        external.MapGet("/instances", InstancesAsync).Produces<ServiceInstancePage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).WithSummary("List application service instances");
        MapEvidence(external);
    }

    private static void MapEvidence(RouteGroupBuilder group)
    {
        group.MapGet("/logs", async (Guid id, DateTimeOffset from, DateTimeOffset to, ServiceEvidenceReader reader,
            HttpContext context, CancellationToken token, int page = 1, string? traceId = null, Guid? instanceId = null) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try { return Results.Ok(await reader.LogsAsync(id, from.ToUniversalTime(), to.ToUniversalTime(), page, traceId, token, instanceId)); }
            catch (ArgumentException) { return Results.BadRequest(); }
        }).Produces<ServiceEvidencePage<ServiceLogEvidence>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).WithSummary("Read retained service log evidence");
        group.MapGet("/traces", async (Guid id, DateTimeOffset from, DateTimeOffset to, ServiceEvidenceReader reader,
            HttpContext context, CancellationToken token, int page = 1, string? traceId = null, Guid? instanceId = null) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try { return Results.Ok(await reader.TracesAsync(id, from.ToUniversalTime(), to.ToUniversalTime(), page, token, instanceId, traceId)); }
            catch (ArgumentException) { return Results.BadRequest(); }
        }).Produces<ServiceEvidencePage<ServiceTraceEvidence>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).WithSummary("Read retained service trace evidence");
        group.MapGet("/http-metrics", async (Guid id, ServiceHttpMetricsReader reader, HttpMetricRangeReader ranges, StabilityReader stability,
            HttpContext context, CancellationToken token, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        {
            if (id.Version != 7) return Results.BadRequest();
            context.Response.Headers.CacheControl = "no-store";
            if (from is not null || to is not null)
            {
                if (from is null || to is null || from >= to || to - from > TimeSpan.FromDays(366)) return Results.BadRequest();
                DateTimeOffset start = from.Value.ToUniversalTime();
                DateTimeOffset end = to.Value.ToUniversalTime();
                return Results.Ok(await stability.ReadRangeAsync(id, start, end, ranges, token));
            }
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceHttpMetrics? latest = await stability.ReadAsync(id, now.AddMinutes(-5), now, token);
            return Results.Ok(latest is null ? await reader.ReadAsync(id, token)
                : await stability.WithLegacyAsync(latest, id, now.AddMinutes(-5), now, ranges, token));
        }).Produces<ServiceHttpMetrics>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).WithSummary("Summarize received HTTP duration histograms");
        group.MapGet("/incident-evidence", async (Guid id, DateTimeOffset from, DateTimeOffset to, StabilityReader reader,
            HttpContext context, CancellationToken token, int page = 1) =>
        {
            if (id.Version != 7 || from >= to || to - from > TimeSpan.FromDays(31) || page is < 1 or > 100)
                return Results.BadRequest();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await reader.EvidenceAsync(id, from.ToUniversalTime(), to.ToUniversalTime(), page, token));
        }).Produces<ServiceEvidencePage<ServiceIncidentEvidence>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .WithSummary("Read retained incident evidence");
        group.MapGet("/health-observations", async (Guid id, HealthObservationReader reader, HttpContext context,
            CancellationToken token, int page = 1, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        {
            if (id.Version != 7 || page < 1) return Results.BadRequest();
            context.Response.Headers.CacheControl = "no-store";
            if (from is null && to is null)
                return page > 1000 ? Results.BadRequest() : Results.Ok(await reader.PageAsync(id, page, token));
            if (from is not { } start || to is not { } end || start >= end || end - start > TimeSpan.FromDays(7) || page > int.MaxValue / 50)
                return Results.BadRequest();
            return Results.Ok(await reader.HistoryAsync(id, start.ToUniversalTime(), end.ToUniversalTime(), page, token));
        }).Produces<HealthObservationPage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).WithSummary("Read latest checks per target or individual checks within a time window");
    }

    private static async Task<IResult> DetailAsync(Guid id, ServiceDetailsReader reader, HttpContext context, CancellationToken token)
    {
        if (id.Version != 7) return Results.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        return await reader.ReadAsync(id, token) is { } detail ? Results.Ok(detail) : Results.NotFound();
    }

    private static async Task<IResult> InstancesAsync(Guid id, ServiceDetailsReader reader, HttpContext context, CancellationToken token, int page = 1)
    {
        if (id.Version != 7 || page is < 1 or > 1000) return Results.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        return await reader.InstancesAsync(id, page, token) is { } instances ? Results.Ok(instances) : Results.NotFound();
    }
}
