using System.Net.Http.Json;
using Vigiloom.Contracts.Operations;
using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability;

internal sealed class ReceptionLogTimes(HttpClient client) : IReceptionLogTimes
{
    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetAsync(IReadOnlyList<Guid> serviceIds, CancellationToken token)
    {
        Dictionary<Guid, DateTimeOffset>? result = new();
        foreach (Guid[]? batch in serviceIds.Chunk(500))
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/application-logs/latest-by-service", batch, token);
            response.EnsureSuccessStatusCode();
            ApplicationLogLastReceived[] items = await response.Content.ReadFromJsonAsync<ApplicationLogLastReceived[]>(cancellationToken: token)
                ?? throw new InvalidOperationException("Operations returned an empty Log overview.");
            foreach (ApplicationLogLastReceived? item in items) result[item.ServiceId] = item.ReceivedAt;
        }
        return result;
    }
}
