using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Web.Authentication;
using LogQuotaContract = Vigiloom.Contracts.Operations.LogQuotaSettings;

namespace Vigiloom.Web.Api;

internal static class LogQuotaEndpoints
{
    public static void MapLogQuotaEndpoints(this WebApplication app)
    {
        RouteGroupBuilder trace = app.MapGroup("/api/v1/trace-quota").RequireAuthorization(AccessPolicies.Administrator).RequireRateLimiting("api-client");
        trace.MapGet("/", async (TraceQuotaAccess settings, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(Map(await settings.GetAsync(token)));
        }).Produces<LogQuotaContract>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(429);
        trace.MapPut("/", async (LogQuotaContract input, HttpContext context, TraceQuotaAccess settings, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async actor =>
            {
                LogQuotaValues? values = new(input.SourceRate, input.SourceBurst, input.GlobalRate, input.GlobalBurst);
                if (!values.IsValid) return Results.BadRequest();
                LogQuotaSnapshot? saved = await settings.UpdateAsync(values, input.Version, actor, token);
                return saved is null ? Results.Conflict() : Results.Ok(Map(saved));
            }, allowApiCredential: false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048))
            .Produces<LogQuotaContract>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409).ProducesProblem(413).ProducesProblem(429);
        RouteGroupBuilder route = app.MapGroup("/api/v1/log-quota").RequireAuthorization(AccessPolicies.Administrator).RequireRateLimiting("api-client");
        route.MapGet("/", async (LogQuotaReader settings, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(Map(await settings.GetSnapshotAsync(token)));
        }).Produces<LogQuotaContract>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(429);
        route.MapPut("/", async (LogQuotaContract input, HttpContext context, LogQuotaReader settings, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async actor =>
            {
                LogQuotaValues? values = new(input.SourceRate, input.SourceBurst, input.GlobalRate, input.GlobalBurst);
                if (!values.IsValid) return Results.BadRequest();
                LogQuotaSnapshot? saved = await settings.UpdateAsync(values, input.Version, actor, token);
                return saved is null ? Results.Conflict() : Results.Ok(Map(saved));
            }, allowApiCredential: false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048))
            .Produces<LogQuotaContract>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409).ProducesProblem(413).ProducesProblem(429);
    }

    private static LogQuotaContract Map(LogQuotaSnapshot value) =>
        new(value.Values.SourceRate, value.Values.SourceBurst, value.Values.GlobalRate, value.Values.GlobalBurst, value.Version);
}
