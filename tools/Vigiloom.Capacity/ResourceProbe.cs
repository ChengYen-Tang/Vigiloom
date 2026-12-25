extern alias ResourcesHost;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Resources;
using Vigiloom.Network.Application;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Capacity;

internal sealed class ResourceProbe : IAsyncDisposable
{
    private readonly WebApplicationFactory<ResourcesHost::Program> server;
    private readonly WorkloadPool pool;
    private readonly ConcurrentDictionary<Guid, int> verifications = new();
    private readonly ConcurrentQueue<double> singles = new();
    private readonly ConcurrentQueue<double> batches = new();
    private int catalogs;

    public ResourceProbe(string connection)
    {
        pool = new(connection, "resources");
        server = ProbeServer.Start<ResourcesHost::Program>(new() { ["ConnectionStrings:Resources"] = pool.ConnectionString });
    }

    public string Address => ProbeServer.Address(server.Services);

    public async Task SeedAsync(int count, CancellationToken token, AgentTraffic? agents)
    {
        IDbContextFactory<ResourcesDbContext> factory = server.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using ResourcesDbContext db = await factory.CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int i = 0; i < count; i++)
        {
            bool monitored = i < (agents?.Identities.Length ?? 0);
            Device device = new($"Device {i}", $"host-{i}.invalid", monitored, now);
            db.Devices.Add(device);
            if (monitored) agents!.Register(db, device, i);
            if ((i + 1) % 1000 == 0 || i == count - 1)
            {
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
            }
        }
    }

    public async Task RevokeAsync(Guid id, CancellationToken token)
    {
        IDbContextFactory<ResourcesDbContext> factory = server.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using ResourcesDbContext db = await factory.CreateDbContextAsync(token);
        RegisteredAgent agent = await db.Agents.SingleAsync(entry => entry.Id == id, token);
        agent.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(token);
    }

    public RemoteDevicePingSource CreateSource()
    {
        // The Kestrel factory owns each simulated worker's long-lived loopback client.
        HttpClient client = server.CreateDefaultClient(new Uri(ProbeServer.Address(server.Services)), new Counter(this));
        client.Timeout = TimeSpan.FromSeconds(15);
        return new RemoteDevicePingSource(client);
    }

    public void Verify(IEnumerable<Guid> measured)
    {
        foreach ((Guid device, int samples) in measured.CountBy(id => id))
            if (!verifications.TryRemove(device, out int checks) || checks != 2 * samples)
                throw new InvalidOperationException("Expected two eligibility checks per measurement.");
        if (!verifications.IsEmpty || catalogs < 2)
            throw new InvalidOperationException("Unexpected eligibility checks or missing catalog refresh.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            name = "resources", catalogs, single = Summary(singles), batch = Summary(batches)
        }));
    }

    private static object? Summary(ConcurrentQueue<double> timings)
    {
        double[] ms = timings.Order().ToArray();
        int n = ms.Length;
        return n == 0 ? null : new { n, p50 = ms[n / 2], p95 = ms[n * 95 / 100], p99 = ms[n * 99 / 100] };
    }

    public async ValueTask DisposeAsync()
    {
        try { await server.DisposeAsync(); }
        finally { pool.Dispose(); }
    }

    private sealed class Counter(ResourceProbe owner) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ConcurrentQueue<double> timings;
            switch (request.Content)
            {
                case null when request.RequestUri?.AbsolutePath == "/internal/v1/ping-targets":
                    Interlocked.Increment(ref owner.catalogs);
                    return await base.SendAsync(request, cancellationToken);
                case JsonContent { Value: PingTargetVerification target }:
                    Count(target);
                    timings = owner.singles;
                    break;
                case JsonContent { Value: IReadOnlyList<PingTargetVerification> targets }:
                    foreach (PingTargetVerification item in targets) Count(item);
                    timings = owner.batches;
                    break;
                default: throw new InvalidOperationException("Unexpected Resources request.");
            }
            long start = Stopwatch.GetTimestamp();
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            timings.Enqueue(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return response;
        }

        private void Count(PingTargetVerification target) =>
            owner.verifications.AddOrUpdate(target.DeviceId, 1, static (_, previous) => previous + 1);
    }
}
