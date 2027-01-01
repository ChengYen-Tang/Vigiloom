using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Infrastructure.Clients.Overview;

public sealed class PublicObservationClient(HttpClient client)
{
    public async Task<ServiceSummary> SummaryAsync(MonitoringChangeQuery query, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/health/overview", query, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(await HealthChangesAsync(query, token), null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ServiceSummary>(token) ?? throw new InvalidOperationException("Missing health summary.");
    }

    private async Task<MonitoringChange[]> HealthChangesAsync(MonitoringChangeQuery query, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/health/changes", query, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<MonitoringChange[]>(token) ?? throw new InvalidOperationException("Missing service changes.");
    }

    public async Task<Dictionary<Guid, PublicObservationVersions>> VersionsAsync(Guid[] ids, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/public-observation/versions", ids, token);
        response.EnsureSuccessStatusCode();
        PublicObservationVersions[] rows = await response.Content.ReadFromJsonAsync<PublicObservationVersions[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("Missing observation versions.");
        return rows.ToDictionary(row => row.Id);
    }
    public async Task<IReadOnlyDictionary<Guid, PublicHealthOverview>> StatusesAsync(Guid[] ids, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/public-observation/statuses", ids, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Dictionary<Guid, PublicHealthOverview>>(cancellationToken: token)
            ?? throw new InvalidOperationException("Missing observation status.");
    }
    public async Task<IReadOnlyDictionary<Guid, ApplicationListSummary>> ApplicationSummaryAsync(Guid[] ids, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/application-list/summary", ids, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Dictionary<Guid, ApplicationListSummary>>(cancellationToken: token)
            ?? throw new InvalidOperationException("Missing application summary.");
    }

    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset?>> LatestTelemetryAsync(Guid[] ids, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/reception/latest-by-service", ids, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Dictionary<Guid, DateTimeOffset?>>(cancellationToken: token)
            ?? throw new InvalidOperationException("Missing latest telemetry times.");
    }

    public async Task<DateTimeOffset> TimeAsync(CancellationToken token) => await client.GetFromJsonAsync<DateTimeOffset>("internal/v1/public-observation/time", token);
    public async Task<ServiceHealthHistory?> HistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString($"internal/v1/health/{id:D}/history", new Dictionary<string, string?>
        { ["from"] = from.ToString("O", CultureInfo.InvariantCulture), ["to"] = to.ToString("O", CultureInfo.InvariantCulture) });
        using HttpResponseMessage response = await client.GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity) throw new HealthHistoryTooLargeException();
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) throw new HealthHistoryBusyException();
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ServiceHealthHistory>(cancellationToken: token)
            ?? throw new InvalidOperationException("Missing health history.");
    }
}
