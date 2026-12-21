using System.Net.Http.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Overview;

public class SourceDirectory(HttpClient client)
{

    protected HttpClient Client { get; } = client;

    public Task<IReadOnlyList<ServiceSourceSummary>> ListAsync(int page, CancellationToken token) =>
        ListRemoteAsync(page, token);
    private async Task<IReadOnlyList<ServiceSourceSummary>> ListRemoteAsync(int page, CancellationToken token) =>
        await Client.GetFromJsonAsync<ServiceSourceSummary[]>($"internal/v1/observation-sources?page={page}", token)
        ?? throw new InvalidOperationException("Observation service returned an empty source list.");

    public async Task<IReadOnlyList<ServiceSourceSummary>> ActiveAsync(CancellationToken token)
    {
        List<ServiceSourceSummary> active = [];
        for (int page = 1; page <= 200; page++)
        {
            IReadOnlyList<ServiceSourceSummary> batch = await ListAsync(page, token);
            active.AddRange(batch.Where(item => !item.RevokedAt.HasValue));
            if (batch.Count < 50) break;
        }
        return active;
    }

}
