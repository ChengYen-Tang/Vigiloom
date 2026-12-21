using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.Clients.Platform;

namespace Vigiloom.Mcp.Tools;

internal sealed class QuotaTools(LogQuotaReader logs,
    TraceQuotaAccess traces,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the Log admission quota and version.")]
    public Task<LogQuotaSnapshot> GetLogQuota(CancellationToken token) =>
        logs.GetSnapshotAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change Log admission rates and burst limits.")]
    public async Task<LogQuotaSnapshot> UpdateLogQuota(LogQuotaValues values, string version, CancellationToken token) =>
        await logs.UpdateAsync(values, version, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the Trace admission quota and version.")]
    public Task<LogQuotaSnapshot> GetTraceQuota(CancellationToken token) =>
        traces.GetAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change Trace admission rates and burst limits.")]
    public async Task<LogQuotaSnapshot> UpdateTraceQuota(LogQuotaValues values, string version, CancellationToken token) =>
        await traces.UpdateAsync(values, version, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");
}
