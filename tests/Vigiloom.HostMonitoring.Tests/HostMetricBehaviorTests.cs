using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostMetricBehaviorTests(TestContext context)
{
    [TestMethod]
    public Task OverviewOnlyPairsMatchingLatestSamplesForRequestedRegistrations() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid device = Guid.CreateVersion7();
            Guid current = Guid.CreateVersion7();
            Guid previous = Guid.CreateVersion7();
            db.InboxStates.AddRange(new HostInboxState { Id = previous, DeviceId = device, DeviceGeneration = 1 },
                new HostInboxState { Id = current, DeviceId = device, DeviceGeneration = 2 });
            Add(previous, AgentMetricKind.CpuTotalPercent, 99, -1);
            Add(current, AgentMetricKind.CpuTotalPercent, 98, -80);
            Add(current, AgentMetricKind.CpuTotalPercent, 0, -2);
            Add(current, AgentMetricKind.CpuTotalPercent, 72, 0);
            Add(current, AgentMetricKind.MemoryTotalBytes, 100, -5);
            Add(current, AgentMetricKind.MemoryAvailableBytes, 30, -6);
            Add(current, AgentMetricKind.VolumeTotalBytes, 100, -5, "/a");
            Add(current, AgentMetricKind.VolumeAvailableBytes, 1, -5, "/a");
            Add(current, AgentMetricKind.VolumeTotalBytes, 200, -3, "/b");
            Add(current, AgentMetricKind.VolumeAvailableBytes, 80, -3, "/b");
            Add(current, AgentMetricKind.VolumeTotalBytes, 100, -3, "/c");
            Add(current, AgentMetricKind.VolumeAvailableBytes, 10, -3, "/c");
            await db.SaveChangesAsync(token);
            HostLoadReader reader = new(factory);
            Vigiloom.Contracts.Workspace.HostLoad row = (await reader.ReadAsync(new([current], now.AddHours(-1), now), token)).Single();
            Assert.AreEqual(device, row.DeviceId);
            Assert.AreEqual(0d, row.Cpu);
            Assert.IsNull(row.Memory);
            Assert.AreEqual(90d, row.Disk);
            Assert.AreEqual("/c", row.Volume);
            Assert.AreEqual(10d, row.FreeBytes);
            Assert.IsEmpty(await reader.ReadAsync(new([current], now.AddSeconds(-1), now), token));

            void Add(Guid agent, AgentMetricKind kind, double value, int seconds, string? mount = null) =>
                db.HostMetrics.Add(new HostMetric(agent, Guid.CreateVersion7(), 0,
                    new(Guid.CreateVersion7(), now.AddSeconds(seconds), kind, "system", mount, value), now));
        }, context.CancellationToken);

    [TestMethod]
    public Task MetricHistoryReadsRegistrationsWhileBatchStateIsLockedAfterUpgrade() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            await using HostMonitoringDbContext writer = await factory.CreateDbContextAsync(token);
            IMigrator migrator = writer.GetService<IMigrator>();
            await migrator.MigrateAsync("20261222142100_CompressLogIdentities", token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid device = Guid.CreateVersion7();
            Guid first = Guid.CreateVersion7();
            Guid current = Guid.CreateVersion7();
            for (int i = 0; i < 256; i++)
                writer.InboxStates.Add(new HostInboxState { Id = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7(), DeviceGeneration = 1 });
            AddSample(first, device, 1);
            AddSample(current, device, 2);
            AddSample(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            await writer.SaveChangesAsync(token);
            await migrator.MigrateAsync(null, token);
            string[] columns = await writer.Database.SqlQueryRaw<string>("""
                SELECT CONCAT(ic.key_ordinal, '/', ic.is_included_column, '/', COL_NAME(ic.object_id, ic.column_id)) AS [Value]
                FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                WHERE i.object_id = OBJECT_ID('agent.HostInboxStates') AND i.name = 'IX_HostInboxStates_DeviceId_DeviceGeneration'
                ORDER BY ic.index_column_id
                """).ToArrayAsync(token);
            Assert.AreSequenceEqual(new[] { "1/0/DeviceId", "2/0/DeviceGeneration", "0/1/Id" }, columns);

            await using IDbContextTransaction transaction = await writer.Database.BeginTransactionAsync(token);
            Assert.AreEqual(1, await writer.Database.ExecuteSqlAsync(
                $"UPDATE agent.HostInboxStates WITH (ROWLOCK) SET LastBatchReceivedAt = {now} WHERE Id = {current}", token));
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            HostMetricPage? page = await new HostMetricReader(factory, new FixedClock(now)).GetAsync(
                device, now.AddMinutes(-1), now, null, AgentMetricKind.CpuTotalPercent, timeout.Token);
            Assert.IsNotNull(page);
            Assert.HasCount(2, page.Items);
            Assert.Contains(first, page.Items.Select(item => item.AgentId));
            Assert.Contains(current, page.Items.Select(item => item.AgentId));
            await transaction.RollbackAsync(token);

            void AddSample(Guid agent, Guid owner, long generation)
            {
                writer.InboxStates.Add(new HostInboxState { Id = agent, DeviceId = owner, DeviceGeneration = generation });
                writer.HostMetrics.Add(new HostMetric(agent, Guid.CreateVersion7(), 0,
                    new(Guid.CreateVersion7(), now.AddSeconds(-1), AgentMetricKind.CpuTotalPercent, "cpu", null, 42), now));
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task MetricSettingsInheritAndOverridePlatformValues() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = Options(database.ConnectionString);
            HostMetricConfiguration settings = new(new PooledDbContextFactory<HostMonitoringDbContext>(options), TimeProvider.System);
            Guid device = Guid.CreateVersion7();
            Guid actor = Guid.CreateVersion7();
            AgentMetricSettingsView platform = await settings.GetAsync(null, token);
            AgentMetricSettingsView? updated = await settings.UpdateAsync(null, new(new(45, 90), platform.Version), actor, token);
            Assert.IsNotNull(updated);
            AgentMetricSettingsView inherited = await settings.GetAsync(device, token);
            Assert.AreEqual(updated.Effective, inherited.Effective);
            AgentMetricSettingsView? custom = await settings.UpdateAsync(device, new(new(null, 120), inherited.Version), actor, token);
            Assert.IsNotNull(custom);
            Assert.AreEqual(new AgentMetricSettings(45, 120), custom.Effective.Settings);
            Assert.IsNull(await settings.UpdateAsync(device, new(new(null, 180), inherited.Version), actor, token));
            AgentMetricSettingsView? cleared = await settings.UpdateAsync(device, new(new(null, null), custom.Version), actor, token);
            Assert.IsNotNull(cleared);
            Assert.AreEqual(updated.Effective.Settings, cleared.Effective.Settings);
        }, context.CancellationToken);

    [TestMethod]
    public Task MetricHistoryCombinesRollupsAndRawByAgentAndSource() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = Options(database.ConnectionString);
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            DateTimeOffset start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
            Guid device = Guid.CreateVersion7();
            Guid agent = Guid.CreateVersion7();
            Guid batch = Guid.CreateVersion7();
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                db.InboxStates.Add(new HostInboxState { Id = agent, DeviceId = device, DeviceGeneration = 1 });
                void Add(int ordinal, int minute, string source, double value, string? dimension = null) => db.HostMetrics.Add(new HostMetric(agent, batch, ordinal,
                    new(Guid.CreateVersion7(), start.AddMinutes(minute), AgentMetricKind.CpuCorePercent, source, dimension, value), start));
                Add(0, 1, "cpu", 10); Add(1, 2, "cpu", 20); Add(2, 6, "cpu", 30); Add(3, 6, "CPU", 99);
                Add(4, 6, "cpu ", 88); Add(5, 6, "cpu", 77, "");
                await db.SaveChangesAsync(token);
                string previous = (await db.Database.GetAppliedMigrationsAsync(token))
                    .Single(x => x.EndsWith("_HostUpdateReceipts", StringComparison.Ordinal));
                IMigrator migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(previous, token);
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('agent.HostMetrics') AND index_id > 0 AND data_compression_desc <> 'NONE'").SingleAsync(token));
                await migrator.MigrateAsync(null, token);
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('agent.HostMetrics') AND index_id > 0 AND data_compression_desc <> 'PAGE'").SingleAsync(token));
                Assert.IsFalse(await db.Database.SqlQueryRaw<bool>("""
                    SELECT [has_filter] AS [Value] FROM sys.indexes
                    WHERE [object_id] = OBJECT_ID('agent.HostMetrics') AND [name] = 'IX_HostMetrics_Retention'
                    """).SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('agent.HostMetricRollups') AND index_id > 0 AND data_compression_desc <> 'PAGE'").SingleAsync(token));
                Assert.AreEqual(6, await db.HostMetrics.CountAsync(token));
            }
            HostMetricMaintenance maintenance = new(factory, NullLogger<HostMetricMaintenance>.Instance);
            await maintenance.RollupAsync(token);
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                string? previous = (await db.Database.GetAppliedMigrationsAsync(token))
                    .Single(x => x.EndsWith("_CompressHostMetrics", StringComparison.Ordinal));
                IMigrator migrator = db.GetService<IMigrator>();
                int count = await db.HostMetricRollups.CountAsync(token);
                Assert.IsGreaterThan(0, count);
                await migrator.MigrateAsync(previous, token);
                await migrator.MigrateAsync(null, token);
                Assert.AreEqual(count, await db.HostMetricRollups.CountAsync(token));
                previous = (await db.Database.GetAppliedMigrationsAsync(token))
                    .Single(x => x.EndsWith("_CompressHostMetricRollups", StringComparison.Ordinal));
                await migrator.MigrateAsync(previous, token);
                Assert.AreEqual(2, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.computed_columns WHERE object_id = OBJECT_ID('agent.HostMetricRollups') AND name IN ('SourceBytes','DimensionBytes') AND is_persisted = 1").SingleAsync(token));
                await migrator.MigrateAsync(null, token);
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.computed_columns WHERE object_id = OBJECT_ID('agent.HostMetricRollups') AND name IN ('SourceBytes','DimensionBytes') AND is_persisted = 1").SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('agent.HostMetricRollups') AND index_id > 0 AND data_compression_desc <> 'PAGE'").SingleAsync(token));
                List<HostMetricRollup> series = await db.HostMetricRollups.AsNoTracking().ToListAsync(token);
                Assert.HasCount(count, series);
                Assert.Contains(x => x.Source == "CPU" && x.Dimension is null, series);
                Assert.Contains(x => x.Source == "cpu " && x.Dimension is null, series);
                Assert.Contains(x => x.Source == "cpu" && x.Dimension == "", series);
                Assert.Contains(x => x.Source == "cpu" && x.Dimension is null, series);
            }
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                db.HostMetrics.Add(new HostMetric(agent, batch, 6,
                    new(Guid.CreateVersion7(), start.AddMinutes(5).AddTicks(1), AgentMetricKind.CpuCorePercent, "cpu", null, 50), start));
                await db.SaveChangesAsync(token);
            }
            HostMetricAggregate? result = await new HostMetricReader(factory, new FixedClock(start.AddMinutes(10))).AggregateAsync(device, agent, start, start.AddMinutes(10),
                AgentMetricKind.CpuCorePercent, "cpu", null, 300, token);
            Assert.IsNotNull(result);
            Assert.HasCount(2, result.Buckets);
            Assert.AreEqual(15d, result.Buckets[0].Average);
            Assert.AreEqual(40d, result.Buckets[1].Average);
            Assert.AreEqual(2L, result.Buckets[1].Samples);

            DateTimeOffset cutoff = start.AddMinutes(2);
            await maintenance.RollupAsync(token);
            await maintenance.RollupAsync(token);
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                DateTimeOffset window = start.AddMinutes(5);
                byte[] sourceBytes = System.Text.Encoding.Unicode.GetBytes("cpu");
                HostMetricRollup merged = await db.HostMetricRollups.SingleAsync(rollup =>
                    rollup.AgentId == agent && rollup.WindowStart == window && rollup.Dimension == null &&
                    rollup.SourceBytes == sourceBytes, token);
                Assert.AreEqual(2L, merged.Count);
                Assert.AreEqual(start.AddMinutes(6), merged.LastOccurredAt);
                Assert.AreEqual(30d, merged.Minimum);
                Assert.AreEqual(50d, merged.Maximum);
                Assert.AreEqual(80d, merged.Sum, 1e-12);
                await db.HostMetrics.Where(x => x.OccurredAt < cutoff).ExecuteDeleteAsync(token);
            }
            HostMetricReader retainedHistory = new(factory, new FixedClock(cutoff.AddHours(24)));
            HostMetricAggregate? clipped = await retainedHistory.AggregateAsync(device, agent, start, start.AddMinutes(10),
                AgentMetricKind.CpuCorePercent, "cpu", null, 300, token);
            Assert.IsNotNull(clipped);
            Assert.HasCount(2, clipped.Buckets);
            Assert.AreEqual(20d, clipped.Buckets[0].Average);
            Assert.IsFalse(clipped.HasIncompleteBuckets);
        }, context.CancellationToken);

    [TestMethod]
    public Task PerformanceReadsMetricPagesAndLatestVolumeAndNetworkSnapshots() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            DateTimeOffset from = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset until = from.AddMinutes(5);
            Guid device = Guid.CreateVersion7();
            Guid firstAgent = Guid.CreateVersion7();
            Guid secondAgent = Guid.CreateVersion7();
            Guid otherAgent = Guid.CreateVersion7();
            Guid batch = Guid.CreateVersion7();
            AgentMetricKind[] kinds = [AgentMetricKind.CpuTotalPercent, AgentMetricKind.MemoryTotalBytes, AgentMetricKind.MemoryAvailableBytes];
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                db.InboxStates.AddRange(new HostInboxState { Id = firstAgent, DeviceId = device, DeviceGeneration = 1 },
                    new HostInboxState { Id = secondAgent, DeviceId = device, DeviceGeneration = 2 },
                    new HostInboxState { Id = otherAgent, DeviceId = Guid.CreateVersion7(), DeviceGeneration = 1 });
                for (int i = 0; i < 202; i++)
                    Add(i % 2 == 0 ? firstAgent : secondAgent, i, from.AddSeconds(i / 2), AgentMetricKind.CpuTotalPercent);
                for (int i = 1; i < kinds.Length; i++) Add(firstAgent, 202 + i, from, kinds[i]);
                Add(firstAgent, 210, until, AgentMetricKind.CpuTotalPercent);
                Add(firstAgent, 211, from, AgentMetricKind.CpuCorePercent);
                Add(otherAgent, 212, from.AddSeconds(290), AgentMetricKind.CpuTotalPercent);
                Add(firstAgent, 213, from, AgentMetricKind.VolumeTotalBytes, "/removed");
                Add(firstAgent, 214, from, AgentMetricKind.VolumeAvailableBytes, "/removed");
                Add(firstAgent, 620, from.AddMinutes(3), AgentMetricKind.NetworkSentBytesPerSecond, "eth0", "system.network");
                Add(otherAgent, 621, from.AddMinutes(4), AgentMetricKind.NetworkReceivedBytesPerSecond, "eth0", "system.network");
                Add(secondAgent, 622, from, AgentMetricKind.NetworkReceivedBytesPerSecond, "eth1", "system.network");
                Add(secondAgent, 623, from.AddMinutes(2), AgentMetricKind.NetworkReceivedBytesPerSecond, "eth0", "system.network");
                Add(secondAgent, 624, from.AddMinutes(2), AgentMetricKind.NetworkSentBytesPerSecond, "eth0", "system.network");
                Add(secondAgent, 625, from.AddMinutes(2), AgentMetricKind.NetworkReceivedErrorsPerSecond, "eth0", "system.network");
                Add(secondAgent, 626, from.AddMinutes(2), AgentMetricKind.NetworkSentErrorsPerSecond, "eth0", "system.network");
                Add(secondAgent, 627, from.AddMinutes(2), AgentMetricKind.NetworkSentBytesPerSecond, "eth1", "system.network");
                for (int i = 0; i < 201; i++)
                {
                    Add(secondAgent, 215 + i * 2, from.AddMinutes(1), AgentMetricKind.VolumeAvailableBytes, $"/disk{i}");
                    Add(secondAgent, 216 + i * 2, from.AddMinutes(1), AgentMetricKind.VolumeTotalBytes, $"/disk{i}");
                }
                await db.SaveChangesAsync(token);

                void Add(Guid agent, int ordinal, DateTimeOffset at, AgentMetricKind kind, string? dimension = null, string source = "perf") => db.HostMetrics.Add(new HostMetric(agent, batch, ordinal,
                    new(Guid.CreateVersion7(), at, kind, source, dimension, ordinal), until));
            }

            HostMetricReader reader = new(factory, new FixedClock(until));
            HostMetricValue[] samples = await reader.GetPerformanceAsync(device, from, until, token);
            Assert.AreSequenceEqual(new double[] { 623, 624, 625, 626, 627 },
                samples.Where(sample => sample.Source == "system.network").Select(sample => sample.Value).Order());
            foreach (AgentMetricKind kind in new[] { AgentMetricKind.VolumeTotalBytes, AgentMetricKind.VolumeAvailableBytes })
                Assert.AreSequenceEqual(Enumerable.Range(0, 201).Select(i => $"/disk{i}").Order(StringComparer.Ordinal),
                    samples.Where(sample => sample.Kind == kind).Select(sample => sample.Dimension).Order(StringComparer.Ordinal));
            foreach (AgentMetricKind kind in kinds)
            {
                HostMetricPage? page = await reader.GetAsync(device, from, until, null, kind, token);
                Assert.IsNotNull(page);
                Assert.AreSequenceEqual(page.Items, samples.Where(sample => sample.Kind == kind));
            }
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RollupSkipsAnUncommittedSampleAcrossBatchesThenCountsItOnce(bool snapshot) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await ReadCommittedSnapshot.ConfigureAsync(database, snapshot, token);
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            DateTimeOffset time = new(2026, 11, 1, 0, 1, 0, TimeSpan.Zero);
            Guid agent = Guid.CreateVersion7();
            Guid batch = Guid.CreateVersion7();
            int count = HostMetricRollupCore.BatchSize * 2 + 1;
            for (int i = 0; i < count; i++)
                db.HostMetrics.Add(new HostMetric(agent, batch, i,
                    new(Guid.CreateVersion7(), time.AddMilliseconds(i), AgentMetricKind.CpuTotalPercent, "cpu", null, 1), time));
            await db.SaveChangesAsync(token);
            HostMetricMaintenance jobs = new(factory, NullLogger<HostMetricMaintenance>.Instance);
            await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                await db.Database.ExecuteSqlRawAsync("""
                    UPDATE agent.HostMetrics WITH (ROWLOCK) SET Aggregated = 1
                    WHERE RowId = (SELECT MIN(RowId) FROM agent.HostMetrics)
                    """, token);
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await jobs.RollupAsync(deadline.Token);
                await transaction.RollbackAsync(token);
            }

            Assert.AreEqual(1, await db.HostMetrics.CountAsync(metric => !metric.Aggregated, token));
            Assert.AreEqual(count - 1L, await db.HostMetricRollups.SumAsync(bucket => bucket.Count, token));
            await jobs.RollupAsync(token);
            await jobs.RollupAsync(token);
            Assert.IsFalse(await db.HostMetrics.AnyAsync(metric => !metric.Aggregated, token));
            HostMetricRollup result = await db.HostMetricRollups.SingleAsync(token);
            Assert.AreEqual((long)count, result.Count);
            Assert.AreEqual((double)count, result.Sum);
            Assert.AreEqual(time.AddMilliseconds(count - 1), result.LastOccurredAt);
        }, context.CancellationToken);

    [TestMethod]
    public Task RollupFailureDoesNotMarkRawSamplesAggregated() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            await using HostMonitoringDbContext db = await factory.CreateDbContextAsync(token);
            DateTimeOffset now = new(2026, 11, 1, 0, 1, 0, TimeSpan.Zero);
            Guid agent = Guid.CreateVersion7();
            Guid batch = Guid.CreateVersion7();
            db.HostMetrics.AddRange(
                new HostMetric(agent, batch, 0, new(Guid.CreateVersion7(), now, AgentMetricKind.CpuTotalPercent, "cpu", null, 10), now),
                new HostMetric(agent, batch, 1, new(Guid.CreateVersion7(), now.AddSeconds(1), AgentMetricKind.CpuTotalPercent, "cpu", null, 20), now));
            await db.SaveChangesAsync(token);
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE [agent].[HostMetricRollups] ADD CONSTRAINT CK_RejectRollupForTest CHECK (Maximum <= 15)
                """, token);
            HostMetricMaintenance maintenance = new(factory, NullLogger<HostMetricMaintenance>.Instance);

            SqlException error = await Assert.ThrowsAsync<SqlException>(() => maintenance.RollupAsync(token));
            Assert.AreEqual(547, error.Number);
            Assert.AreEqual(0, await db.HostMetrics.CountAsync(metric => metric.Aggregated, token));
            Assert.IsFalse(await db.HostMetricRollups.AnyAsync(token));

            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [agent].[HostMetricRollups] DROP CONSTRAINT CK_RejectRollupForTest", token);
            await maintenance.RollupAsync(token);
            HostMetricRollup rollup = await db.HostMetricRollups.SingleAsync(token);
            Assert.AreEqual(2, await db.HostMetrics.CountAsync(metric => metric.Aggregated, token));
            Assert.AreEqual(2L, rollup.Count);
            Assert.AreEqual(30d, rollup.Sum, 1e-12);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(300)]
    [DataRow(60)]
    public Task SnapshotHistoryReadsCommittedSamplesDuringAnInProgressRollup(int bucketSeconds) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            SqlConnectionStringBuilder master = new(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
            await using (SqlConnection connection = new(master.ConnectionString))
            {
                await connection.OpenAsync(token);
                await using SqlCommand enable = connection.CreateCommand();
                // SqlTestDatabase generates and owns this database name.
                enable.CommandText = $"ALTER DATABASE [{database.DatabaseName}] SET ALLOW_SNAPSHOT_ISOLATION ON";
                await enable.ExecuteNonQueryAsync(token);
            }
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            DateTimeOffset start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset end = start.AddMinutes(5);
            DateTimeOffset first = start.AddMinutes(1);
            DateTimeOffset second = start.AddMinutes(2);
            Guid device = Guid.CreateVersion7();
            Guid agent = Guid.CreateVersion7();
            Guid batch = Guid.CreateVersion7();
            Guid firstMetric = Guid.CreateVersion7();
            await using HostMonitoringDbContext writer = await factory.CreateDbContextAsync(token);
            writer.InboxStates.Add(new HostInboxState { Id = agent, DeviceId = device, DeviceGeneration = 1 });
            writer.HostMetrics.AddRange(
                new HostMetric(agent, batch, 0, new(firstMetric, first, AgentMetricKind.CpuCorePercent, "cpu", null, 10), start),
                new HostMetric(agent, batch, 1, new(Guid.CreateVersion7(), second, AgentMetricKind.CpuCorePercent, "cpu", null, 30), start));
            await writer.SaveChangesAsync(token);

            await using IDbContextTransaction rollup = await writer.Database.BeginTransactionAsync(token);
            await writer.Database.ExecuteSqlAsync($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.HostMetricRollupBackfill',
                    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
                IF @result < 0 THROW 51000, 'Failed to set up the rollup writer lock.', 1;
                UPDATE agent.HostMetrics SET Aggregated = 1 WHERE AgentId = {agent} AND MessageId = {firstMetric};
                INSERT agent.HostMetricRollups (AgentId, Kind, Source, WindowStart, LastOccurredAt, [Count], Minimum, Maximum, [Sum])
                VALUES ({agent}, {(int)AgentMetricKind.CpuCorePercent}, N'cpu', {start}, {first}, 1, 10, 10, 10);
                """, token);
            HostMetricReader reader = new(factory, new FixedClock(end));
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            HostMetricAggregate? during = await reader.AggregateAsync(device, agent, start, end,
                AgentMetricKind.CpuCorePercent, "cpu", null, bucketSeconds, deadline.Token);
            await rollup.CommitAsync(token);
            HostMetricAggregate? after = await reader.AggregateAsync(device, agent, start, end,
                AgentMetricKind.CpuCorePercent, "cpu", null, bucketSeconds, token);

            Assert.IsNotNull(during);
            Assert.IsNotNull(after);
            Assert.IsFalse(during.HasIncompleteBuckets);
            Assert.IsFalse(after.HasIncompleteBuckets);
            Assert.AreEqual(2L, during.Buckets.Sum(bucket => bucket.Samples));
            Assert.AreEqual(40d, during.Buckets.Sum(bucket => bucket.Average * bucket.Samples));
            Assert.AreSequenceEqual(during.Buckets, after.Buckets);
        }, context.CancellationToken);

    [TestMethod]
    public Task RetentionRemovesExpiredMetricsAndKeepsRecentMetrics() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid agent = Guid.CreateVersion7();
            Guid device = Guid.CreateVersion7();
            Guid batch = Guid.CreateVersion7();
            Guid oldId = Guid.CreateVersion7();
            Guid delayedId = Guid.CreateVersion7();
            Guid recentId = Guid.CreateVersion7();
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                db.InboxStates.Add(new HostInboxState { Id = agent, DeviceId = device, DeviceGeneration = 1 });
                db.HostMetrics.Add(new HostMetric(agent, batch, 0,
                    new(oldId, now.AddHours(-25), AgentMetricKind.CpuCorePercent, "cpu", null, 10), now));
                db.HostMetrics.Add(new HostMetric(agent, batch, 1,
                    new(recentId, now.AddHours(-23), AgentMetricKind.CpuCorePercent, "cpu", null, 20), now));
                await db.SaveChangesAsync(token);
            }
            HostMetricMaintenance maintenance = new(factory, NullLogger<HostMetricMaintenance>.Instance);
            await maintenance.RollupAsync(token);
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                db.HostMetrics.Add(new HostMetric(agent, batch, 2,
                    new(delayedId, now.AddHours(-25), AgentMetricKind.CpuCorePercent, "delayed", null, 30), now));
                await db.SaveChangesAsync(token);
            }

            HostMetricReader history = new(factory, new FixedClock(now));
            HostMetricPage? page = await history.GetAsync(device, now.AddHours(-25), now.AddHours(-1), null, null, token);
            Assert.IsNotNull(page);
            Assert.AreEqual(20d, Assert.ContainsSingle(page.Items).Value);
            HostMetricSeriesPage? series = await history.GetSeriesAsync(device, now.AddHours(-25), now.AddHours(-1), AgentMetricKind.CpuCorePercent, 0, token);
            Assert.IsNotNull(series);
            Assert.AreEqual("cpu", Assert.ContainsSingle(series.Items).Source);
            Assert.AreEqual(1, series.RawRetentionDays);
            Assert.AreEqual(1, series.RollupRetentionDays);
            HostMetricAggregate? aggregate = await history.AggregateAsync(device, agent, now.AddHours(-25), now.AddHours(-1),
                AgentMetricKind.CpuCorePercent, "cpu", null, 300, token);
            Assert.IsNotNull(aggregate);
            Assert.AreEqual(20d, Assert.ContainsSingle(aggregate.Buckets).Average);
            await Assert.ThrowsAsync<ArgumentException>(() => history.GetAsync(device, now.AddHours(-25), now, null, null, token));

            await using (HostMonitoringDbContext writer = await factory.CreateDbContextAsync(token))
            await using (IDbContextTransaction transaction = await writer.Database.BeginTransactionAsync(token))
            {
                writer.HostMetrics.Add(new HostMetric(agent, batch, 3,
                    new(Guid.CreateVersion7(), now, AgentMetricKind.CpuCorePercent, "cpu", null, 40), now));
                await writer.SaveChangesAsync(token);
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await maintenance.RetainAsync(deadline.Token);
                await transaction.RollbackAsync(token);
            }
            await using HostMonitoringDbContext result = await factory.CreateDbContextAsync(token);
            Assert.IsFalse(await result.HostMetrics.AnyAsync(x => x.MessageId == oldId, token));
            Assert.IsFalse(await result.HostMetrics.AnyAsync(x => x.MessageId == delayedId, token));
            Assert.IsTrue(await result.HostMetrics.AnyAsync(x => x.MessageId == recentId, token));
            HostMetricRollup rollup = Assert.ContainsSingle(await result.HostMetricRollups.ToListAsync(token));
            Assert.AreEqual(20d, rollup.Sum / rollup.Count);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task MetricMaintenanceRetriesAfterSharedLockTimeout(bool retain) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(Options(database.ConnectionString));
            await using HostMonitoringDbContext observer = await factory.CreateDbContextAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid message = Guid.CreateVersion7();
            observer.HostMetrics.Add(new HostMetric(Guid.CreateVersion7(), Guid.CreateVersion7(), 0,
                new(message, retain ? now.AddHours(-25) : now, AgentMetricKind.CpuTotalPercent, "cpu", null, 10), now));
            await observer.SaveChangesAsync(token);

            await using HostMonitoringDbContext holder = await factory.CreateDbContextAsync(token);
            await using IDbContextTransaction transaction = await holder.Database.BeginTransactionAsync(token);
            await holder.Database.ExecuteSqlRawAsync("""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.HostMetricRollupBackfill',
                    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
                IF @result < 0 THROW 51000, 'The maintenance lock fixture could not start.', 1;
                """, token);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            HostMetricMaintenance maintenance = new(factory, NullLogger<HostMetricMaintenance>.Instance);
            Task job = retain ? maintenance.RetainAsync(deadline.Token) : maintenance.RollupAsync(deadline.Token);
            try
            {
                bool waiting = false;
                while (!job.IsCompleted && !waiting)
                {
                    waiting = await observer.Database.SqlQueryRaw<int>("""
                        SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks
                        WHERE resource_database_id = DB_ID() AND resource_type = N'APPLICATION' AND request_status = N'WAIT'
                        """).SingleAsync(deadline.Token) != 0;
                    if (!waiting) await Task.Delay(15, deadline.Token);
                }
                Assert.IsTrue(waiting, "The job should wait while another transaction holds the maintenance lock.");
                // Keep the lock beyond the first one-second SQL lock wait.
                await Task.Delay(TimeSpan.FromMilliseconds(1250), deadline.Token);
                Assert.IsFalse(job.IsCompleted, "A lock timeout should leave the maintenance run active.");
            }
            finally
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await job;
            }
            if (retain) Assert.IsFalse(await observer.HostMetrics.AnyAsync(metric => metric.MessageId == message, token));
            else
            {
                Assert.IsTrue(await observer.HostMetrics.AnyAsync(metric => metric.MessageId == message && metric.Aggregated, token));
                Assert.AreEqual(1L, await observer.HostMetricRollups.SumAsync(bucket => bucket.Count, token));
            }
        }, context.CancellationToken);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static DbContextOptions<HostMonitoringDbContext> Options(string connection) =>
        new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
}
