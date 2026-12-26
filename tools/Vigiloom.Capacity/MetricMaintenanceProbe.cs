using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.Capacity;

internal static class MetricMaintenanceProbe
{
    public static async Task RunAsync(string database, Hosts hosts, string mode, CancellationToken token)
    {
        bool overlap = mode != "serial";
        bool concurrentRollup = mode == "busy";
        await hosts.InitializeAsync(token);
        await ReportSpaceAsync("registered");
        await hosts.RunAsync(0, token);
        await hosts.VerifyAsync(0, token);
        await using HostMonitoringDbContext db = await hosts.Contexts.CreateDbContextAsync(token);
        RegisteredAgentIdentity[] agents = await db.InboxStates.AsNoTracking()
            .Select(x => new RegisteredAgentIdentity(x.Id, x.DeviceId, x.DeviceGeneration)).ToArrayAsync(token);
        int expired = await db.Database.ExecuteSqlRawAsync("""
            UPDATE agent.HostMetrics SET OccurredAt = DATEADD(hour,-25,OccurredAt), ReceivedAt = DATEADD(hour,-25,ReceivedAt)
            """, token);
        if (expired != agents.Length * 8) throw new InvalidOperationException("Expired sample seed mismatch.");
        HostMetricMaintenance jobs = new(hosts.Contexts, NullLogger<HostMetricMaintenance>.Instance);
        if (!concurrentRollup) await SendLiveWaveAsync();
        await MeasureAsync("initial-rollup", () => jobs.RollupAsync(token));
        await VerifyRollupsAsync(concurrentRollup ? 8 : 16);
        if (concurrentRollup) await SendLiveWaveAsync();
        await ReportSpaceAsync("before-cleanup");

        HostMetricReader history = new(hosts.Contexts, TimeProvider.System);
        DateTimeOffset from = DateTimeOffset.UtcNow.AddHours(-1);
        int pages = 0;
        await MeasureAsync("mixed", async () =>
        {
            Task writes = hosts.RunAsync(2, token);
            Task reads = Burst.RunAsync("history", agents.Length, 8, async (index, ct) =>
            {
                RegisteredAgentIdentity agent = agents[index];
                HostMetricPage? page = await history.GetAsync(agent.DeviceId, from, DateTimeOffset.UtcNow, null, AgentMetricKind.CpuTotalPercent, ct);
                if (page is null || page.Items.Count is < 8 or > 16 || page.NextCursor is not null ||
                    page.Items.Any(point => point.AgentId != agent.AgentId || point.Value != 42 || point.OccurredAt < from))
                    throw new InvalidOperationException("Concurrent history returned missing, expired or unrelated points.");
                Interlocked.Increment(ref pages);
            }, token);
            if (concurrentRollup) await Task.WhenAll(writes, reads, RetainAsync(writes), RollupAsync(writes));
            else if (overlap) await Task.WhenAll(writes, reads, RetainAsync(writes));
            else
            {
                await Task.WhenAll(writes, reads);
                await RetainAsync(writes);
            }
        });
        await hosts.VerifyHeartbeatsAsync(3, token);
        await MeasureAsync("final-rollup", () => jobs.RollupAsync(token));
        await VerifyRollupsAsync(16);
        if (await db.HostMetrics.AnyAsync(point => point.OccurredAt < from, token) ||
            await db.HostMetricRollups.AnyAsync(bucket => bucket.WindowStart < from.AddMinutes(-5), token) ||
            await db.ReceivedBatches.GroupBy(x => x.AgentId).CountAsync(group => group.Count() == 3, token) != agents.Length ||
            await db.ReceivedBatches.CountAsync(token) != agents.Length * 3)
            throw new InvalidOperationException("Retention removed a receipt or left expired metrics.");
        Console.WriteLine(JsonSerializer.Serialize(new { overlap, expired, retained = agents.Length * 16 }));
        await ReportSpaceAsync("reconciled");

        async Task ReportSpaceAsync(string checkpoint)
        {
            await using HostMonitoringDbContext context = await hosts.Contexts.CreateDbContextAsync(token);
            Footprint[] objects = await context.Database.SqlQueryRaw<Footprint>("""
                SELECT CASE WHEN i.name = 'IX_HostInboxStates_DeviceId_DeviceGeneration' THEN 'RegistrationIndex'
                            ELSE OBJECT_NAME(i.object_id) END AS [Name],
                       SUM(d.used_page_count) * 8 AS UsedKiB, SUM(d.reserved_page_count) * 8 AS ReservedKiB,
                       SUM(s.leaf_insert_count) AS Inserts, SUM(s.leaf_update_count) AS Updates, SUM(s.leaf_delete_count) AS Deletes
                FROM sys.dm_db_partition_stats d
                JOIN sys.indexes i ON i.object_id = d.object_id AND i.index_id = d.index_id
                LEFT JOIN sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) s
                    ON s.object_id = d.object_id AND s.index_id = d.index_id AND s.partition_number = d.partition_number
                WHERE d.object_id IN (OBJECT_ID('agent.HostInboxStates'), OBJECT_ID('agent.HostMetrics'), OBJECT_ID('agent.HostMetricRollups'))
                GROUP BY CASE WHEN i.name = 'IX_HostInboxStates_DeviceId_DeviceGeneration' THEN 'RegistrationIndex'
                              ELSE OBJECT_NAME(i.object_id) END
                """).ToArrayAsync(token);
            Console.WriteLine(JsonSerializer.Serialize(new { checkpoint, objects }));
        }

        async Task SendLiveWaveAsync()
        {
            await hosts.RunAsync(1, token);
            await hosts.VerifyAsync(1, token);
        }

        async Task RollupAsync(Task writes)
        {
            int before = Volatile.Read(ref pages);
            bool writingAtStart = !writes.IsCompleted;
            Stopwatch timer = Stopwatch.StartNew();
            await jobs.RollupAsync(token);
            Console.WriteLine(JsonSerializer.Serialize(new { name = "rollup", timer.Elapsed.TotalMilliseconds,
                pagesDuringRollup = Volatile.Read(ref pages) - before, writingAtStart, writingAtEnd = !writes.IsCompleted }));
        }

        async Task RetainAsync(Task writes)
        {
            int before = Volatile.Read(ref pages);
            bool writingAtStart = !writes.IsCompleted;
            Stopwatch timer = Stopwatch.StartNew();
            await jobs.RetainAsync(token);
            Console.WriteLine(JsonSerializer.Serialize(new { name = "retention", timer.Elapsed.TotalMilliseconds,
                pagesDuringRetention = Volatile.Read(ref pages) - before, writingAtStart, writingAtEnd = !writes.IsCompleted }));
        }

        async Task MeasureAsync(string phase, Func<Task> action)
        {
            Storage initial = await Storage.ReadAsync(database, token);
            Stopwatch timer = Stopwatch.StartNew();
            await action();
            timer.Stop();
            Storage delta = (await Storage.ReadAsync(database, token)).Since(initial);
            Console.WriteLine(JsonSerializer.Serialize(new { phase, timer.Elapsed.TotalMilliseconds, storage = delta }));
        }

        async Task VerifyRollupsAsync(int points)
        {
            HashSet<Guid> expected = agents.Select(agent => agent.AgentId).ToHashSet();
            Guid[] raw = await db.HostMetrics.GroupBy(x => x.AgentId)
                .Where(g => g.Count() == points && g.Count(x => x.Aggregated && x.Value == 42) == points)
                .Select(g => g.Key).ToArrayAsync(token);
            Guid[] rolled = await db.HostMetricRollups.GroupBy(x => x.AgentId)
                .Where(g => g.Sum(x => x.Count) == points && g.Sum(x => x.Sum) == points * 42)
                .Select(g => g.Key).ToArrayAsync(token);
            if (!expected.SetEquals(raw) || !expected.SetEquals(rolled) ||
                await db.HostMetrics.CountAsync(token) != points * agents.Length ||
                await db.HostMetricRollups.SumAsync(x => x.Count, token) != points * agents.Length)
                throw new InvalidOperationException("Unexpected sample or rollup counts.");
        }
    }

    private sealed record Footprint(string Name, long UsedKiB, long ReservedKiB, long? Inserts, long? Updates, long? Deletes);
}
