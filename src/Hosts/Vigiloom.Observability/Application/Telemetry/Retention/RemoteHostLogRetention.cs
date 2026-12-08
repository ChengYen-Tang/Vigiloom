using System.Data.Common;
using System.Net.Http.Json;
using Vigiloom.BuildingBlocks.Retention;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Observability.Application.Telemetry.Retention;

internal sealed class RemoteHostLogRetention(HttpClient client) : IHostLogRetention
{
    public Task<long> CountAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset now, int days, CancellationToken token) =>
        SendAsync<long>("count", new AuditRetentionRequest(Cutoff(now, days)), token);
    public Task<int> DeleteBatchAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset now, int days, int batchSize, CancellationToken token) =>
        SendAsync<int>("delete", new AuditRetentionRequest(Cutoff(now, days), batchSize), token);
    private static DateTimeOffset Cutoff(DateTimeOffset now, int days) => now - (TimeSpan.FromDays(days) > SigmaCorrelationLimits.RequiredRetention ? TimeSpan.FromDays(days) : SigmaCorrelationLimits.RequiredRetention);
    private async Task<T> SendAsync<T>(string action, AuditRetentionRequest request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/host-logs/retention/" + action, request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Operations returned an empty host log retention result.");
    }
}
