using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Mcp.Tools;

internal sealed class LogSourceTools(IHostLogConfiguration sources,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List configured log sources and versions for a host. Pages start at 1.")]
    public async Task<Page<HostLogSourceView>> ListHostLogSources(CancellationToken token, Guid deviceId, int page = 1)
    {
        IReadOnlyList<HostLogSourceView> items = await sources.ListAsync(deviceId, token) ?? throw new McpException("Device not found.");
        return Page<HostLogSourceView>.From(items, page);
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Configure a new Windows or Linux log source.")]
    public Task<HostLogConfigurationResult> CreateHostLogSource(Guid deviceId, HostLogSourceCreate input, CancellationToken token) =>
        sources.CreateAsync(deviceId, input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change collection settings for a log source using its current version.")]
    public Task<HostLogConfigurationResult> UpdateHostLogSource(Guid deviceId, Guid sourceId, HostLogSourceUpdate input, CancellationToken token) =>
        sources.UpdateAsync(deviceId, sourceId, input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Stop collecting a host log source. Supply its current version.")]
    public Task<HostLogConfigurationResult> RetireHostLogSource(Guid deviceId, Guid sourceId, string version, CancellationToken token) =>
        sources.RetireAsync(deviceId, sourceId, version, http.ActorId(), token);
}
