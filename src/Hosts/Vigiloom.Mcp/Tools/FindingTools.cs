using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Vulnerabilities;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Infrastructure.Clients.Security;

namespace Vigiloom.Mcp.Tools;

internal sealed class FindingTools(VulnerabilityAccess vulnerabilities,
    BaselineAccess baselines,
    DetectionAccess detection,
    IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List known findings and assessment gaps for a device. Keep rankingVersion across pages.")]
    public async Task<CurrentVulnerabilityPage> ListVulnerabilities(CancellationToken token, Guid deviceId, int page = 1, string? search = null, int? state = null, int gapPage = 1, string? rankingVersion = null) =>
        await vulnerabilities.GetCurrentAsync(deviceId, page, search, state, token, gapPage, rankingVersion)
            ?? throw new McpException("No matching resource.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the history of one finding.")]
    public async Task<VulnerabilityHistoryPage> GetVulnerabilityHistory(CancellationToken token, Guid deviceId, Guid findingId, DateTimeOffset from, DateTimeOffset until, string? cursor = null) =>
        await vulnerabilities.GetHistoryAsync(deviceId, findingId, from, until, cursor, token)
            ?? throw new McpException("No matching resource.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read baseline assessment results.")]
    public async Task<DeviceBaselineView> GetDeviceBaseline(Guid deviceId, CancellationToken token) =>
        await baselines.GetAsync(deviceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Record an exception for one baseline revision.")]
    public async Task<ExceptionChange> RecordBaselineException(Guid deviceId, string sourceKey, Guid revisionId, string? reason, CancellationToken token) =>
        new(await baselines.RecordAsync(deviceId, sourceKey, revisionId, reason, http.ActorId(), token));

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Sigma detections for a device.")]
    public async Task<SigmaDetectionEventPage> ListSigmaEvents(CancellationToken token, Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor = null) =>
        await detection.GetEventsAsync(deviceId, from, until, cursor, token)
            ?? throw new McpException("No matching resource.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read Sigma detection gaps for a device.")]
    public async Task<SigmaDetectionGapPage> ListSigmaGaps(CancellationToken token, Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor = null) =>
        await detection.GetGapsAsync(deviceId, from, until, cursor, token)
            ?? throw new McpException("No matching resource.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read indicator matches for a device.")]
    public async Task<IocDetectionPage> ListIocDetections(CancellationToken token, Guid deviceId, DateTimeOffset from, DateTimeOffset until, int page = 1) =>
        await detection.GetIocAsync(deviceId, from, until, page, token)
            ?? throw new McpException("No matching resource.");
}

internal sealed record ExceptionChange(BaselineExceptionStatus Status);
