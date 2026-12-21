using System.Net.Http.Json;
using System.Net;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.LogAdmission;
using QuotaContract = Vigiloom.Contracts.Operations.LogQuotaSettings;

namespace Vigiloom.Infrastructure.Clients.Platform;

public sealed class LogQuotaReader(HttpClient client)
{
    public async Task<QuotaContract> GetAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<QuotaContract>("internal/v1/log-quota", token)
            ?? throw new InvalidOperationException("Operations returned an empty log quota.");

    public async Task<LogQuotaSnapshot> GetSnapshotAsync(CancellationToken token)
    {
        QuotaContract value = await GetAsync(token);
        return new(new(value.SourceRate, value.SourceBurst, value.GlobalRate, value.GlobalBurst), value.Version);
    }

    public async Task<LogQuotaSnapshot?> UpdateAsync(LogQuotaValues values, string version, Guid actor, CancellationToken token)
    {
        QuotaContract input = new(values.SourceRate, values.SourceBurst, values.GlobalRate, values.GlobalBurst, version);
        using HttpResponseMessage response = await client.PutAsJsonAsync("internal/v1/log-quota", new LogQuotaUpdate(input, actor), token);
        if (response.StatusCode == HttpStatusCode.Conflict) return null;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid log quota policy.");
        response.EnsureSuccessStatusCode();
        QuotaContract result = await response.Content.ReadFromJsonAsync<QuotaContract>(cancellationToken: token)
            ?? throw new InvalidOperationException("Operations returned an empty log quota result.");
        return new(new(result.SourceRate, result.SourceBurst, result.GlobalRate, result.GlobalBurst), result.Version);
    }
}
