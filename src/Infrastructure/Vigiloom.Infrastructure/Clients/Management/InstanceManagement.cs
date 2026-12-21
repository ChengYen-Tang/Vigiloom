using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Management;

public sealed class InstanceManagement(HttpClient client)
{
    public Task<InstancePolicySnapshot> GetPolicyAsync(CancellationToken token) => RequiredAsync<InstancePolicySnapshot>("internal/v1/instance-admin/policy", token);
    public Task<InstancePolicySnapshot?> UpdatePolicyAsync(InstancePolicyInput input, Guid actor, CancellationToken token) => SendAsync<InstancePolicySnapshot>(HttpMethod.Put, "internal/v1/instance-admin/policy", new UpdateInstancePolicyCommand(input, actor), token);
    public async Task<IReadOnlyList<ServiceInstanceSummary>> ListAsync(Guid id, int page, CancellationToken token) => await RequiredAsync<ServiceInstanceSummary[]>($"internal/v1/instance-admin/services/{id:D}?page={page}", token);
    public async Task<IReadOnlyList<ServiceInstanceSummary>> GetInstancesAsync(Guid id, IReadOnlyCollection<Guid> ids, CancellationToken token) => await SendAsync<ServiceInstanceSummary[]>(HttpMethod.Post, $"internal/v1/instance-admin/services/{id:D}/lookup", ids, token) ?? throw new InvalidOperationException("Missing instances.");
    public async Task<InstanceChangeStatus> SetRetiredAsync(Guid id, string version, bool retired, Guid actor, CancellationToken token) => await SendAsync<InstanceChangeStatus>(HttpMethod.Post, $"internal/v1/instance-admin/{id:D}", new ChangeInstanceCommand(version, retired, actor), token);
    private async Task<T> RequiredAsync<T>(string path, CancellationToken token) => await client.GetFromJsonAsync<T>(path, token) ?? throw new InvalidOperationException("Missing instance data.");
    public async Task<InstanceChangeStatus> DeleteAsync(Guid serviceId, Guid instanceId, string version, Guid actorId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            $"internal/v1/instance-admin/services/{serviceId:D}/instances/{instanceId:D}/delete", new DeleteInstanceCommand(version, actorId), token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<InstanceChangeStatus>(cancellationToken: token);
    }
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object body, CancellationToken token)
    {
        using HttpRequestMessage request = new(method, path) { Content = JsonContent.Create(body) };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.Conflict) return default;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid instance configuration.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token);
    }
}
