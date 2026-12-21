using Vigiloom.Infrastructure.Clients.Activity;
using Vigiloom.Contracts.Events;
using Vigiloom.Web.Events;
using Microsoft.Extensions.Localization;
using Vigiloom.Web.Components.Pages;
using System.Security.Claims;

namespace Vigiloom.Web.Api;

internal static class EventTimelineEndpoints
{
    public static void MapEventTimelineEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/events", async (DateTimeOffset from, DateTimeOffset until, Guid? groupId, string? source,
            int? page, EventTimelineReader reader, EventTimelineAudit audit, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out Guid actor) || actor == Guid.Empty) return Results.Forbid();
            try
            {
                EventTimelineQuery query = new(from, until, groupId, source, page ?? 1);
                EventTimelinePage result = await reader.GetAsync(query, token);
                await audit.RecordAsync(actor, query, result.Items.Count, false, token);
                return Results.Ok(result);
            }
            catch (ArgumentException) { return Results.Problem(statusCode: 400, title: "Invalid event query."); }
        }).RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client")
            .Produces<EventTimelinePage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429)
            .WithSummary("Read the private event timeline");

        app.MapGet("/api/v1/events/export", async (DateTimeOffset from, DateTimeOffset until, Guid? groupId, string? source,
            int? page, bool? recovered, bool? localizedHeaders, bool? excludeSelf, Guid? resourceId, string? search, IStringLocalizer<EventText> labels, EventTimelineReader reader, EventTimelineAudit audit, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out Guid actor) || actor == Guid.Empty) return Results.Forbid();
            try
            {
                EventTimelineQuery query = new(from, until, groupId, source, page ?? 1) { Recovered = recovered, ExcludeSelf = groupId is null && excludeSelf == true, ResourceId = resourceId, Search = search };
                EventTimelinePage result = await reader.GetAsync(query, token);
                await audit.RecordAsync(actor, query, result.Items.Count, true, token);
                string header = localizedHeaders == true ? labels[EventTimelineCsv.Header].Value : EventTimelineCsv.Header;
                return Results.File(EventTimelineCsv.Encode(result.Items, header), "text/csv; charset=utf-8", "vigiloom-events.csv");
            }
            catch (ArgumentException) { return Results.Problem(statusCode: 400, title: "Invalid event query."); }
        }).RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client")
            .Produces(200, contentType: "text/csv").ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429)
            .WithSummary("Export one page of the private event timeline");
    }
}
