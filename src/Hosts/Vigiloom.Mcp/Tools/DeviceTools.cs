using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Clients.Resources;

namespace Vigiloom.Mcp.Tools;

internal sealed class DeviceTools(RemoteDeviceManagement devices, IGroupManagement groups, IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true), Description("Find monitored devices by name or address. Pages start at 1. Set archived to list archived devices.")]
    public Task<DevicePage> ListDevices(CancellationToken token, string? search = null, Guid? groupId = null, bool archived = false,
        int page = 1, string? sort = null, bool descending = false, bool excludeSelf = false) =>
        devices.ListAsync(search, sort, descending, archived, page, token, groupId, excludeSelf);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true), Description("Read a device, its addresses, adapter selection and version for editing.")]
    public async Task<DeviceDetails> GetDevice(Guid id, CancellationToken token) =>
        await devices.GetAsync(id, token) ?? throw new ModelContextProtocol.McpException("Device not found.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true), Description("List the groups a device belongs to.")]
    public Task<DeviceGroupPage> ListDeviceGroups(Guid id, CancellationToken token, int page = 1) => groups.ListForDeviceAsync(id, page, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true), Description("Register a device for monitoring, optionally adding it to groups.")]
    public Task<DeviceResult> CreateDevice(DeviceInput input, CancellationToken token) => devices.CreateAsync(input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true), Description("Replace device settings. Read the device first and preserve unchanged values and its current version.")]
    public Task<DeviceResult> UpdateDevice(Guid id, DeviceInput input, CancellationToken token) => devices.UpdateAsync(id, input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true), Description("Archive a device or restore it with archive=false. Supply the current version.")]
    public Task<DeviceResult> SetDeviceArchived(Guid id, bool archive, string version, CancellationToken token) =>
        devices.SetArchivedAsync(id, archive, version, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true), Description("Permanently delete this device and its monitoring history. Confirm with the user first. Supply the current version.")]
    public async Task<DeviceResult> DeleteDevice(Guid id, string version, CancellationToken token) =>
        new(await devices.DeleteAsync(id, version, http.ActorId(), token));
}
