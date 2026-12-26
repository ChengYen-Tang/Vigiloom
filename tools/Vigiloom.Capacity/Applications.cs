using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Capacity;

internal sealed class Applications(string connection, int count, MetricTraffic? traffic)
{
    private readonly PooledDbContextFactory<ServiceObservabilityDbContext> contexts = new(
        new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(connection,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options);
    private readonly DateTimeOffset origin = DateTimeOffset.UtcNow.AddMinutes(-2);
    private readonly Guid[] serviceIds = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).ToArray();
    private ScopeMetrics? lastExport;
    private const int Routes = 8;

    public async Task InitializeAsync(CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);
        db.Services.AddRange(serviceIds.Select((id, i) => MonitoredService.FromResource(id, false, $"orders-{i}", "prod", $"Orders-{i}", origin.AddDays(-1))));
        await db.SaveChangesAsync(token);
    }

    public Task RunAsync(int round, CancellationToken token, Schedule? schedule = null)
    {
        ulong requests = (ulong)round + 1;
        DateTimeOffset first = schedule is null ? origin : schedule.Start.AddSeconds(-Schedule.Seconds);
        ulong start = (ulong)(first - DateTimeOffset.UnixEpoch).Ticks * 100;
        ResourceMetrics resource = new() { Resource = new() };
        ScopeMetrics scope = new() { Scope = new() { Name = "http" } };
        Metric metric = new() { Name = "http.server.request.duration", Unit = "s",
            Histogram = new() { AggregationTemporality = AggregationTemporality.Cumulative } };
        MetricIngestion.MetricValue[] points = new MetricIngestion.MetricValue[Routes];
        ulong step = schedule is null ? 1UL : Schedule.Seconds;
        for (int i = 0; i < Routes; ++i)
        {
            HistogramDataPoint point = new() { StartTimeUnixNano = start, TimeUnixNano = start + requests * step * 1_000_000_000,
                Count = requests, Sum = requests };
            point.Attributes.Add(new KeyValue { Key = "http.route", Value = new() { StringValue = $"/v{i}" } });
            point.ExplicitBounds.Add(2);
            point.BucketCounts.Add([requests, 0]);
            if (traffic is not null) metric.Histogram.DataPoints.Add(point);
            points[i] = new(point, point.TimeUnixNano, start);
        }
        if (traffic is not null)
        {
            scope.Metrics.Add(metric);
            lastExport = scope;
            return Burst.RunAsync("application", count, 8, (index, ct) => traffic.SendAsync(index, scope, ct), token, schedule, round);
        }
        return Burst.RunAsync("application", count, 8, async (index, ct) =>
        {
            Guid id = serviceIds[index];
            await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(ct);
            await new StabilityMetricWriter(db).RecordAsync(id, id, null, resource, scope, new(3, metric, points), DateTimeOffset.UtcNow, new(), ct);
            await db.SaveChangesAsync(ct);
        }, token, schedule, round);
    }

    public async Task VerifyAsync(int round, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        HashSet<Guid> expected = serviceIds.ToHashSet();
        Guid[] cursors = await db.StabilityMetricCursors.GroupBy(item => item.ServiceId)
            .Where(group => group.Count() == Routes).Select(group => group.Key).ToArrayAsync(token);
        if (!expected.SetEquals(cursors))
            throw new InvalidOperationException("Unexpected per-service cursor count.");
        int requests = Routes * (round + 1);
        Guid[] aggregates = await db.StabilityMetrics.GroupBy(item => item.ServiceId)
            .Where(group => group.Sum(x => x.Requests) == requests && group.Sum(x => x.Seconds) == requests)
            .Select(group => group.Key).ToArrayAsync(token);
        if (!expected.SetEquals(aggregates))
            throw new InvalidOperationException("Unexpected service request aggregate.");
        if (traffic is not null) await traffic.VerifyAsync(serviceIds, round + 1, lastExport!, token);
    }
}
