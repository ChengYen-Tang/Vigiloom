using System.Buffers;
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
        if (context.Request.ContentLength > MaximumBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        int initialSize = context.Request.ContentLength is long length ? (int)length + 1 : 8192;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(initialSize);
        try
        {
            int count = 0;
            try
            {
                while (count <= MaximumBytes)
                {
                    if (count == buffer.Length)
                    {
                        byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Min(count * 2, MaximumBytes + 1));
                        buffer.AsSpan(0, count).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                        buffer = larger;
                    }
                    int read = await context.Request.Body.ReadAsync(buffer.AsMemory(count, Math.Min(buffer.Length, MaximumBytes + 1) - count), token);
                    if (read == 0) break;
                    count += read;
                }
            }
            catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
            { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            if (count > MaximumBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            AgentHeartbeatReport? report = null;
            if (count > 0)
            {
                if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                try { report = JsonSerializer.Deserialize<AgentHeartbeatReport>(buffer.AsSpan(0, count), Options); }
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
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
