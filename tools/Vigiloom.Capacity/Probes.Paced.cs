using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Network.Application;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Capacity;

internal sealed partial class Probes
{
    public async Task SpreadAsync(DateTimeOffset start, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        int updated = await db.Database.ExecuteSqlAsync($"""
            WITH targets AS (
                SELECT DueAt, ROW_NUMBER() OVER (ORDER BY DeviceId, Target) - 1 AS ordinal
                FROM network.PingTargets
            )
            UPDATE targets SET DueAt = DATEADD(second, ordinal % {Schedule.Seconds}, {start})
            """, token);
        if (updated != count) throw new InvalidOperationException("Failed to schedule all targets.");
    }

    public async Task<int> PollAsync(int[] workers, Schedule schedule, CancellationToken token)
    {
        int[][] distribution = workers.Select(n => new int[n]).ToArray();
        int[] calls = await Task.WhenAll(Enumerable.Range(0, pools.Length).Select(PollWorkerAsync));
        for (int round = 0; round < workers.Length; ++round)
            Console.WriteLine(JsonSerializer.Serialize(new { name = "pingScans", round, callsByWorker = distribution[round] }));
        Console.WriteLine(JsonSerializer.Serialize(new { name = "ping", distribution = calls }));
        return calls.Sum();

        async Task<int> PollWorkerAsync(int index)
        {
            Probe probe = new();
            PingRunner runner = Runner(probe, index);
            string? revision = null;
            double refreshAt = 0;
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
            do
            {
                int round = (int)(schedule.ElapsedMs / (Schedule.Seconds * 1000));
                if (round >= workers.Length) return probe.Calls;
                if (index < workers[round])
                {
                    int before = probe.Calls;
                    if (resources is null) await runner.RunOnceAsync(token, "seed", false);
                    else
                    {
                        bool refresh = revision is null || schedule.ElapsedMs >= refreshAt;
                        revision = await runner.RunOnceAsync(token, revision, refresh);
                        if (refresh) refreshAt = schedule.ElapsedMs + 30000;
                    }
                    distribution[round][index] += probe.Calls - before;
                }
            } while (await timer.WaitForNextTickAsync(token));
            return probe.Calls;
        }
    }

    public async Task VerifyPacedAsync(DateTimeOffset start, int rounds, int calls, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        if (await db.PingTargets.CountAsync(token) != count || await db.PingTargets.AnyAsync(x => x.LeaseUntil != null, token) ||
            await db.PingTargets.SumAsync(x => x.Generation, token) != calls ||
            await db.PingRollups.SumAsync(x => x.Attempts, token) != calls ||
            await db.PingSamples.AnyAsync(x => !x.Aggregated || !x.Succeeded, token))
            throw new InvalidOperationException("Uncommitted or inconsistent paced probes.");
        Timing[] samples = await db.Database.SqlQuery<Timing>($"""
            WITH targets AS (
                SELECT DeviceId, Target, Generation, ROW_NUMBER() OVER (ORDER BY DeviceId, Target) - 1 AS ordinal
                FROM network.PingTargets
            )
            SELECT s.DeviceId, s.Generation, t.Generation AS Latest,
                ROW_NUMBER() OVER (PARTITION BY s.DeviceId, s.Target ORDER BY s.Generation) AS Sequence,
                DATEDIFF(millisecond, COALESCE(
                    DATEADD(second, {Schedule.Seconds}, LAG(s.ReceivedAt) OVER (PARTITION BY s.DeviceId, s.Target ORDER BY s.Generation)),
                    DATEADD(second, t.ordinal % {Schedule.Seconds}, {start})), s.ReceivedAt) AS DueToReceiptMs,
                DATEDIFF(millisecond, {start}, s.ReceivedAt) AS AtMs
            FROM network.PingSamples s
            JOIN targets t ON t.DeviceId = s.DeviceId AND t.Target = s.Target
            """).ToArrayAsync(token);
        if (samples.Length != calls || samples.Any(x => x.Generation != x.Sequence || x.Sequence > x.Latest))
            throw new InvalidOperationException("Missing or duplicate Ping generations.");
        resources?.Verify(samples.Select(sample => sample.DeviceId));

        // Include work not yet claimed when polling stopped as well as late receipts.
        int[] remaining = await db.PingTargets.Select(t => EF.Functions.DateDiffMillisecond(start, t.DueAt)).ToArrayAsync(token);
        for (int round = 0; round < rounds; ++round)
        {
            int deadline = (round + 1) * Schedule.Seconds * 1000;
            int[] lag = samples.Where(x => x.AtMs >= deadline - Schedule.Seconds * 1000 && x.AtMs < deadline)
                .Select(x => x.DueToReceiptMs).Order().ToArray();
            int[] pendingAge = samples.Where(x => x.AtMs >= deadline).Select(x => x.AtMs - x.DueToReceiptMs)
                .Concat(remaining).Where(due => due < deadline).Select(due => deadline - due).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                name = "dueToReceipt", round, ideal = count, received = lag.Length,
                pendingAtDeadline = pendingAge.Length, oldestPendingMs = pendingAge.DefaultIfEmpty().Max(),
                p50 = Percentile(lag, 50), p95 = Percentile(lag, 95), p99 = Percentile(lag, 99)
            }));
        }
        int lastMs = rounds * Schedule.Seconds * 1000;
        int atFullCadence = samples.Count(x => x.Generation == rounds && x.AtMs < lastMs);
        Console.WriteLine(JsonSerializer.Serialize(new { calls, afterDeadline = samples.Count(x => x.AtMs >= lastMs),
            atFullCadence, missedIdealCadence = count - atFullCadence,
            unmeasuredTargets = await db.PingTargets.CountAsync(x => x.Generation == 0, token) }));
    }

    private static int? Percentile(int[] sorted, int percentile) => sorted.Length == 0 ? null : sorted[sorted.Length * percentile / 100];

    private sealed record Timing(Guid DeviceId, long Generation, long Latest, long Sequence, int DueToReceiptMs, int AtMs);
}
