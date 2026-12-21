using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Exports;
using Vigiloom.Contracts.Events;

namespace Vigiloom.Mcp.Tools;

internal sealed class ExportTools(IHttpClientFactory clients, IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Export HostLogs, HostMetrics, Ping, ServiceLogs, Traces or Incidents. Use device or application IDs and UTC times. "
        + "One file streams CSV, several stream ZIP. POST the returned JSON body to the path on this same Gateway before expiry. "
        + "Keep the ticket private. Use 24 hours or less for metrics, up to 7 days aligned to 5 minutes and a location for Ping, otherwise up to 31 days.")]
    public Task<ExportDownload> ExportMonitoringData(ExportSelection[] files, CancellationToken token) => IssueAsync(new(files), token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Download the selected timeline page as CSV. Use the same filters as list_events. POST the private response body to the returned Gateway path.")]
    public Task<ExportDownload> ExportEventPage(EventTimelineQuery query, CancellationToken token) => IssueAsync(new([], query), token);

    private async Task<ExportDownload> IssueAsync(MonitoringExport selection, CancellationToken token)
    {
        if (!selection.IsValid()) throw new McpException("Invalid resources, UTC time range or export filters.");
        using HttpClient client = clients.CreateClient(TokenAuthentication.SchemeName);
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/mcp-exports/issue",
            new ExportGrant(http.ActorId(), selection), token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ExportDownload>(cancellationToken: token)
            ?? throw new McpException("No download was issued.");
    }
}
