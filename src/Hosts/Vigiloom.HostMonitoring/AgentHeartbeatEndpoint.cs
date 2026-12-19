using System.Text.Json;
using System.Text.Json.Serialization;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application;

namespace Vigiloom.HostMonitoring;

internal static class AgentHeartbeatEndpoint
{
    public const int MaximumBytes = AgentHeartbeatReport.MaximumBytes;
    // SignalR adds its invocation envelope and the Agent credential.
    public const int HubMessageBytes = MaximumBytes + 8192;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 4
    };

    public static async Task<IResult> ReceiveAsync(HttpContext context, HostHeartbeat agents, CancellationToken token)
    {
        if (context.Request.Headers.ContainsKey("Content-Encoding")) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        using AgentRequestBody body = new();
        try
        {
            if (!await body.ReadAsync(context.Request.Body, MaximumBytes, context.Request.ContentLength, token))
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        AgentHeartbeatReport? report = null;
        if (!body.Payload.IsEmpty)
        {
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            try { report = JsonSerializer.Deserialize<AgentHeartbeatReport>(body.Payload.Span, Options); }
            catch (JsonException) { return Results.BadRequest(); }
            if (report is null || !report.IsValid()) return Results.BadRequest();
        }
        return await agents.RecordAsync((RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!, report, token) switch
        {
            AgentIdentityStatus.Success => Results.NoContent(),
            AgentIdentityStatus.Conflict => Results.Conflict(),
            _ => Results.Unauthorized()
        };
    }
}
