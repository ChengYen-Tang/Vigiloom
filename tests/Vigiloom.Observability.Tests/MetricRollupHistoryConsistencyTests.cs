using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class MetricRollupHistoryConsistencyTests(TestContext context)
{
    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, true, true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ConcurrentChangeOrRecreationInvalidatesSeriesPage(bool snapshot, bool recreate, bool payload) =>
        Fixtures.ReusableServiceDatabase.ExecuteForReadModeAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-5);
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), start.AddDays(-1));
            MetricRollupWindow window = new()
            { ServiceId = service.Id, WindowStart = start, InputRevision = 1,
                ProjectedRevision = 1, ProjectionVersion = 1, ProjectedAt = now, IsComplete = true };
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                setup.Sources.Add(source); setup.Services.Add(service); setup.MetricRollupWindows.Add(window);
                await setup.SaveChangesAsync(token);
                setup.MetricRollupSeries.Add(new MetricRollupSeries { WindowRowId = window.RowId, ServiceId = service.Id,
                    IdentityHash = new byte[32], IdentityBytes = [1], Mode = MetricRollupMode.GaugeSnapshot,
                    ResultVersion = 1, InputCount = 1, ResultPayload = [1] });
                await setup.SaveChangesAsync(token);
            }
            string version = Convert.ToBase64String(window.Version);
            SeriesReadBarrier barrier = new();
            DbContextOptions<ServiceObservabilityDbContext> readOptions = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).AddInterceptors(barrier).Options;
            TelemetryHistory history = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(readOptions));
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            async Task<MetricRollupReadStatus> Read()
            {
                if (payload)
                {
                    MetricRollupPayloadQuery result = await history.MetricPayloadAsync(service.Id, start, version, 1, 0, null, cancellation.Token);
                    Assert.IsNull(result.Payload);
                    return result.Status;
                }
                MetricRollupSeriesQuery page = await history.MetricSeriesAsync(service.Id, start, version, 1, null, cancellation.Token);
                Assert.IsNull(page.Page);
                return page.Status;
            }
            Task<MetricRollupReadStatus> read = Read();
            try
            {
                await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                await using (ServiceObservabilityDbContext change = new(options))
                await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await change.Database.BeginTransactionAsync(token))
                {
                    if (recreate)
                    {
                        await change.MetricRollupWindows.Where(x => x.ServiceId == service.Id && x.WindowStart == start).ExecuteDeleteAsync(token);
                        change.MetricRollupWindows.Add(new MetricRollupWindow { ServiceId = service.Id, WindowStart = start, InputRevision = 1 });
                    }
                    else
                    {
                        MetricRollupWindow? current = await change.MetricRollupWindows.SingleAsync(x => x.ServiceId == service.Id && x.WindowStart == start, token);
                        current.InputRevision++;
                    }
                    await change.SaveChangesAsync(token);
                    await tx.CommitAsync(token);
                }
                barrier.Release.TrySetResult();
                MetricRollupReadStatus result = await read.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.AreEqual(MetricRollupReadStatus.Changed, result);
            }
            finally
            {
                barrier.Release.TrySetResult(); cancellation.Cancel();
                try { await read; } catch (OperationCanceledException) { }
            }
        }, snapshot, context.CancellationToken);

    private sealed class SeriesReadBarrier : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[service].[MetricRollupSeries]", StringComparison.Ordinal))
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
