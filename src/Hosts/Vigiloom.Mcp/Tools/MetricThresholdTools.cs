using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Mcp.Tools;

internal sealed class MetricThresholdTools(IHostMetricThresholds thresholds,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Get the alert threshold for one host metric series.")]
    public async Task<HostMetricThresholdStatus> GetMetricThreshold(CancellationToken token, Guid deviceId, Guid agentId, AgentMetricKind kind, string source, string? dimension = null) =>
        await thresholds.GetAsync(deviceId, agentId, kind, source, dimension, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Set the alert threshold for one host metric series.")]
    public async Task<HostMetricThresholdView> UpdateMetricThreshold(CancellationToken token, Guid deviceId, Guid agentId, AgentMetricKind kind, string source, HostMetricThresholdInput input, string? dimension = null) =>
        await thresholds.UpdateAsync(deviceId, agentId, kind, source, dimension, input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");
}
