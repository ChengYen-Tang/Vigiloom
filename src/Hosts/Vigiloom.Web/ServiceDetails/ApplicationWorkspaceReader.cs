using Vigiloom.Infrastructure.Clients.Applications;
using Microsoft.AspNetCore.Components.Authorization;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Authentication;
using ServiceDetailsDto = Vigiloom.Contracts.Services.ServiceDetails;

namespace Vigiloom.Web.ServiceDetails;

internal sealed class ApplicationWorkspaceReader(AuthenticationStateProvider authentication, WorkspaceIdentityService identities,
    ServiceQueries services, TimeProvider clock, ILogger<ApplicationWorkspaceReader> logger)
{
    internal async Task<ApplicationWorkspaceData?> ReadAsync(Guid id, string tab, int page, long? fromUnix, long? toUnix,
        CancellationToken token, Guid? instanceId = null, string? traceId = null, int instancePage = 1, bool showChecks = false, int logPage = 1)
    {
        AuthenticationState state = await authentication.GetCurrentStateAsync();
        if (!SessionLifetime.IsCurrent(state.User) || await identities.GetAsync(state.User, token) is null)
            throw new UnauthorizedAccessException();

        ServiceDetailsDto? detail = await services.DetailAsync(id, token);
        if (detail is null) return null;

        Task<ServiceHealthStatus?> health = services.StatusAsync(id, token);
        switch (tab)
        {
            case "instances":
                Task<ServiceInstancePage?> instances = services.InstancesAsync(id, page, token);
                await Task.WhenAll(health, instances);
                return new(detail, await health) { Instances = await instances };
            case "events":
                DateTimeOffset until = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
                DateTimeOffset from = until.AddMinutes(-30);
                if (fromUnix is >= -62135596800 and <= 253402300799 && toUnix is >= -62135596800 and <= 253402300799 &&
                    toUnix > fromUnix && toUnix - fromUnix <= 31 * 24 * 60 * 60)
                {
                    from = DateTimeOffset.FromUnixTimeSeconds(fromUnix.Value);
                    until = DateTimeOffset.FromUnixTimeSeconds(toUnix.Value);
                }
                Task<ServiceHealthStatus?> status = ReadEvidenceAsync(health, id, "health", token);
                Task<ServiceInstancePage?> choices = ReadEvidenceAsync(services.InstancesAsync(id, instancePage, token), id, "instances", token);
                Task<ServiceHttpMetrics?> evidenceMetrics = ReadEvidenceAsync(services.MetricsAsync(id, from, until, token), id, "HTTP", token);
                Task<ServiceEvidencePage<ServiceLogEvidence>?> logs = ReadEvidenceAsync(
                    services.LogsAsync(id, from, until, logPage, traceId, token, instanceId), id, "logs", token);
                Task<ServiceEvidencePage<ServiceTraceEvidence>?> traces = ReadEvidenceAsync(
                    services.TracesAsync(id, from, until, page, token, instanceId, traceId), id, "traces", token);
                await Task.WhenAll(status, evidenceMetrics, logs, traces, choices);
                return new(detail, await status) { Instances = await choices, Metrics = await evidenceMetrics, From = from, Until = until, Logs = await logs, Traces = await traces };
            default:
                // Health history rejects windows ahead of SQL Server's clock.
                DateTimeOffset healthEnd = detail.ServerTime;
                DateTimeOffset healthStart = healthEnd.AddMinutes(-30);
                Task<ServiceHttpMetrics> metrics = services.MetricsAsync(id, healthStart, healthEnd, token);
                Task<ServiceHealthHistory?> history = services.HistoryAsync(id, healthStart, healthEnd, token);
                Task<HealthObservationPage>? probes = showChecks ? services.ObservationsAsync(id, page, token) : null;
                await Task.WhenAll(health, metrics, history, probes ?? Task.CompletedTask);
                return new(detail, await health) { Metrics = await metrics, History = await history, Probes = probes is null ? null : await probes };
        }
    }

    private async Task<T?> ReadEvidenceAsync<T>(Task<T> query, Guid serviceId, string section, CancellationToken token) where T : class?
    {
        try
        {
            return await query;
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
            exception is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Failed to load {Section} for application {ServiceId}", section, serviceId);
            return null;
        }
    }
}

public sealed record ApplicationWorkspaceData(ServiceDetailsDto Detail, ServiceHealthStatus? Health)
{
    internal DateTimeOffset? LatestTelemetry => new[] { Detail.LastLogReceivedAt, Detail.LastMetricReceivedAt, Detail.LastTraceReceivedAt }.Max();
    internal bool HasHttpMetrics => Metrics is { RequestCount: not null } or { ErrorRatio: not null } or { P95Milliseconds: not null };
    internal ServiceInstancePage? Instances { get; init; }
    internal DateTimeOffset? From { get; init; }
    internal HealthObservationPage? Probes { get; init; }
    internal DateTimeOffset? Until { get; init; }
    internal ServiceEvidencePage<ServiceLogEvidence>? Logs { get; init; }
    internal ServiceEvidencePage<ServiceTraceEvidence>? Traces { get; init; }
    internal ServiceHttpMetrics? Metrics { get; init; }
    internal ServiceHealthHistory? History { get; init; }
}
