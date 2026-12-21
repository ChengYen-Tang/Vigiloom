using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Management;

namespace Vigiloom.Mcp.Tools;

internal sealed class ApplicationManagementTools(IApplicationManagement applications,
    ApplicationRegistrationClient registration,
    InstanceManagement instances,
    IDeploymentLinks links,
    IHttpContextAccessor http)
{
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List registered applications including their versions and collection state.")]
    public async Task<Rows<ManagedServiceSummary>> ListApplications(CancellationToken token, int page = 1) =>
        new(await applications.ListServicesAsync(page, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the registered source, archived state and version.")]
    public async Task<ManagedServiceSummary> GetApplicationRegistration(Guid id, CancellationToken token) =>
        await applications.GetServiceAsync(id, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Register an application by service identity. Omit sourceId to create a dedicated source.")]
    public Task<RegisterApplicationResult> RegisterApplication(string serviceKey, string environment, string displayName, string serviceNamespace, CancellationToken token, Guid? sourceId = null) =>
        registration.RegisterAsync(new(sourceId, serviceKey, environment, displayName, serviceNamespace, http.ActorId()), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Switch to an unbound telemetry source. Existing history stays with the service.")]
    public async Task<Change<ApplicationStateChangeStatus>> RelinkApplication(Guid id, string version, Guid sourceId, CancellationToken token) =>
        new(await registration.RelinkAsync(id, version, sourceId, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Stop or resume telemetry collection.")]
    public async Task<Change<ApplicationStateChangeStatus>> SetApplicationStopped(Guid id, string version, bool stopped, CancellationToken token) =>
        new(await applications.SetStoppedAsync(id, version, stopped, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Archive or restore a registered application.")]
    public async Task<Change<ApplicationStateChangeStatus>> SetApplicationArchived(Guid id, string version, bool archived, CancellationToken token) =>
        new(await applications.SetArchivedAsync(id, version, archived, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the platform application instance policy.")]
    public Task<InstancePolicySnapshot> GetInstancePolicy(CancellationToken token) =>
        instances.GetPolicyAsync(token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change the application instance policy.")]
    public async Task<InstancePolicySnapshot> UpdateInstancePolicy(InstancePolicyInput input, CancellationToken token) =>
        await instances.UpdatePolicyAsync(input, http.ActorId(), token)
            ?? throw new McpException("Resource not found or changed. Read the current settings before retrying.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read instance management state and edit versions.")]
    public async Task<Rows<ServiceInstanceSummary>> ListManagedInstances(CancellationToken token, Guid serviceId, int page = 1) =>
        new(await instances.ListAsync(serviceId, page, token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Retire or restore a monitored application instance.")]
    public async Task<Change<InstanceChangeStatus>> SetInstanceRetired(Guid instanceId, string version, bool retired, CancellationToken token) =>
        new(await instances.SetRetiredAsync(instanceId, version, retired, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Permanently delete a monitored instance and its dedicated history. Confirm with the user first.")]
    public async Task<Change<InstanceChangeStatus>> DeleteApplicationInstance(Guid serviceId, Guid instanceId, string version, CancellationToken token) =>
        new(await instances.DeleteAsync(serviceId, instanceId, version, http.ActorId(), token));

    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List the devices linked to an application.")]
    public async Task<DeploymentLinkPage> ListDeploymentLinks(CancellationToken token, Guid serviceId, int page = 1) =>
        await links.ListAsync(serviceId, page, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Link an application deployment to a device.")]
    public Task<DeploymentLinkResult> CreateDeploymentLink(Guid serviceId, CreateDeploymentLink input, CancellationToken token) =>
        links.CreateAsync(serviceId, input, http.ActorId(), token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("End an application deployment link.")]
    public async Task<Change<DeploymentLinkStatus>> EndDeploymentLink(Guid serviceId, Guid linkId, EndDeploymentLink input, CancellationToken token) =>
        new(await links.EndAsync(serviceId, linkId, input, http.ActorId(), token));
}
