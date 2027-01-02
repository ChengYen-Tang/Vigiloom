using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.Updater.Core.Watchdog;

public sealed record DeliveryReceipt(DiagnosticIncident[] Acknowledged, WatchdogCommand? Command, ServiceSample? Stalled)
{
    // Never use a remote inference to trigger recovery. Capture only for the same, still stalled process.
    public Observation ForCapture(Observation current) =>
        Stalled is { Pulse: not null, ProcessId: > 0 } sample && current.Condition == AgentCondition.Unknown &&
        current.Service.State == Updates.ServiceState.Running && current.Service.ProcessId == sample.ProcessId &&
        current.Pulse == sample.Pulse && current.At >= sample.At && current.At - sample.At < TimeSpan.FromMinutes(1)
            ? current with { Condition = AgentCondition.Unresponsive } : current;
}

/// <summary>The Updater owns the connection pool. A delayed Gateway never holds the service control gate.</summary>
public sealed class DiagnosticDelivery(HttpClient http, Uri server, Guid deviceId, string version)
{
    private readonly Uri endpoint = new(server.AbsoluteUri.TrimEnd('/') + "/api/v1/agent/diagnostics");

    public async Task<DeliveryReceipt?> SendAsync(IncidentSpool spool, ServiceSample sample, CommandResult? result,
        string current, string? pending, CancellationToken token)
    {
        PendingIncident[] items = spool.Pending.Select(i => new PendingIncident(i, spool.Package(i.Id)?.Length ?? 0)).ToArray();
        WatchdogReport report = new(deviceId, version, sample, items, result);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(report, JsonSerializerOptions.Web);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        string credential = current;
        WatchdogResponse? response = await PostAsync(credential, body, timeout.Token);
        if (response is null && pending is not null)
        {
            credential = pending;
            response = await PostAsync(credential, body, timeout.Token);
        }
        if (response is null) return null;
        if (response.Upload is Guid id && items.Any(i => i.Incident.Id == id && i.PackageBytes > 0)
            && spool.Package(id) is byte[] gzip)
        {
            using HttpRequestMessage upload = new(HttpMethod.Post, new Uri($"{endpoint}/{id:D}"))
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", credential) },
                Content = new ByteArrayContent(gzip) { Headers = { ContentType = new("application/gzip") } }
            };
            using HttpResponseMessage accepted = await http.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            accepted.EnsureSuccessStatusCode();
        }
        // Only acknowledge the exact snapshots sent in this report, never a newer count or an unfinished capture.
        return new([.. items.Where(i => i.Incident.Ready && response.Acknowledged.Contains(i.Incident.Id))
            .Select(i => i.Incident)], response.Command is { Id.Version: 7 } ? response.Command : null,
            response.Unresponsive ? sample : null);
    }

    private async Task<WatchdogResponse?> PostAsync(string credential, byte[] body, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", credential) },
            Content = new ByteArrayContent(body) { Headers = { ContentType = new("application/json") } }
        };
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8192, token);
        WatchdogResponse? receipt = JsonSerializer.Deserialize<WatchdogResponse>(
            await response.Content.ReadAsByteArrayAsync(token), JsonSerializerOptions.Web);
        return receipt is { Acknowledged.Length: <= DiagnosticLimits.MaxIncidents } ? receipt : throw new InvalidDataException();
    }
}
