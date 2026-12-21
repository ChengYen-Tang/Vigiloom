using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Clients.Resources;

namespace Vigiloom.Mcp.Tools;

internal sealed class GroupTools(IGroupManagement groups, IServiceMembership services, IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true), Description("Find groups by name. Pages start at 1.")]
    public Task<GroupPage> ListGroups(CancellationToken token, string? search = null, int page = 1) => groups.ListAsync(search, page, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true), Description("Read group visibility, member counts, and version for edits.")]
    public async Task<GroupDetails> GetGroup(Guid id, CancellationToken token) =>
        await groups.GetAsync(id, token) ?? throw new ModelContextProtocol.McpException("Group not found.");

    [McpServerTool(ReadOnly = true, UseStructuredContent = true), Description("List devices in a group. Set member=false for candidates or omit the group ID to list ungrouped devices.")]
    public Task<GroupDevicePage> ListGroupDevices(CancellationToken token, Guid? groupId = null, string? search = null, bool member = true, int page = 1) =>
        groups.ListDevicesAsync(groupId, groupId is null, groupId.HasValue ? member : null, search, page, token);

    [McpServerTool(ReadOnly = true, UseStructuredContent = true), Description("List services in a group. Set member=false for candidates or omit the group ID for ungrouped services.")]
    public Task<GroupServicePage> ListGroupServices(CancellationToken token, Guid? groupId = null, string? search = null, bool member = true, int page = 1) =>
        services.ListAsync(groupId, groupId is null, groupId.HasValue ? member : null, search, page, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true), Description("Create a monitoring group.")]
    public Task<GroupResult> CreateGroup(GroupInput input, CancellationToken token) => groups.CreateAsync(input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true), Description("Edit a group including its public visibility. Supply the current version.")]
    public Task<GroupResult> UpdateGroup(Guid id, GroupInput input, CancellationToken token) => groups.UpdateAsync(id, input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true), Description("Add or remove devices in a group using its current version.")]
    public Task<GroupResult> ChangeGroupDevices(Guid id, GroupMembershipChange change, CancellationToken token) =>
        groups.ChangeMembersAsync(id, change, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true), Description("Add or remove application services in a group using its current version.")]
    public Task<GroupResult> ChangeGroupServices(Guid id, GroupMembershipChange change, CancellationToken token) =>
        services.ChangeAsync(id, change, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true), Description("Delete a group using its current version. Confirm with the user first. The Self group is protected.")]
    public Task<GroupResult> DeleteGroup(Guid id, string version, CancellationToken token) => groups.DeleteAsync(id, version, http.ActorId(), token);
}
