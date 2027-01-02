using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;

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
        app.MapPost("/api/v1/agent/diagnostics", ReportAsync)
            .WithMetadata(new RequestSizeLimitAttribute(ReportBytes))
            .Accepts<WatchdogReport>("application/json").Produces<WatchdogResponse>()
            .WithSummary("Report Updater observations and request diagnostic upload instructions");
        app.MapPost("/api/v1/agent/diagnostics/{id:guid}", UploadAsync)
            .WithMetadata(new RequestSizeLimitAttribute(DiagnosticLimits.PackageBytes))
            .Accepts<byte[]>("application/gzip").Produces(204)
            .WithSummary("Attach a bounded diagnostic sample to an Agent incident");
    }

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
