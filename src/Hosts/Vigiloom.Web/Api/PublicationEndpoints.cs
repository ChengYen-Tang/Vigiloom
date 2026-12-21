using Vigiloom.Infrastructure.Clients.Overview;
using Vigiloom.Infrastructure.Clients.Applications;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Api;

internal static class PublicationEndpoints
{
    public static void MapPublicationEndpoints(this WebApplication app)
    {
        app.MapGet("/internal/v1/trends/group-latency", async (Guid? groupId, int hours, IPublicStatusClient published,
            TimeProvider clock, CancellationToken token) =>
        {
            if (hours is not (1 or 24)) return Results.BadRequest();
            PublicDevice[] visible = await PublishedConsole.ReadAllAsync(
                (page, ct) => published.DevicesAsync(null, page, groupId, ct), device => device.Id, token);
            return Results.Ok(await GroupLatency.ReadAsync(published, visible, hours, clock, token));
        });
        app.MapGet("/internal/v1/trends/devices/{id:guid}/history-preview", async (Guid id, DeviceHistoryPreviewReader preview, CancellationToken token) =>
            await preview.ReadAsync(id, token) is { } history ? Results.Ok(history) : Results.NotFound());

        RouteGroupBuilder admin = app.MapGroup("/api/v1/admin/publications").RequireAuthorization(AccessPolicies.Administrator).RequireRateLimiting("api-client");
        admin.MapGet("/{kind}/{id:guid}", async (string kind, Guid id, RemotePublicationManagement remote, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryKind(kind, out PublicationResourceKind resourceKind)) return Results.NotFound();
            return await remote.GetAsync(kind, id, token) is { } item ? Results.Ok(item) : Results.NotFound();
        }).Produces<PublicationSettings>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Get publication settings");
        admin.MapGet("/devices/{id:guid}/history-preview", async (Guid id, DeviceHistoryPreviewReader preview, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await preview.ReadAsync(id, token) is { } history ? Results.Ok(history) : Results.NotFound();
        }).Produces<PublicDeviceHistory>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Preview eligible device latency history without publishing it");

        admin.MapGet("/{kind}/{id:guid}/preview", async (string kind, Guid id, PublicationPreviewReader preview, CancellationToken token) =>
        {
            if (!TryKind(kind, out PublicationResourceKind resourceKind)) return Results.NotFound();
            return await preview.ReadAsync(resourceKind, id, token) is { } result ? Results.Ok(result) : Results.NotFound();
        }).Produces<PublicationPreview>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .WithSummary("Preview allowed publication status");
        admin.MapPut("/{kind}/{id:guid}", async (string kind, Guid id, PublicationChange change, RemotePublicationManagement remote, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryKind(kind, out PublicationResourceKind resourceKind)) return Results.NotFound();
            return await ApiMutation.ExecuteAsync(context, async actor =>
            {
                PublicationSaveResult result = await remote.SaveAsync(kind, id, change, actor, token);
                return result.Status switch { PublicationSaveStatus.Updated => Results.Ok(result.Settings), PublicationSaveStatus.NotFound => Results.NotFound(),
                    PublicationSaveStatus.Invalid => Results.BadRequest(), _ => Results.Conflict() };
            }, allowApiCredential: false);
        }).Produces<PublicationSettings>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .WithSummary("Change publication settings");

        RouteGroupBuilder publicApi = app.MapGroup("/api/v1/public").AllowAnonymous().RequireRateLimiting("api-client");
        publicApi.MapGet("/summary", (string? search, IPublicStatusClient client, CancellationToken token) =>
            ReadPublicSummaryAsync(search, null, client, token))
            .Produces<PublicStatusSummary>().ProducesProblem(400).ProducesProblem(503)
            .WithSummary("Count published resources and affected statuses");
        publicApi.MapGet("/groups/{id:guid}/summary", (Guid id, string? search, IPublicStatusClient client, CancellationToken token) =>
            ReadPublicSummaryAsync(search, id, client, token))
            .Produces<PublicStatusSummary>().ProducesProblem(400).ProducesProblem(503)
            .WithSummary("Count published resources and affected statuses in a published group");
        publicApi.MapGet("/{kind}/{id:guid}/events", (string kind, Guid id, PublicReader reader, PublicStreamAdmission admission) =>
            TryKind(kind, out PublicationResourceKind resourceKind) ? (IResult)new PublicStatusStream(resourceKind, id, reader, admission) : Results.NotFound())
            .Produces(200, contentType: "text/event-stream").ProducesProblem(404).ProducesProblem(503)
            .WithSummary("Subscribe to a published resource's current status");
        publicApi.MapGet("/devices", async (string? search, int? page, PublicReader reader, CancellationToken token) =>
            Valid(search, page) ? Results.Ok(await reader.DevicesAsync(search?.Trim(), page ?? 1, null, token)) : Results.BadRequest())
            .Produces<PublicPage<PublicDevice>>().ProducesProblem(400).WithSummary("List published Ping states");
        publicApi.MapGet("/devices/{id:guid}", async (Guid id, PublicReader reader, CancellationToken token) =>
            await reader.DeviceAsync(id, token) is { } result ? Results.Ok(result) : Results.NotFound())
            .Produces<PublicDevice>().ProducesProblem(404).WithSummary("Get a published Ping state");
        publicApi.MapGet("/devices/{id:guid}/history", async (Guid id, DateTimeOffset from, DateTimeOffset to,
            PublicDeviceHistoryReader reader, PublicHistoryAdmission admission, HttpContext context, CancellationToken token) =>
        {
            if (!PublicDeviceHistoryReader.Valid(from, to)) return Results.BadRequest();
            if (!await admission.Gate.WaitAsync(0, token))
            {
                context.Response.Headers.RetryAfter = "5";
                return Results.Problem(statusCode: 503, title: "Public history is busy; please retry.");
            }
            using CancellationTokenSource timeout = new(admission.Timeout, admission.Clock);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            try { return await reader.ReadAsync(id, from, to, deadline.Token) is { } result ? Results.Ok(result) : Results.NotFound(); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { context.Response.Headers.RetryAfter = "5"; return Results.Problem(statusCode: 503, title: "The public history request timed out; please retry."); }
            finally { admission.Gate.Release(); }
        }).Produces<PublicDeviceHistory>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(503)
            .WithSummary("Get explicitly published device latency history");
        publicApi.MapGet("/services", async (string? search, int? page, PublicReader reader, CancellationToken token) =>
            Valid(search, page) ? Results.Ok(await reader.ServicesAsync(search?.Trim(), page ?? 1, null, token)) : Results.BadRequest())
            .Produces<PublicPage<PublicService>>().ProducesProblem(400).WithSummary("List published service health");
        publicApi.MapGet("/services/{id:guid}", async (Guid id, PublicReader reader, CancellationToken token) =>
            await reader.ServiceAsync(id, token) is { } result ? Results.Ok(result) : Results.NotFound())
            .Produces<PublicService>().ProducesProblem(404).WithSummary("Get a published service health state");
        publicApi.MapGet("/services/{id:guid}/history", async (Guid id, DateTimeOffset from, DateTimeOffset to,
            PublicServiceHistoryReader reader, PublicHistoryAdmission admission, HttpContext context, CancellationToken token) =>
        {
            if (!PublicServiceHistoryReader.Valid(from, to)) return Results.BadRequest();
            return await ReadServiceHistoryAsync(admission, context, token, ct => reader.ReadAsync(id, from, to, ct));
        }).Produces<PublicServiceHistory>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(422).ProducesProblem(503)
            .WithSummary("Get explicitly published daily service health history");
        publicApi.MapGet("/services/{id:guid}/history/periods", async (Guid id, DateTimeOffset from, DateTimeOffset to,
            PublicServiceHistoryReader reader, PublicHistoryAdmission admission, HttpContext context, CancellationToken token) =>
        {
            if (!PublicServiceHistoryReader.ValidPeriods(from, to)) return Results.BadRequest();
            return await ReadServiceHistoryAsync(admission, context, token, ct => reader.ReadPeriodsAsync(id, from, to, ct));
        }).Produces<PublicServiceHealthPeriods>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(422).ProducesProblem(503)
            .WithSummary("Get explicitly published service health periods within one day");
        publicApi.MapGet("/groups", async (string? search, int? page, PublicReader reader, CancellationToken token) =>
            Valid(search, page) ? Results.Ok(await reader.GroupsAsync(search?.Trim(), page ?? 1, token)) : Results.BadRequest())
            .Produces<PublicPage<PublicGroup>>().ProducesProblem(400).WithSummary("List published groups and visible counts");
        publicApi.MapGet("/groups/{id:guid}", async (Guid id, PublicReader reader, CancellationToken token) =>
            await reader.GroupAsync(id, token) is { } result ? Results.Ok(result) : Results.NotFound())
            .Produces<PublicGroup>().ProducesProblem(404).WithSummary("Get a published group");
        publicApi.MapGet("/groups/{id:guid}/devices", async (Guid id, string? search, int? page, PublicReader reader, CancellationToken token) =>
            Valid(search, page) ? Results.Ok(await reader.DevicesAsync(search?.Trim(), page ?? 1, id, token)) : Results.BadRequest())
            .Produces<PublicPage<PublicDevice>>().ProducesProblem(400).WithSummary("List published devices in a group");
        publicApi.MapGet("/groups/{id:guid}/services", async (Guid id, string? search, int? page, PublicReader reader, CancellationToken token) =>
            Valid(search, page) ? Results.Ok(await reader.ServicesAsync(search?.Trim(), page ?? 1, id, token)) : Results.BadRequest())
            .Produces<PublicPage<PublicService>>().ProducesProblem(400).WithSummary("List published services in a group");
    }

    private static async Task<IResult> ReadServiceHistoryAsync<T>(PublicHistoryAdmission admission, HttpContext context,
        CancellationToken token, Func<CancellationToken, Task<T?>> read) where T : class
    {
        if (!await admission.Gate.WaitAsync(0, token))
        {
            context.Response.Headers.RetryAfter = "5";
            return Results.Problem(statusCode: 503, title: "Public history is busy; please retry.");
        }
        using CancellationTokenSource timeout = new(admission.Timeout, admission.Clock);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try { return await read(deadline.Token) is { } result ? Results.Ok(result) : Results.NotFound(); }
        catch (HealthHistoryTooLargeException) { return Results.Problem(statusCode: 422, title: "The requested history is too large; choose a shorter range."); }
        catch (HealthHistoryBusyException) { context.Response.Headers.RetryAfter = "5"; return Results.Problem(statusCode: 503, title: "The service history changed; please retry."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { context.Response.Headers.RetryAfter = "5"; return Results.Problem(statusCode: 503, title: "The public history request timed out; please retry."); }
        finally { admission.Gate.Release(); }
    }

    private static bool Valid(string? search, int? page) => search?.Length is null or <= 256 && page is null or >= 1 and <= PublicReader.MaximumPage;

    private static async Task<IResult> ReadPublicSummaryAsync(string? search, Guid? groupId,
        IPublicStatusClient client, CancellationToken token)
    {
        if (!Valid(search, null)) return Results.BadRequest();
        try
        {
            PublicStatusSummary? summary = await client.SummaryAsync(search, groupId, token);
            return summary is null ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok(summary);
        }
        catch (Exception exception) when (exception is TimeoutException or InvalidOperationException)
        { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    internal static bool TryKind(string text, out PublicationResourceKind kind)
    {
        kind = text switch { "devices" => PublicationResourceKind.Device, "services" => PublicationResourceKind.Service, "groups" => PublicationResourceKind.Group, _ => 0 };
        return kind != 0;
    }
}
