using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.Capacity;

internal static class RetentionProbe
{
    public static async Task RunAsync(string database, Hosts hosts, string mode, CancellationToken token)
    {
        await hosts.InitializeAsync(token);
        if (mode is "storage-day" or "storage-varying")
        {
            await MeasureDayAsync(database, hosts, mode == "storage-varying" ? new Random(42) : null, token);
            return;
        }
        bool simultaneous = mode == "maintenance-minute";
        int liveWaves = simultaneous ? 2 : 1;
        for (int wave = 0; wave < liveWaves; wave++)
        {
            await hosts.RunAsync(wave, token);
            await hosts.VerifyAsync(wave, token);
        }
        await using HostMonitoringDbContext db = await hosts.Contexts.CreateDbContextAsync(token);
        Guid[] agents = await db.InboxStates.Select(state => state.Id).ToArrayAsync(token);
        HostMetricMaintenance jobs = new(hosts.Contexts, NullLogger<HostMetricMaintenance>.Instance);
        if (!simultaneous)
        {
            await jobs.RollupAsync(token);
            if (await db.HostMetrics.AnyAsync(point => !point.Aggregated, token))
                throw new InvalidOperationException("Incomplete live rollup before retention.");
        }
        DateTimeOffset old = new(DateTime.UtcNow.Date.AddDays(-2), TimeSpan.Zero);
        await using SqlConnection connection = new(database);
        await connection.OpenAsync(token);
        await ReportSpaceAsync(connection, "live", token);
        int waves = mode == "retention" ? 10 : 2;
        await SeedAsync(connection, agents, old, waves, token);
        await ReportSpaceAsync(connection, "seeded", token);
        int remaining = agents.Length * waves * 8;
        if (await db.HostMetrics.CountAsync(point => point.OccurredAt < old.AddMinutes(5), token) != remaining ||
            await db.HostMetricRollups.CountAsync(bucket => bucket.WindowStart == old, token) != agents.Length)
            throw new InvalidOperationException("Unexpected expired fixture size.");

        await using SqlCommand sample = connection.CreateCommand();
        sample.CommandText = "SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage";
        for (int pass = 1; pass <= 5 && remaining > 0; pass++)
        {
            Storage before = await Storage.ReadAsync(database, token);
            long initial = Convert.ToInt64(await sample.ExecuteScalarAsync(token));
            long peak = initial;
            int samples = 1;
            Stopwatch timer = Stopwatch.StartNew();
            Task<double> retention = MeasureAsync(jobs.RetainAsync, token);
            Task<double>? rollup = simultaneous && pass == 1 ? MeasureAsync(jobs.RollupAsync, token) : null;
            Task cleanup = rollup is null ? retention : Task.WhenAll(retention, rollup);
            try
            {
                while (!cleanup.IsCompleted && await Task.WhenAny(cleanup, Task.Delay(500, token)) != cleanup)
                {
                    peak = Math.Max(peak, Convert.ToInt64(await sample.ExecuteScalarAsync(token)));
                    samples++;
                }
            }
            finally { await cleanup; }
            timer.Stop();
            long final = Convert.ToInt64(await sample.ExecuteScalarAsync(token));
            Storage delta = (await Storage.ReadAsync(database, token)).Since(before);
            int pending = await db.HostMetrics.CountAsync(point => point.OccurredAt < old.AddMinutes(5), token);
            int unaggregated = await db.HostMetrics.CountAsync(point => !point.Aggregated, token);
            Console.WriteLine(JsonSerializer.Serialize(new { pass, timer.Elapsed.TotalMilliseconds, removed = remaining - pending,
                retentionMs = await retention, rollupMs = rollup is null ? (double?)null : await rollup, unaggregated,
                pending, initialLogBytes = initial, sampledPeakLogBytes = Math.Max(peak, final), finalLogBytes = final,
                samples = samples + 1, storage = delta }));
            if (pending >= remaining) throw new InvalidOperationException("Retention made no progress.");
            remaining = pending;
        }

        await hosts.VerifyAsync(liveWaves - 1, token);
        if (remaining != 0 || await db.HostMetrics.AnyAsync(point => !point.Aggregated || point.OccurredAt < old.AddMinutes(5), token) ||
            await db.HostMetricRollups.AnyAsync(bucket => bucket.WindowStart == old, token) ||
            await db.HostMetricRollups.SumAsync(bucket => bucket.Count, token) != agents.Length * liveWaves * 8)
            throw new InvalidOperationException("Retention did not reconcile.");
        await ReportSpaceAsync(connection, "drained", token);
    }

    private static async Task<double> MeasureAsync(Func<CancellationToken, Task> job, CancellationToken token)
    {
        Stopwatch timer = Stopwatch.StartNew();
        await job(token);
        return timer.Elapsed.TotalMilliseconds;
    }

    private static async Task ReportSpaceAsync(SqlConnection connection, string checkpoint, CancellationToken token)
    {
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT SUM(used_page_count) * 8, SUM(reserved_page_count) * 8,
                (SELECT total_log_size_in_bytes FROM sys.dm_db_log_space_usage),
                (SELECT recovery_model_desc FROM sys.databases WHERE database_id = DB_ID())
            FROM sys.dm_db_partition_stats
            WHERE object_id IN (OBJECT_ID('agent.HostMetrics'), OBJECT_ID('agent.HostMetricRollups'))
            """;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        Console.WriteLine(JsonSerializer.Serialize(new { checkpoint, usedKiB = reader.GetInt64(0),
            reservedKiB = reader.GetInt64(1), logSizeBytes = reader.GetInt64(2), recovery = reader.GetString(3) }));
    }

    private static async Task MeasureDayAsync(string database, Hosts hosts, Random? values, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await hosts.Contexts.CreateDbContextAsync(token);
        Guid[] agents = await db.AgentStatuses.Select(state => state.Id).ToArrayAsync(token);
        if (agents.Length != 100) throw new InvalidOperationException("Use the 100-Agent fixture for storage measurements.");
        await using SqlConnection connection = new(database);
        await connection.OpenAsync(token);
        DateTimeOffset start = new(DateTime.UtcNow.Date.AddDays(-1), TimeSpan.Zero);
        for (int bucket = 1; bucket <= 288; bucket++)
        {
            await SeedAsync(connection, agents, start.AddMinutes((bucket - 1) * 5), 10, token, checkpoint: false, values: values);
            if (bucket is not (12 or 72 or 144 or 288)) continue;

            int hours = bucket / 12;
            int samples = bucket * agents.Length * 80;
            if (await db.HostMetrics.CountAsync(token) != samples ||
                await db.HostMetricRollups.CountAsync(token) != bucket * agents.Length ||
                await db.HostMetricRollups.AnyAsync(row => row.Count != 80, token))
                throw new InvalidOperationException("Unexpected sample or rollup count.");
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = """
                CHECKPOINT;
                SELECT OBJECT_NAME(p.object_id), i.name, SUM(p.used_page_count) * 8, SUM(p.reserved_page_count) * 8
                FROM sys.dm_db_partition_stats p
                JOIN sys.indexes i ON p.object_id = i.object_id AND p.index_id = i.index_id
                WHERE p.object_id IN (OBJECT_ID('agent.HostMetrics'), OBJECT_ID('agent.HostMetricRollups'))
                GROUP BY p.object_id, i.name;
                """;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                Console.WriteLine(JsonSerializer.Serialize(new { hours, samples, table = reader.GetString(0),
                    index = reader.GetString(1), usedKiB = reader.GetInt64(2), reservedKiB = reader.GetInt64(3) }));
        }
    }

    // Generate two reports per minute per Agent in one five-minute bucket. No ingestion or policy changes.
    private static async Task SeedAsync(SqlConnection connection, Guid[] agents, DateTimeOffset start, int waves, CancellationToken token, bool checkpoint = true, Random? values = null)
    {
        using DataTable points = new();
        points.Columns.Add("AgentId", typeof(Guid));
        points.Columns.Add("BatchId", typeof(Guid));
        points.Columns.Add("Ordinal", typeof(int));
        points.Columns.Add("MessageId", typeof(Guid));
        points.Columns.Add("OccurredAt", typeof(DateTimeOffset));
        points.Columns.Add("ReceivedAt", typeof(DateTimeOffset));
        points.Columns.Add("Kind", typeof(int));
        points.Columns.Add("Source", typeof(string));
        points.Columns.Add("Value", typeof(double));
        points.Columns.Add("Aggregated", typeof(bool));
        using SqlBulkCopy copy = new(connection) { DestinationTableName = "agent.HostMetrics" };
        foreach (DataColumn field in points.Columns) copy.ColumnMappings.Add(field.ColumnName, field.ColumnName);
        for (int wave = 0; wave < waves; wave++)
        {
            for (int index = 0; index < agents.Length; index++)
            {
                Guid batch = Guid.CreateVersion7();
                DateTimeOffset received = start.AddSeconds(wave * 30 + 8 + index * 20.0 / agents.Length);
                for (int ordinal = 0; ordinal < 8; ordinal++)
                    points.Rows.Add(agents[index], batch, ordinal, Guid.CreateVersion7(), received.AddSeconds(-ordinal),
                        received, (int)AgentMetricKind.CpuTotalPercent, "cpu", values?.NextDouble() * 100 ?? 42d, true);
                if (points.Rows.Count < 8000 && index + 1 < agents.Length) continue;
                await copy.WriteToServerAsync(points, token);
                points.Clear();
            }
        }
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.HostMetricRollups (AgentId, Kind, Source, WindowStart, LastOccurredAt, [Count], Minimum, Maximum, [Sum])
            SELECT AgentId, Kind, Source, @start, MAX(OccurredAt), COUNT_BIG(*), MIN([Value]), MAX([Value]), SUM([Value])
            FROM agent.HostMetrics WHERE OccurredAt >= @start AND OccurredAt < DATEADD(minute, 5, @start)
            GROUP BY AgentId, Kind, Source;
            IF @checkpoint = 1 CHECKPOINT;
            """;
        command.Parameters.Add(new SqlParameter("@checkpoint", SqlDbType.Bit) { Value = checkpoint });
        command.Parameters.Add(new SqlParameter("@start", SqlDbType.DateTimeOffset) { Value = start });
        await command.ExecuteNonQueryAsync(token);
    }
}
