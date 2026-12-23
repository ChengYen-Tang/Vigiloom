using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Management;

public interface IApplicationManagement
{
    Task<IReadOnlyList<ManagedServiceSummary>> ListServicesAsync(int page, CancellationToken token);
    Task<ManagedServiceSummary?> GetServiceAsync(Guid id, CancellationToken token);
    Task<ApplicationStateChangeStatus> DeleteAsync(Guid id, string version, Guid actor, CancellationToken token);
    Task<ApplicationStateChangeStatus> SetStoppedAsync(Guid id, string version, bool stopped, Guid actor, CancellationToken token);
    Task<ApplicationStateChangeStatus> SetArchivedAsync(Guid id, string version, bool archived, Guid actor, CancellationToken token);
}

public sealed class RemoteApplicationManagement(HttpClient client) : IApplicationManagement
{
    private const string Root = "internal/v1/application-services";
    public async Task<IReadOnlyList<ManagedServiceSummary>> ListServicesAsync(int page, CancellationToken token) =>
        await client.GetFromJsonAsync<ManagedServiceSummary[]>($"{Root}?page={page}", token) ?? throw new InvalidOperationException("Resource service returned an empty service list.");
    public async Task<ManagedServiceSummary?> GetServiceAsync(Guid id, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"{Root}/{id:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ManagedServiceSummary>(cancellationToken: token);
    }
    public Task<ApplicationStateChangeStatus> SetStoppedAsync(Guid id, string version, bool stopped, Guid actor, CancellationToken token) =>
        ChangeAsync(id, version, stopped ? "stop" : "resume", actor, token);
    public Task<ApplicationStateChangeStatus> SetArchivedAsync(Guid id, string version, bool archived, Guid actor, CancellationToken token) =>
        ChangeAsync(id, version, archived ? "archive" : "restore", actor, token);
    public Task<ApplicationStateChangeStatus> DeleteAsync(Guid id, string version, Guid actor, CancellationToken token) =>
        ChangeAsync(id, version, "delete", actor, token);
    private async Task<ApplicationStateChangeStatus> ChangeAsync(Guid id, string version, string action, Guid actor, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync($"{Root}/{id:D}/state", new ApplicationStateChange(version, action, actor), token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ApplicationStateChangeStatus>(cancellationToken: token);

    }
}
