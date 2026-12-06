using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal sealed class ApplicationListReader(IDbContextFactory<ServiceObservabilityDbContext> contexts, HealthStatusReader health)
{
    public async Task<IReadOnlyDictionary<Guid, ApplicationListSummary>> ReadAsync(Guid[] ids, CancellationToken token)
    {
        IReadOnlyDictionary<Guid, HealthStatusReader.OverviewStatus> statuses = await health.ReadManyAsync(ids, token);
        if (statuses.Count == 0) return new Dictionary<Guid, ApplicationListSummary>();

        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] found = statuses.Keys.ToArray();
        Dictionary<Guid, int> activeInstances = await db.Instances.AsNoTracking()
            .Where(item => found.Contains(item.ServiceId) && item.RetiredAt == null)
            .GroupBy(item => item.ServiceId)
            .Select(group => new { Id = group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Id, group => group.Count, token);

        Dictionary<Guid, StabilityMetric> totals = [];
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        DateTimeOffset until = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60);
        DateTimeOffset from = until.AddHours(-1);
        await foreach (StabilityMetric row in db.StabilityMetrics.AsNoTracking()
            .Where(item => found.Contains(item.ServiceId) && !item.Daily && item.HasHttpData && item.Start >= from && item.Start < until)
            .AsAsyncEnumerable().WithCancellation(token))
        {
            if (!totals.TryGetValue(row.ServiceId, out StabilityMetric? total))
                totals.Add(row.ServiceId, total = new StabilityMetric());
            StabilityMetricRetention.Add(total, row);
        }

        return statuses.ToDictionary(item => item.Key, item =>
        {
            HealthStatusReader.OverviewStatus status = item.Value;
            StabilityMetric? total = totals.GetValueOrDefault(item.Key);
            double? errorRatio = total is { Requests: > 0 } && total.Requests == total.RequestsWithStatus
                ? (double)total.Errors / total.Requests : null;
            double? p95 = total is { Requests: > 0, Distribution: string distribution }
                ? JsonSerializer.Deserialize<MetricDistribution>(distribution)?.Percentile(total.Requests, 0.95) : null;
            return new ApplicationListSummary(new PublicHealthOverview(status.Status, status.LastEvaluatedAt,
                status.CollectionStopped, status.SourceRevoked), activeInstances.GetValueOrDefault(item.Key),
                status.InstanceStates?.Values.Count(value => value == ServiceHealthState.Healthy), errorRatio, p95, total?.Incomplete == true);
        });
    }
}
