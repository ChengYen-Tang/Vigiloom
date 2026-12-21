using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Services;

namespace Vigiloom.Web.Api;

internal static class TelemetryHistoryEndpoints
{
    internal static void MapTelemetryHistoryEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/service-reception/collector-observations/{serviceId:guid}", async (Guid serviceId,
            CollectorManagement observations, CancellationToken token, int page = 1) =>
        {
            if (page is < 1 or > 2_000) return Results.BadRequest();
            CollectorObservationPage? result = await observations.ObservationsAsync(serviceId, page, token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).RequireAuthorization(Vigiloom.Web.Authentication.AccessPolicies.Administrator).RequireRateLimiting("api-client")
            .Produces<CollectorObservationPage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(429)
            .WithSummary("Inspect recent uptime reports for a selected monitoring service");
        app.MapGet("/api/v1/service-reception/collector-template", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            Stream stream = typeof(TelemetryHistoryEndpoints).Assembly.GetManifestResourceStream("Vigiloom.Collector.IsolatedSources.yaml")
                ?? throw new InvalidOperationException("Collector template is missing from the application package.");
            return Results.File(stream, "application/yaml", "vigiloom-collector-example.yaml");
        }).RequireAuthorization(Vigiloom.Web.Authentication.AccessPolicies.Administrator).RequireRateLimiting("api-client")
            .Produces<byte[]>(StatusCodes.Status200OK, contentType: "application/yaml").ProducesProblem(401).ProducesProblem(403).ProducesProblem(429)
            .WithSummary("Download the isolated-source Collector configuration example");
        app.MapGet("/api/v1/service-reception/application-template", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            Stream stream = typeof(TelemetryHistoryEndpoints).Assembly.GetManifestResourceStream("Vigiloom.Collector.Application.env")
                ?? throw new InvalidOperationException("Application template is missing from the application package.");
            return Results.File(stream, "text/plain; charset=utf-8", "vigiloom-application.env.example");
        }).RequireAuthorization(Vigiloom.Web.Authentication.AccessPolicies.Administrator).RequireRateLimiting("api-client")
            .Produces<byte[]>(StatusCodes.Status200OK, contentType: "text/plain").ProducesProblem(401).ProducesProblem(403).ProducesProblem(429)
            .WithSummary("Download the application SDK configuration example");
        app.MapGet("/api/v1/service-reception", async (ReceptionManagement overview, CancellationToken token, int page = 1) =>
        {
            if (page is < 1 or > 200) return Results.BadRequest();
            return Results.Ok(await overview.ListAsync(page, token));
        }).RequireAuthorization(Vigiloom.Web.Authentication.AccessPolicies.Administrator).RequireRateLimiting("api-client")
            .Produces<IReadOnlyList<SourceReceptionSummary>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429)
            .WithSummary("Inspect the latest persisted telemetry for each source");
    }
}
