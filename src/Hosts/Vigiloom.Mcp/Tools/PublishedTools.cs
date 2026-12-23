using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Mcp.Tools;

internal sealed class PublishedTools(IHttpClientFactory clients)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Read five-minute averages across publicly visible devices, as in group trends. Use 1 or 24 hours.")]
    public Task<PublicDeviceHistory> GetGroupLatency(CancellationToken token, Guid? groupId = null, int hours = 24) =>
        ReadAsync<PublicDeviceHistory>($"internal/v1/trends/group-latency?hours={hours}" + (groupId is null ? "" : $"&groupId={groupId:D}"), token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Read public counts as an anonymous visitor would see them. Omit groupId for all public groups.")]
    public Task<PublicStatusSummary> GetPublishedSummary(CancellationToken token, Guid? groupId = null) =>
        ReadAsync<PublicStatusSummary>($"api/v1/public/{Group(groupId)}summary", token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Find publicly visible groups.")]
    public Task<PublicPage<PublicGroup>> ListPublishedGroups(CancellationToken token, string? search = null, int page = 1) =>
        ReadAsync<PublicPage<PublicGroup>>($"api/v1/public/groups{Query(search, page)}", token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("List public devices and their visible Ping status.")]
    public Task<PublicPage<PublicDevice>> ListPublishedDevices(CancellationToken token, Guid? groupId = null, string? search = null, int page = 1) =>
        ReadAsync<PublicPage<PublicDevice>>($"api/v1/public/{Group(groupId)}devices{Query(search, page)}", token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("List public applications and their visible health status.")]
    public Task<PublicPage<PublicService>> ListPublishedApplications(CancellationToken token, Guid? groupId = null, string? search = null, int page = 1) =>
        ReadAsync<PublicPage<PublicService>>($"api/v1/public/{Group(groupId)}services{Query(search, page)}", token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Read published device latency over up to seven days in UTC.")]
    public Task<PublicDeviceHistory> GetPublishedLatency(Guid deviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
        ReadAsync<PublicDeviceHistory>($"api/v1/public/devices/{deviceId:D}/history{Range(from, to)}", token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Read published daily application health for up to 90 days in UTC.")]
    public Task<PublicServiceHistory> GetPublishedHealth(Guid serviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
        ReadAsync<PublicServiceHistory>($"api/v1/public/services/{serviceId:D}/history{Range(from, to)}", token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Read published health intervals for one UTC day or less.")]
    public Task<PublicServiceHealthPeriods> GetPublishedHealthPeriods(Guid serviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
        ReadAsync<PublicServiceHealthPeriods>($"api/v1/public/services/{serviceId:D}/history/periods{Range(from, to)}", token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Preview the device latency history eligible for publication.")]
    public Task<PublicDeviceHistory> PreviewPublishedLatency(Guid deviceId, CancellationToken token) =>
        ReadAsync<PublicDeviceHistory>($"internal/v1/trends/devices/{deviceId:D}/history-preview", token);

    private async Task<T> ReadAsync<T>(string path, CancellationToken token)
    {
        using HttpClient web = clients.CreateClient("web");
        return await web.GetFromJsonAsync<T>(path, token) ?? throw new McpException("Public status unavailable.");
    }

    private static string Group(Guid? id) => id.HasValue ? $"groups/{id:D}/" : "";
    private static string Query(string? search, int page) => $"?page={page}&search={Uri.EscapeDataString(search ?? "")}";
    private static string Range(DateTimeOffset from, DateTimeOffset to) =>
        $"?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
}
