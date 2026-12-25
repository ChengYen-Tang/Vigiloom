using System.Diagnostics;
using System.Runtime.CompilerServices;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Web.Workspace;

internal static class WorkspaceChanges
{
    private const ChangeArea Readable = ChangeArea.Ping | ChangeArea.Speed | ChangeArea.Host |
        ChangeArea.Application | ChangeArea.Events | ChangeArea.Resources | ChangeArea.HostLogs;

    public static IResult Stream(HttpContext context, ChangeSignals signals)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        return TypedResults.ServerSentEvents(Watch(signals, context.User.IsInRole(WorkspaceAccess.Administrator)));
    }

    // A slow stream accumulates a mask, never an unbounded queue of samples.
    internal static async IAsyncEnumerable<string> Watch(ChangeSignals signals, bool admin,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using SemaphoreSlim available = new(0, 1);
        Lock gate = new();
        ChangeArea pending = ChangeArea.None;
        bool closed = false;
        void Receive(ChangeArea area)
        {
            ChangeArea visible = admin ? area : area & Readable;
            if (visible == ChangeArea.None) return;
            lock (gate)
            {
                if (closed) return;
                if (pending == ChangeArea.None) available.Release();
                pending |= visible;
            }
        }
        signals.Received += Receive;
        try
        {
            yield return "ready";
            long? lastSent = null;
            while (true)
            {
                if (!await available.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken))
                {
                    yield return "keepalive";
                    continue;
                }
                // Deliver the first change immediately. Coalesce overlapping publishers during the cooldown.
                if (lastSent is long sent)
                {
                    TimeSpan remaining = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(sent);
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, cancellationToken);
                }
                ChangeArea changes;
                lock (gate)
                {
                    changes = pending;
                    pending = ChangeArea.None;
                }
                lastSent = Stopwatch.GetTimestamp();
                yield return changes.ToString();
            }
        }
        finally
        {
            signals.Received -= Receive;
            // A publisher may already have captured the delegate when the stream closes.
            lock (gate) closed = true;
        }
    }

    private const ChangeArea Configuration = ChangeArea.Settings | ChangeArea.AgentSettings |
        ChangeArea.PingSettings | ChangeArea.SpeedSettings;

    internal static string? WatchedAreas(HttpRequest? request)
    {
        // Keep validation responses, one-time credentials and explicit historical windows intact.
        if (request is null || !HttpMethods.IsGet(request.Method)) return null;
        IQueryCollection query = request.Query;
        if (query.ContainsKey("cursor") || query.ContainsKey("entry") || query.ContainsKey("until") ||
            query.ContainsKey("history") || int.TryParse(query["logPage"], out int page) && page > 1) return null;
        ChangeArea areas = request.Path.Value?.TrimEnd('/').ToLowerInvariant().Split('/') switch
        {
            [""] or ["", "workspace", ..] => Readable & ~ChangeArea.HostLogs,
            ["", "settings", "audit"] => Configuration | ChangeArea.Resources,
            ["", "settings", "health" or "jobs"] => ChangeArea.Events | ChangeArea.Settings,
            ["", "settings", "publication", ..] => ChangeArea.Resources | ChangeArea.Settings,
            ["", "settings", ..] or ["", "account", "manage"] => EditedArea(request.Path),
            ["", "groups", ..] => ChangeArea.Resources,
            ["", "devices", _, "agent-settings" or "agent-version"] => ChangeArea.Resources | ChangeArea.AgentSettings,
            ["", "devices", _, "vulnerabilities" or "yara-scans"] => ChangeArea.Host | ChangeArea.Events,
            ["", "devices", _, _, ..] => ChangeArea.Resources | ChangeArea.AgentSettings,
            ["", "devices", ..] when query["tab"] == "logs" => ChangeArea.HostLogs | ChangeArea.Resources,
            ["", "devices", ..] when query["tab"] == "ping" => ChangeArea.Ping | ChangeArea.Resources,
            ["", "devices", ..] => ChangeArea.Ping | ChangeArea.Host | ChangeArea.Resources | ChangeArea.AgentSettings,
            ["", "services", _, "health"] => ChangeArea.Resources | ChangeArea.Settings,
            ["", "services", ..] => ChangeArea.Application | ChangeArea.Resources,
            ["", "events"] => ChangeArea.Events | ChangeArea.Resources,
            ["", "security" or "notifications"] => ChangeArea.Host | ChangeArea.Events | ChangeArea.Settings,
            ["", "speed" or "speed-tests", ..] => ChangeArea.Speed | ChangeArea.SpeedSettings,
            _ => ChangeArea.None
        };
        return areas == ChangeArea.None ? null : areas.ToString();
    }

    internal static ChangeArea EditedArea(PathString path)
    {
        if (path.StartsWithSegments("/devices", out PathString device) &&
            device.Value!.ToLowerInvariant().Split('/') is ["", _, "agent-settings" or "agent-version" or "integrity-scopes" or "log-sources" or "metric-threshold", ..])
            return ChangeArea.AgentSettings;
        if (path.StartsWithSegments("/settings/publication")) return ChangeArea.Resources;
        if (path.StartsWithSegments("/settings/ping")) return ChangeArea.PingSettings;
        if (path.StartsWithSegments("/settings/speed") || path.StartsWithSegments("/settings/speed-tests")) return ChangeArea.SpeedSettings;
        if (path.StartsWithSegments("/settings/agents") || path.StartsWithSegments("/settings/agent-packages")) return ChangeArea.AgentSettings;
        if (path.StartsWithSegments("/groups") || path.StartsWithSegments("/services") || path.StartsWithSegments("/devices"))
            return ChangeArea.Resources;
        if (path.StartsWithSegments("/settings") || path.StartsWithSegments("/notifications") ||
            path.StartsWithSegments("/account/manage") || path.StartsWithSegments("/security")) return ChangeArea.Settings;
        return ChangeArea.None;
    }
}
