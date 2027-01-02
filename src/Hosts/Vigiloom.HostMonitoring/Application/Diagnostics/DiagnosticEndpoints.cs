using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Infrastructure.Authentication;

namespace Vigiloom.HostMonitoring.Application.Diagnostics;

internal static class DiagnosticEndpoints
{
    private const int ReportBytes = 32768;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, MaxDepth = 10
    };

    public static void MapDiagnostics(this WebApplication app)
    {
        app.MapGet("/internal/v1/devices/{id:guid}/watchdog", async (Guid id, int page,
            WatchdogManagement management, IHttpClientFactory clients, CancellationToken token) =>
        {
            DeviceAgentOverview? current = await HostAgentStatusEndpoints.ReadDeviceAsync(id, clients, token);
            if (current?.Registration is not { } agent) return Results.NotFound();
            WatchdogView? view = await management.GetAsync(id, agent.Id, page, token);
            return view is null ? Results.NotFound() : Results.Ok(view);
        });
        app.MapPost("/api/v1/agent-management/diagnostics/{device:guid}/{agent:guid}/{action}",
            ManageAsync).RequireAuthorization("Administrator").RequireRateLimiting("api-client");
        app.MapPost("/api/v1/agent/diagnostics", ReportAsync)
            .WithMetadata(new RequestSizeLimitAttribute(ReportBytes))
            .Accepts<WatchdogReport>("application/json").Produces<WatchdogResponse>()
            .WithSummary("Report Updater observations and request diagnostic upload instructions");
        app.MapPost("/api/v1/agent/diagnostics/{id:guid}", UploadAsync)
            .WithMetadata(new RequestSizeLimitAttribute(DiagnosticLimits.PackageBytes))
            .Accepts<byte[]>("application/gzip").Produces(204)
            .WithSummary("Attach a bounded diagnostic sample to an Agent incident");
    }

    private static Task<IResult> ManageAsync(Guid device, Guid agent, string action, Guid? previous, Guid? incident,
        Guid? group, HttpContext context, IHttpClientFactory clients, WatchdogManagement management, CancellationToken token) =>
        ApiMutation.ExecuteAsync(context, async actor =>
        {
            DeviceAgentOverview? current = await HostAgentStatusEndpoints.ReadDeviceAsync(device, clients, token);
            if (current?.Registration?.Id != agent) return Results.NotFound();
            context.Response.Headers.CacheControl = "private, no-store";
            if (action == "download" && incident is Guid id)
            {
                byte[]? file = await management.DownloadAsync(device, agent, actor, id, token);
                return file is null ? Results.NotFound() : Results.File(file, "application/gzip", $"agent-{id:N}.json.gz");
            }
            if (action is not ("collect" or "restart")) return Results.BadRequest();
            bool accepted = await management.RequestAsync(device, agent, actor, previous, action == "restart", token);
            string url = $"/devices/{device:D}?tab=agent" + (group.HasValue ? $"&group={group:D}" : "");
            return Results.LocalRedirect(url + (accepted ? "" : "&diagnosticRejected=true") + "#diagnostics");
        }, allowApiCredential: false);

    private static async Task<IResult> ReportAsync(HttpContext context, DiagnosticStore store, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
        byte[]? body = await ReadAsync(context.Request, ReportBytes, token);
        if (body is null) return Results.BadRequest();
        WatchdogReport? report;
        try { report = JsonSerializer.Deserialize<WatchdogReport>(body, Options); }
        catch (JsonException) { return Results.BadRequest(); }
        if (report is null) return Results.BadRequest();
        RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
        WatchdogResponse? response = await store.ReceiveAsync(identity, report, token);
        return response is null ? Results.BadRequest() : Results.Ok(response);
    }

    private static async Task<IResult> UploadAsync(HttpContext context, Guid id, DiagnosticVolume volume, CancellationToken token)
    {
        if (context.Request.ContentType != "application/gzip") return Results.StatusCode(415);
        byte[]? body = await ReadAsync(context.Request, DiagnosticLimits.PackageBytes, token);
        RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
        return body is not null && await volume.PublishAsync(identity, id, body, token)
            ? Results.NoContent() : Results.BadRequest();
    }

    private static async Task<byte[]?> ReadAsync(HttpRequest request, int limit, CancellationToken token)
    {
        if (request.ContentLength is not long length || length <= 0 || length > limit ||
            request.Headers.ContainsKey("Content-Encoding")) return null;
        byte[] bytes = new byte[length];
        await request.Body.ReadExactlyAsync(bytes, token);
        return bytes;
    }
}
