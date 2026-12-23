using System.Net.Http.Json;
using Vigiloom.Contracts.Network;

namespace Vigiloom.Infrastructure.Clients.Network;

public sealed class RemotePingHistory(HttpClient client)
{
    public async Task<PingHistoryPage?> QueryAsync(PingHistoryQuery query, bool published, CancellationToken token)
    {
        string path = published ? "internal/v1/public-ping/history" : "internal/v1/ping/history";
        using HttpResponseMessage response = await client.PostAsJsonAsync(path, query, token);
        if (published && response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PingHistoryPage>(cancellationToken: token)
            ?? throw new InvalidOperationException("Network service returned empty Ping history.");
    }
}
