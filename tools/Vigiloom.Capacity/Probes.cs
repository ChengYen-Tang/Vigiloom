using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Network.Application;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Capacity;

internal sealed partial class Probes(string connection, int count, int maximum, ResourceProbe? resources = null) : IDevicePingSource, IOperationAuditWriter<OperationAudit>, IDisposable
{
    private readonly WorkloadPool[] pools = Enumerable.Range(0, maximum).Select(i => new WorkloadPool(connection, $"network{i}")).ToArray();
    private readonly PooledDbContextFactory<NetworkDbContext> contexts = CreateFactory(connection);

    private static PooledDbContextFactory<NetworkDbContext> CreateFactory(string connection) => new(
        new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(connection,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options);

    public void Dispose()
    {
        foreach (WorkloadPool pool in pools) pool.Dispose();
    }

    public async Task InitializeAsync(CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);
        PingSettings settings = new(contexts, TimeProvider.System, this);
        await settings.EnsureAsync(token);
        if (resources is not null)
        {
            await resources.SeedAsync(count, token);
            PingStore store = new(contexts, resources.CreateSource(), TimeProvider.System);
            if (await store.ReconcileAsync(await settings.GetAsync(token), token) is null ||
                await db.PingTargets.CountAsync(token) != count)
                throw new InvalidOperationException("The HTTP catalog was incomplete.");
            return;
        }
        for (int i = 0; i < count; ++i)
        {
            db.PingTargets.Add(new PingTargetState { DeviceId = Guid.CreateVersion7(), Target = $"host-{i}.invalid",
                DeviceVersion = new byte[8], Enabled = true, DueAt = DateTimeOffset.UtcNow });
            if ((i + 1) % 1000 == 0 || i == count - 1)
            {
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
            }
        }
    }

    public async Task MakeDueAsync(CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await db.PingTargets.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DueAt, DateTimeOffset.UnixEpoch), token);
    }

    public async Task RunAsync(int workers, CancellationToken token)
    {
        Stopwatch timer = Stopwatch.StartNew();
        Probe[] probes = Enumerable.Range(0, workers).Select(_ => new Probe()).ToArray();
        await Task.WhenAll(probes.Select((probe, index) => Runner(probe, index).RunOnceAsync(token, "seed", false)));
        timer.Stop();
        Console.WriteLine(JsonSerializer.Serialize(new { name = "ping", distribution = probes.Select(p => p.Calls),
            drainMs = timer.Elapsed.TotalMilliseconds, perSecond = count / timer.Elapsed.TotalSeconds }));
        if (probes.Sum(p => p.Calls) != count) throw new InvalidOperationException("Unexpected probe count.");
    }

    private PingRunner Runner(IPingProbe probe, int index)
    {
        PooledDbContextFactory<NetworkDbContext> factory = CreateFactory(pools[index].ConnectionString);
        IDevicePingSource source = resources is null ? this : resources.CreateSource();
        return new(new PingSettings(factory, TimeProvider.System, this),
            new PingStore(factory, source, TimeProvider.System), probe, TimeProvider.System);
    }

    public async Task VerifyAsync(int round, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        int[] latency = await db.PingSamples.Where(x => x.Generation == round + 1)
            .Select(x => EF.Functions.DateDiffMillisecond(x.OccurredAt, x.ReceivedAt)).ToArrayAsync(token);
        if (await db.PingTargets.AnyAsync(x => x.LeaseUntil != null || x.Generation != round + 1, token) ||
            latency.Length != count || await db.PingSamples.CountAsync(token) != count * (round + 1) ||
            await db.PingSamples.Where(x => x.Generation == round + 1).Select(x => x.DeviceId).Distinct().CountAsync(token) != count)
            throw new InvalidOperationException("Unexpected Ping lease or sample count.");
        Array.Sort(latency);
        Console.WriteLine(JsonSerializer.Serialize(new { name = "probeToReceipt", round,
            p50 = latency[count / 2], p95 = latency[count * 95 / 100], p99 = latency[count * 99 / 100] }));
    }

    // No ICMP traffic. The optional Resources probe uses HTTP for catalog and eligibility checks.
    private sealed class Probe : IPingProbe
    {
        public int Calls;
        public async Task<PingMeasurement> MeasureAsync(string target, int timeoutSeconds, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(10, token);
            return new(PingOutcome.Success, "192.0.2.1", 10);
        }
    }

    public Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token) => Task.FromResult(true);
    public IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync(CancellationToken token, Guid? deviceId = null) => throw new NotSupportedException();
    public Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
    public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
