extern alias NetworkHost;

using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Network.Application.SpeedTests;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Capacity;

// Use the production SQL coordination and outbox registrations without running an external speed test.
internal static class SpeedProbe
{
    public static async Task RunAsync(string database, CancellationToken token)
    {
        using WorkloadPool first = new(database, "speed1");
        using WorkloadPool second = new(database, "speed2");
        using WorkloadPool third = new(database, "speed3");
        await using WebApplicationFactory<NetworkHost::Program> a = Start(first);
        await using WebApplicationFactory<NetworkHost::Program> b = Start(second);
        await using WebApplicationFactory<NetworkHost::Program> c = Start(third);
        await using AsyncServiceScope setup = a.Services.CreateAsyncScope();
        await using SchedulingDbContext scheduling = await setup.ServiceProvider
            .GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token);
        await scheduling.Database.MigrateAsync(token);
        await using NetworkDbContext db = await setup.ServiceProvider
            .GetRequiredService<IDbContextFactory<NetworkDbContext>>().CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);

        SpeedSettings settings = setup.ServiceProvider.GetRequiredService<SpeedSettings>();
        SpeedSettingsSnapshot initial = await settings.GetAsync(token);
        await CancelBlockedWriteAsync(db, settings, initial.Version, token);
        if ((await settings.GetAsync(token)).Version != initial.Version)
            throw new InvalidOperationException("A cancelled writer changed settings.");

        await using AsyncServiceScope extra = b.Services.CreateAsyncScope();
        await using AsyncServiceScope last = c.Services.CreateAsyncScope();
        SpeedQueue[] queues = [setup.ServiceProvider.GetRequiredService<SpeedQueue>(),
            extra.ServiceProvider.GetRequiredService<SpeedQueue>(), last.ServiceProvider.GetRequiredService<SpeedQueue>()];
        IServiceProvider[] writers = [a.Services, b.Services, c.Services];
        await RaceWritersAsync(db, writers, initial.Version, token);

        SpeedLease? stale = null;
        SpeedQueue? formerOwner = null;
        int survivor = 0;
        foreach (int count in new[] { 1, 2, 3, 1 })
        {
            SpeedQueue[] active = count == 1 ? [queues[survivor]] : queues[..count];
            await db.Database.ExecuteSqlRawAsync("UPDATE network.SpeedSettings SET NextAutomaticAt=DATEADD(minute,-1,SYSUTCDATETIME()) WHERE Name=N'central'", token);
            SpeedRequestResult[] requests = await Task.WhenAll(active.Select(queue => queue.RequestAsync(Guid.CreateVersion7(), token)));
            SpeedRequestResult winner = requests.Single(result => result.Status == SpeedRequestStatus.Accepted);
            if (requests.Count(result => result.Status == SpeedRequestStatus.NotDue) != count - 1)
                throw new InvalidOperationException("Unexpected scheduling outcome.");
            SpeedLease?[] claims = await Task.WhenAll(active.Select(queue => queue.ClaimAsync(token)));
            SpeedLease lease = claims.Single(item => item is not null)!;
            int owner = Array.IndexOf(claims, lease);
            if (lease.Id != winner.RunId || !await active[owner].MayContinueAsync(lease, token))
                throw new InvalidOperationException("Claimed the wrong run.");
            if (count == 3)
            {
                stale = lease;
                formerOwner = active[owner];
                survivor = (owner + 1) % count;
                int expired = await db.Database.ExecuteSqlAsync($"UPDATE network.SpeedRuns SET LeaseUntil=DATEADD(second,-1,SYSUTCDATETIME()) WHERE Id={lease.Id} AND LeaseId={lease.LeaseId}", token);
                if (expired != 1 || await queues[survivor].ClaimAsync(token) is not null)
                    throw new InvalidOperationException("Expired run was not isolated.");
            }
            else
            {
                if (stale is not null && (await formerOwner!.MayContinueAsync(stale, token) ||
                    await formerOwner.CompleteAsync(stale, new(SpeedTestState.Success), token)))
                    throw new InvalidOperationException("Expired owner wrote through a subsequent claim.");
                if (!await active[owner].CompleteAsync(lease, new(SpeedTestState.Success, DownloadMbps: 100, UploadMbps: 50), token))
                    throw new InvalidOperationException("Lost the active lease.");
            }
            Console.WriteLine(JsonSerializer.Serialize(new { count, owner = Array.IndexOf(queues, active[owner]), expired = count == 3 }));
        }

        if (await db.SpeedRuns.CountAsync(token) != 4 ||
            await db.SpeedRuns.CountAsync(run => run.State == SpeedTestState.Success && run.DownloadMbps == 100 && run.UploadMbps == 50, token) != 3 ||
            await db.SpeedRuns.CountAsync(run => run.State == SpeedTestState.Interrupted && run.DiagnosticCode == "worker_lease_expired", token) != 1)
            throw new InvalidOperationException("Unexpected speed history.");
    }

    private static WebApplicationFactory<NetworkHost::Program> Start(WorkloadPool pool) =>
        ProbeServer.Start<NetworkHost::Program>(new() { ["ConnectionStrings:Network"] = pool.ConnectionString });

    private static async Task CancelBlockedWriteAsync(NetworkDbContext db, SpeedSettings settings, string version, CancellationToken token)
    {
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.SqlQueryRaw<int>("SELECT 1 AS [Value] FROM network.SpeedSettings WITH (UPDLOCK,HOLDLOCK) WHERE Name=N'central'")
            .SingleAsync(token);
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancel.CancelAfter(TimeSpan.FromSeconds(10));
        Task<SpeedSettingsSnapshot?> pending = settings.UpdateAsync(new(false, 12, 100, 45, version), Guid.CreateVersion7(), cancel.Token);
        try
        {
            while (await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE database_id=DB_ID() AND blocking_session_id=@@SPID")
                .SingleAsync(cancel.Token) == 0)
                await Task.Delay(10, cancel.Token);
        }
        finally
        {
            await cancel.CancelAsync();
            try
            {
                await pending;
                throw new InvalidOperationException("Blocked settings update ignored cancellation.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        await transaction.RollbackAsync(token);
    }

    private static async Task RaceWritersAsync(NetworkDbContext db, IServiceProvider[] writers, string version, CancellationToken token)
    {
        Guid[] actors = Enumerable.Range(0, 16).Select(_ => Guid.CreateVersion7()).ToArray();
        Stopwatch timer = Stopwatch.StartNew();
        SpeedSettingsSnapshot?[] results = await Task.WhenAll(actors.Select(async (actor, index) =>
        {
            await using AsyncServiceScope scope = writers[index % writers.Length].CreateAsyncScope();
            SpeedSettings service = scope.ServiceProvider.GetRequiredService<SpeedSettings>();
            return await service.UpdateAsync(new(true, 6, 100 + index, 45, version), actor, token);
        }));
        timer.Stop();
        int winner = Enumerable.Range(0, actors.Length).Single(i => results[i] is not null);
        Guid actorId = actors[winner];
        if (!await db.SpeedSettings.AnyAsync(row => row.UpdatedBy == actorId && row.MaxMiB == 100 + winner, token))
            throw new InvalidOperationException("Settings do not match the winning actor.");
        string payload = await db.Database.SqlQueryRaw<string>("SELECT Payload AS [Value] FROM scheduling.Outbox").SingleAsync(token);
        ServiceEvent audit = JsonSerializer.Deserialize<ServiceEvent>(payload)!;
        using JsonDocument details = JsonDocument.Parse(audit.Payload);
        if (audit.Kind != OperationAuditWork.Kind || details.RootElement.GetProperty("ActorId").GetGuid() != actorId)
            throw new InvalidOperationException("Audit actor does not match the winning writer.");
        Console.WriteLine(JsonSerializer.Serialize(new { writers = actors.Length, conflicts = results.Length - 1, timer.Elapsed.TotalMilliseconds }));
    }
}
