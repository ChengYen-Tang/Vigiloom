using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Management;

namespace Vigiloom.Mcp.Tools;

internal sealed class CollectorTools(CollectorManagement collectors,
    ReceptionManagement reception,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List registered telemetry collectors.")]
    public async Task<Rows<CollectorSummary>> ListCollectors(CancellationToken token, int page = 1) =>
        new(await collectors.ListAsync(page, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the current Collector configuration and version.")]
    public async Task<CollectorSummary> GetCollector(Guid id, CancellationToken token) =>
        await collectors.GetAsync(id, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List source mappings for a Collector.")]
    public async Task<Page<CollectorRouteSummary>> ListCollectorRoutes(CancellationToken token, Guid id, int page = 1) =>
        Page<CollectorRouteSummary>.From(await collectors.RoutesAsync(id, token), page);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Collector observations.")]
    public async Task<CollectorObservationPage> ListCollectorObservations(CancellationToken token, Guid id, int page = 1) =>
        await collectors.ObservationsAsync(id, page, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read counters from a Collector instance.")]
    public async Task<CollectorCounterPage> GetCollectorCounters(Guid id, Guid sourceId, Guid instanceId, CancellationToken token) =>
        await collectors.CountersAsync(id, sourceId, instanceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Register a telemetry Collector after confirming the monitoring service.")]
    public Task<CollectorChangeResult> RegisterCollector(string name, Guid serviceId, bool confirmed, CancellationToken token) =>
        collectors.RegisterAsync(name, serviceId, confirmed, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Add or remove a source to exporter mapping.")]
    public async Task<Change<CollectorChangeStatus>> SetCollectorRoute(CancellationToken token, Guid id, Guid sourceId, string version, bool add, string? exporter = null) =>
        new(await collectors.SetRouteAsync(id, sourceId, version, exporter, add, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read telemetry reception by source.")]
    public async Task<Rows<SourceReceptionSummary>> ListTelemetryReception(CancellationToken token, int page = 1) =>
        new(await reception.ListAsync(page, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read rejection counts by reason.")]
    public async Task<Rows<ReceptionRejectionCount>> GetTelemetryRejections(CancellationToken token) =>
        new(await reception.RejectionsAsync(token));
}
