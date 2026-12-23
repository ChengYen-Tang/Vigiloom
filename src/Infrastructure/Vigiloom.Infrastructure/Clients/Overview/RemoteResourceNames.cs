using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Infrastructure.Clients.Overview;

public sealed class RemoteResourceNames(HttpClient client, ILogger<RemoteResourceNames> logger)
{
    public async Task<ResourceNames> ReadMonitoringAsync(Guid? group, HashSet<Guid> devices, HashSet<Guid> services, CancellationToken token)
    {
        ResourceNames names = new([], []);
        string path = "internal/v1/resource-names/monitoring" + (group.HasValue ? $"?groupId={group:D}" : "");
        IEnumerable<(Guid Id, bool Device)> resources = devices.Select(id => (id, true)).Concat(services.Select(id => (id, false)));
        foreach ((Guid Id, bool Device)[] batch in resources.Chunk(ResourceNameQuery.MonitoringBatchSize))
        {
            ResourceNameQuery query = new(batch.Where(x => x.Device).Select(x => x.Id).ToArray(),
                batch.Where(x => !x.Device).Select(x => x.Id).ToArray());
            using HttpResponseMessage response = await client.PostAsJsonAsync(path, query, token);
            response.EnsureSuccessStatusCode();
            ResourceNames result = await response.Content.ReadFromJsonAsync<ResourceNames>(token)
                ?? throw new InvalidOperationException("Missing monitored resource names.");
            foreach ((Guid id, string name) in result.Devices) names.Devices.Add(id, name);
            foreach ((Guid id, string name) in result.Services) names.Services.Add(id, name);
        }
        return names;
    }

    public async Task<ResourceNames> ReadAsync(IEnumerable<(Guid Id, string Kind)> resources, CancellationToken token)
    {
        HashSet<Guid> devices = [];
        HashSet<Guid> services = [];
        foreach ((Guid id, string kind) in resources)
        {
            if (kind == "device") devices.Add(id);
            if (kind == "service") services.Add(id);
        }
        if (devices.Count + services.Count == 0 || client.BaseAddress is null) return new([], []);
        try
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/resource-names",
                new ResourceNameQuery([.. devices], [.. services]), token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<ResourceNames>(token) ?? new([], []);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            logger.LogWarning(error, "Resource names unavailable for the current page.");
            return new([], []);
        }
    }
}
