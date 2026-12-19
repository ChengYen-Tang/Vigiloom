using Microsoft.AspNetCore.Components.Authorization;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Authentication;
using ServiceDetailsDto = Vigiloom.Contracts.Services.ServiceDetails;

namespace Vigiloom.Web.ServiceDetails;

internal sealed class ApplicationWorkspaceReader(AuthenticationStateProvider authentication, WorkspaceIdentityService identities,
    ServiceQueries services, TimeProvider clock)
{
    internal async Task<ApplicationWorkspaceData?> ReadAsync(Guid id, string tab, int page, long? fromUnix, long? toUnix,
        CancellationToken token, Guid? instanceId = null, string? traceId = null, int instancePage = 1, bool showChecks = false)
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
                DateTimeOffset until = clock.GetUtcNow();
                DateTimeOffset from = until.AddMinutes(-30);
                if (fromUnix is >= -62135596800 and <= 253402300799 && toUnix is >= -62135596800 and <= 253402300799 &&
                    toUnix > fromUnix && toUnix - fromUnix <= 31 * 24 * 60 * 60)
                {
                    from = DateTimeOffset.FromUnixTimeSeconds(fromUnix.Value);
                    until = DateTimeOffset.FromUnixTimeSeconds(toUnix.Value);
                }
                Task<ServiceInstancePage?> choices = services.InstancesAsync(id, instancePage, token);
                Task<ServiceHttpMetrics> evidenceMetrics = services.MetricsAsync(id, from, until, token);
                Task<ServiceEvidencePage<ServiceLogEvidence>> logs = services.LogsAsync(id, from, until, page, traceId, token, instanceId);
                Task<ServiceEvidencePage<ServiceTraceEvidence>> traces = services.TracesAsync(id, from, until, page, token, instanceId, traceId);
                await Task.WhenAll(health, evidenceMetrics, logs, traces, choices);
                return new(detail, await health) { Instances = await choices, Metrics = await evidenceMetrics, From = from, Until = until, Logs = await logs, Traces = await traces };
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
