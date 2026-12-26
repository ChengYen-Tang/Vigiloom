using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Network;
using Vigiloom.Network.Application;
using Vigiloom.Network.Application.PingHistory;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Capacity;

internal sealed partial class Probes
{
    public static async Task RecoveryAsync()
    {
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(4));
        try
        {
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
            {
                using Probes probes = new(database.ConnectionString, 500, 3);
                await probes.InitializeAsync(token);
                await probes.ExerciseRecoveryAsync(token);
            }, stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(new { reconciled = true }));
        }
        finally
        {
            SqlTestDatabase.CompleteRun();
        }
    }

    private async Task ExerciseRecoveryAsync(CancellationToken token)
    {
        PingSettings settings = new(contexts, TimeProvider.System, this);
        PingSettingsSnapshot policy = await settings.GetAsync(token);
        if (policy.FailureThreshold != 3 || policy.SuccessThreshold != 2)
            throw new InvalidOperationException("This scenario requires the default transition thresholds.");

        await WaveAsync(1, new Probe(), Reachability.Unknown);
        await WaveAsync(1, new Probe(), Reachability.Reachable);
        await MakeDueAsync(token);

        // Stop using worker zero after it claims work. Let SQL expire its leases on the real clock.
        PingStore stopped = new(CreateFactory(pools[0].ConnectionString), this, TimeProvider.System);
        PingStore successor = new(CreateFactory(pools[1].ConnectionString), this, TimeProvider.System);
        DateTimeOffset cutoff = await stopped.ClaimCutoffAsync(token);
        Stopwatch outage = Stopwatch.StartNew();
        IReadOnlyList<PingLease> abandoned = await stopped.ClaimAsync(policy, policy.MaxConcurrency, cutoff, token);
        if (abandoned.Count != policy.MaxConcurrency) throw new InvalidOperationException("Incomplete initial claim.");
        DateTimeOffset expiry;
        await using (NetworkDbContext leases = await contexts.CreateDbContextAsync(token))
            expiry = await leases.PingTargets.MaxAsync(x => x.LeaseUntil, token)
                ?? throw new InvalidOperationException("Missing expiry.");
        await Task.WhenAll(Runner(new TimeoutProbe(), 1).RunOnceAsync(token, "seed", false),
            Runner(new TimeoutProbe(), 2).RunOnceAsync(token, "seed", false));
        await using (NetworkDbContext check = await contexts.CreateDbContextAsync(token))
        {
            if (await check.PingTargets.CountAsync(x => x.LeaseUntil != null, token) != abandoned.Count ||
                await check.PingSamples.CountAsync(x => x.Generation == 3, token) != count - abandoned.Count)
                throw new InvalidOperationException("Work missing or reclaimed before expiry.");
        }

        double unaffectedMs = outage.Elapsed.TotalMilliseconds;
        DateTimeOffset sqlNow = await successor.ClaimCutoffAsync(token);
        if (sqlNow >= expiry.AddSeconds(-1)) throw new InvalidOperationException("Missed the pre-expiry check.");
        while (sqlNow < expiry)
        {
            if (sqlNow < expiry.AddSeconds(-1) && (await successor.ClaimAsync(policy, abandoned.Count, cutoff, token)).Count != 0)
                throw new InvalidOperationException("Claim succeeded before expiry.");
            await Task.Delay(250, token);
            sqlNow = await successor.ClaimCutoffAsync(token);
        }
        IReadOnlyList<PingLease> reclaimed = await successor.ClaimAsync(policy, abandoned.Count, cutoff, token);
        double reclaimMs = outage.Elapsed.TotalMilliseconds;
        if (!abandoned.Select(x => (x.DeviceId, x.Target, x.Generation + 1)).ToHashSet()
            .SetEquals(reclaimed.Select(x => (x.DeviceId, x.Target, x.Generation))))
            throw new InvalidOperationException("Reclaimed the wrong targets or generations.");
        await Parallel.ForEachAsync(reclaimed, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = token },
            async (lease, ct) =>
            {
                if (!await successor.CommitAsync(lease, policy, new(PingOutcome.Timeout, null, null), DateTimeOffset.UtcNow, "central", ct))
                    throw new InvalidOperationException("Successor lost its lease.");
            });
        foreach (PingLease old in abandoned)
            if (await stopped.CommitAsync(old, policy, new(PingOutcome.Success, null, 1), cutoff, "central", token))
                throw new InvalidOperationException("Stale worker changed the result.");
        Console.WriteLine(JsonSerializer.Serialize(new { unaffectedMs, reclaimMs, sqlAfterExpiryMs = (sqlNow - expiry).TotalMilliseconds,
            fenced = abandoned.Count }));

        await WaveAsync(2, new TimeoutProbe(), Reachability.Reachable);
        await WaveAsync(3, new TimeoutProbe(), Reachability.Unreachable);
        await WaveAsync(2, new Probe(), Reachability.Unreachable);
        await SeedExpiredAsync(token);
        PingRetentionCleanup cleanup = new(contexts, settings);
        Task<(long Samples, long Rollups)> cleaning = cleanup.RunAsync(token);
        await Task.WhenAll(cleaning, WaveAsync(1, new Probe(), Reachability.Reachable));
        if (await cleaning != (count * 5, 0)) throw new InvalidOperationException("Incorrect removal count.");

        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        if (await db.PingSamples.AnyAsync(x => !x.Aggregated, token) ||
            await db.PingSamples.GroupBy(x => x.DeviceId).CountAsync(g => g.Count() == 7 && g.Count(x => x.Succeeded) == 4, token) != count ||
            await db.PingRollups.GroupBy(x => x.DeviceId).CountAsync(g => g.Sum(x => x.Attempts) == 7 &&
                g.Sum(x => x.Successes) == 4 && g.Sum(x => x.Timeouts) == 3, token) != count ||
            await db.PingStateEvents.GroupBy(x => x.DeviceId).CountAsync(g => g.Count() == 3 &&
                g.Count(x => x.Current == Reachability.Unreachable) == 1 && g.Count(x => x.Current == Reachability.Reachable) == 2, token) != count)
            throw new InvalidOperationException("Recovery, transition or retention mismatch.");

        async Task WaveAsync(int workers, IPingProbe probe, Reachability expected)
        {
            await MakeDueAsync(token);
            Stopwatch elapsed = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Runner(probe, i).RunOnceAsync(token, "seed", false)));
            elapsed.Stop();
            await using NetworkDbContext check = await contexts.CreateDbContextAsync(token);
            if (await check.PingTargets.CountAsync(x => x.LeaseUntil == null && x.State == expected, token) != count)
                throw new InvalidOperationException("Incorrect state or outstanding lease.");
            Console.WriteLine(JsonSerializer.Serialize(new { workers, expected = expected.ToString(), elapsedMs = elapsed.Elapsed.TotalMilliseconds }));
        }
    }

    private async Task SeedExpiredAsync(CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] ids = await db.PingTargets.Select(t => t.DeviceId).ToArrayAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (Guid id in ids)
        {
            for (int day = 40; day < 45; day++)
            {
                DateTimeOffset time = now.AddDays(-day);
                PingSample sample = new(id, "central", time, time, true, 10);
                db.PingSamples.Add(sample).Property(x => x.Aggregated).CurrentValue = true;
            }
        }
        await db.SaveChangesAsync(token);
    }

    private sealed class TimeoutProbe : IPingProbe
    {
        public async Task<PingMeasurement> MeasureAsync(string target, int timeoutSeconds, CancellationToken token)
        {
            await Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), token);
            return new(PingOutcome.Timeout, null, null);
        }
    }
}
