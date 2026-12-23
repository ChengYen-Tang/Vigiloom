using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Services;
using ServiceDetailsDto = Vigiloom.Contracts.Services.ServiceDetails;

namespace Vigiloom.Infrastructure.Clients.Applications;

/// <summary>Queries the application observation service.</summary>
public sealed class ServiceQueries(HttpClient client)
{
    public Task<ServiceDetailsDto?> DetailAsync(Guid id, CancellationToken token) =>
        GetAsync<ServiceDetailsDto>($"internal/v1/services/{id:D}", token);

    public Task<ServiceInstancePage?> InstancesAsync(Guid id, int page, CancellationToken token) =>
        GetAsync<ServiceInstancePage>($"internal/v1/services/{id:D}/instances?page={page}", token);

    public Task<ServiceHealthStatus?> StatusAsync(Guid id, CancellationToken token) =>
        GetAsync<ServiceHealthStatus>($"internal/v1/health/{id:D}/status", token);

    public Task<ServiceHealthHistory?> HistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString($"internal/v1/health/{id:D}/history", new Dictionary<string, string?>
        {
            ["from"] = from.ToString("O", CultureInfo.InvariantCulture), ["to"] = to.ToString("O", CultureInfo.InvariantCulture)
        });
        return GetAsync<ServiceHealthHistory>(path, token);
    }

    public Task<HealthObservationPage> ObservationsAsync(Guid id, int page, CancellationToken token) =>
        GetRequiredAsync<HealthObservationPage>($"internal/v1/services/{id:D}/health-observations?page={page}", token);

    public Task<HealthObservationPage> ObservationsAsync(Guid id, int page, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
        GetRequiredAsync<HealthObservationPage>(QueryHelpers.AddQueryString($"internal/v1/services/{id:D}/health-observations?page={page}",
            new Dictionary<string, string?> { ["from"] = from.ToString("O", CultureInfo.InvariantCulture), ["to"] = to.ToString("O", CultureInfo.InvariantCulture) }), token);

    public Task<ServiceHttpMetrics> MetricsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
        GetRequiredAsync<ServiceHttpMetrics>(QueryHelpers.AddQueryString($"internal/v1/services/{id:D}/http-metrics", new Dictionary<string, string?>
        { ["from"] = from.ToString("O", CultureInfo.InvariantCulture), ["to"] = to.ToString("O", CultureInfo.InvariantCulture) }), token);
    public Task<ServiceHttpMetrics> MetricsAsync(Guid id, CancellationToken token) =>
        GetRequiredAsync<ServiceHttpMetrics>($"internal/v1/services/{id:D}/http-metrics", token);

    public Task<ServiceEvidencePage<ServiceLogEvidence>> LogsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, int page, string? traceId, CancellationToken token, Guid? instanceId = null) =>
        GetRequiredAsync<ServiceEvidencePage<ServiceLogEvidence>>(EvidencePath(id, "logs", from, to, page, traceId, instanceId), token);

    public Task<ServiceEvidencePage<ServiceTraceEvidence>> TracesAsync(Guid id, DateTimeOffset from, DateTimeOffset to, int page, CancellationToken token, Guid? instanceId = null, string? traceId = null) =>
        GetRequiredAsync<ServiceEvidencePage<ServiceTraceEvidence>>(EvidencePath(id, "traces", from, to, page, traceId, instanceId), token);

    public Task<ServiceEvidencePage<ServiceIncidentEvidence>> IncidentEvidenceAsync(Guid id, DateTimeOffset from, DateTimeOffset to, int page, CancellationToken token) =>
        GetRequiredAsync<ServiceEvidencePage<ServiceIncidentEvidence>>(EvidencePath(id, "incident-evidence", from, to, page, null), token);

    private static string EvidencePath(Guid id, string type, DateTimeOffset from, DateTimeOffset to, int page, string? traceId, Guid? instanceId = null) =>
        QueryHelpers.AddQueryString($"internal/v1/services/{id:D}/{type}", new Dictionary<string, string?>
        {
            ["from"] = from.ToString("O", CultureInfo.InvariantCulture), ["to"] = to.ToString("O", CultureInfo.InvariantCulture),
            ["page"] = page.ToString(CultureInfo.InvariantCulture), ["traceId"] = traceId, ["instanceId"] = instanceId?.ToString("D")
        });

    private async Task<T> GetRequiredAsync<T>(string path, CancellationToken token) =>
        await GetAsync<T>(path, token) ?? throw new InvalidOperationException("Observation service returned no data.");

    private async Task<T?> GetAsync<T>(string path, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return default;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Observation service returned an empty health response.");
    }
}
