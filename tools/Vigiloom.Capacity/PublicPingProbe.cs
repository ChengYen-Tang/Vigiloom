extern alias GatewayHost;
extern alias NetworkHost;

using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;
using Vigiloom.Resources.Application.Publishing;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Capacity;

internal sealed class PublicPingProbe
{
    private int checks;
    private readonly int[] policyReads = new int[1536];

    public static async Task RunAsync()
    {
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(3));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
            {
                using WorkloadPool networkPool = new(database.ConnectionString, "public-network");
                using WorkloadPool resourcePool = new(database.ConnectionString, "public-resources");
                PublicPingProbe probe = new();
                await probe.MeasureAsync(networkPool.ConnectionString, resourcePool.ConnectionString, token);
            }, stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(new { reconciled = true }));
        }
        finally { SqlTestDatabase.CompleteRun(); }
    }

    private async Task MeasureAsync(string networkConnection, string resourceConnection, CancellationToken token)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddModuleSqlServer<ResourcesDbContext>(resourceConnection, "resources", pooled: true);
        await using WebApplication resources = builder.Build();
        IDbContextFactory<ResourcesDbContext> factory = resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        (Guid[] ids, DateTimeOffset sampleTime) = await SeedAsync(factory, networkConnection, token);
        Dictionary<Guid, int> positions = ids.Index().ToDictionary(pair => pair.Item, pair => pair.Index);
        PublishedPolicies policies = new(factory);
        resources.MapGet("/internal/v1/publications/devices/{id:guid}", async (Guid id, CancellationToken ct) =>
        {
            Interlocked.Increment(ref checks);
            Interlocked.Increment(ref policyReads[positions[id]]);
            return await policies.DeviceAsync(id, ct) is { } policy ? Results.Ok(policy) : Results.NotFound();
        });
        resources.MapPost("/internal/v1/publications/devices/lookup", async (Guid[] devices, CancellationToken ct) =>
        {
            if (devices.Length > 50 || devices.Distinct().Count() != devices.Length) return Results.BadRequest();
            Interlocked.Increment(ref checks);
            foreach (Guid id in devices) Interlocked.Increment(ref policyReads[positions[id]]);
            return Results.Ok(await policies.LookupDevicesAsync(devices, ct));
        });
        await resources.StartAsync(token);

        using WebApplicationFactory<NetworkHost::Program> network = Start<NetworkHost::Program>(new()
        {
            ["ConnectionStrings:Network"] = networkConnection,
            ["Services:Resources:Url"] = Address(resources.Services),
            ["Vigiloom:Authentication:ApiRequestsPerMinute"] = "10000"
        }, sampleTime);
        using HttpClient direct = Client(network);
        using WebApplicationFactory<GatewayHost::Program> gateway = Start<GatewayHost::Program>(new()
        {
            ["ReverseProxy:Routes:network-public-ping:ClusterId"] = "network",
            ["ReverseProxy:Routes:network-public-ping:Match:Path"] = "/api/v1/public/devices/{id:guid}/ping/{**remainder}",
            ["ReverseProxy:Routes:network-public-ping:Match:Methods:0"] = "GET",
            ["ReverseProxy:Clusters:network:Destinations:network:Address"] = Address(network.Services)
        });
        using HttpClient client = Client(gateway);
        foreach (int concurrency in new[] { 4, 16, 64, 16, 64, 16, 64 })
            await MeasureRoundAsync("single", concurrency == 4 ? 256 : 1536, concurrency, async (index, ct) =>
            {
                Guid id = ids[index % ids.Length];
                PublicDevice? device = await client.GetFromJsonAsync<PublicDevice>($"/api/v1/public/devices/{id:D}/ping", ct);
                Verify(device, id, index, sampleTime);
            }, token);

        Guid[][] pages = Enumerable.Range(0, 64).Select(i => ids[i..(i + 50)]).ToArray();
        foreach (int concurrency in new[] { 2, 8, 32, 8, 32, 8, 32 })
            await MeasureRoundAsync("page", concurrency == 2 ? 32 : 384, concurrency, async (index, ct) =>
            {
                Guid[] selected = pages[index % pages.Length];
                using HttpResponseMessage response = await direct.PostAsJsonAsync("/internal/v1/public-ping", selected, ct);
                response.EnsureSuccessStatusCode();
                PublicDevice[]? devices = await response.Content.ReadFromJsonAsync<PublicDevice[]>(ct);
                if (devices is null || devices.Length != selected.Length)
                    throw new InvalidOperationException("Wrong page returned.");
                for (int i = 0; i < devices.Length; ++i)
                    Verify(devices[i], selected[i], positions[selected[i]], sampleTime);
            }, token);
    }

    private static void Verify(PublicDevice? device, Guid id, int index, DateTimeOffset sampleTime)
    {
        if (device?.Id != id || device.Name != $"Host {index}" || device.ObservedAt != sampleTime ||
            device.State != "Operational" || device.LatencyMilliseconds != index + 1)
            throw new InvalidOperationException("Device, order or measurement mismatch.");
    }

    private async Task MeasureRoundAsync(string name, int count, int concurrency, Func<int, CancellationToken, Task> action, CancellationToken token)
    {
        checks = 0;
        Array.Clear(policyReads);
        using Process process = Process.GetCurrentProcess();
        TimeSpan before = process.TotalProcessorTime;
        long allocation = GC.GetTotalAllocatedBytes();
        await Burst.RunAsync(name, count, concurrency, action, token);
        process.Refresh();
        int[] expected = new int[policyReads.Length];
        for (int i = 0; i < count; ++i)
        {
            if (name == "single") expected[i] = 2;
            else for (int offset = 0; offset < 50; ++offset) expected[i % 64 + offset] += 2;
        }
        int checkedIds = policyReads.Sum();
        if (!policyReads.SequenceEqual(expected) || checks % 2 != 0 || (name == "page" && checks != count * 2))
            throw new InvalidOperationException("Expected two policy checks per requested device.");
        Console.WriteLine(JsonSerializer.Serialize(new { checks, checkedIds, cpuMsPerRequest = (process.TotalProcessorTime - before).TotalMilliseconds / count,
            bytesPerRequest = (GC.GetTotalAllocatedBytes() - allocation) / count }));
    }

    private static string Address(IServiceProvider services)
    {
        string address = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Uri endpoint = new(address);
        if (!endpoint.IsLoopback || endpoint.Port <= 0)
            throw new InvalidOperationException("Expected an isolated loopback listener.");
        return address;
    }

    private static HttpClient Client<T>(WebApplicationFactory<T> factory) where T : class =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(Address(factory.Services)), AllowAutoRedirect = false, HandleCookies = false
        });

    private static WebApplicationFactory<T> Start<T>(Dictionary<string, string?> settings, DateTimeOffset? sampleTime = null) where T : class
    {
        string name = typeof(T).Assembly.GetName().Name!;
        string root = Path.GetFullPath(Path.Combine("src", "Hosts", name));
        if (!File.Exists(Path.Combine(root, $"{name}.csproj")))
            throw new InvalidOperationException("Run the public Ping probe from the repository root.");
        Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_" + name.Replace('.', '_').ToUpperInvariant(), root);
        WebApplicationFactory<T> host = new ProbeHost<T>(settings, sampleTime);
        host.UseKestrel(0);
        return host;
    }

    private sealed class MeasurementClock(DateTimeOffset sampleTime) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => sampleTime;
    }

    private sealed class ProbeHost<T>(Dictionary<string, string?> settings, DateTimeOffset? sampleTime) : WebApplicationFactory<T> where T : class
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseUrls("http://127.0.0.1:0").UseSetting("Hangfire:Enabled", "false")
                .UseSetting("Vigiloom:SelfTelemetry:Enabled", "false").UseSetting("Vigiloom:Gateway:AutoCertificate", "false");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(settings);
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                if (sampleTime.HasValue) services.AddSingleton<TimeProvider>(new MeasurementClock(sampleTime.Value));
                services.RemoveAll<IDataProtectionProvider>();
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            });
        }
    }

    private static async Task<(Guid[], DateTimeOffset)> SeedAsync(IDbContextFactory<ResourcesDbContext> factory, string connection, CancellationToken token)
    {
        await using ResourcesDbContext catalog = await factory.CreateDbContextAsync(token);
        await catalog.Database.MigrateAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Group group = new("Bench", now);
        group.SetPublication(true, PublicationPolicy.BaselineVersion, now);
        catalog.Groups.Add(group);
        Device[] devices = new Device[1536];
        for (int i = 0; i < devices.Length; ++i)
        {
            Device device = new($"Host {i}", $"host-{i}.invalid", false, now);
            device.SetPublication(true, PublicationPolicy.BaselineVersion, now);
            device.ConfirmPublicSince(now);
            catalog.Devices.Add(device);
            catalog.DeviceGroups.Add(new DeviceGroup(group.Id, device.Id));
            devices[i] = device;
        }
        await catalog.SaveChangesAsync(token);
        DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>()
            .UseSqlServer(connection, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
        await using NetworkDbContext db = new(options);
        await db.Database.MigrateAsync(token);
        DateTimeOffset sampleTime = DateTimeOffset.UtcNow;
        foreach ((int index, Device device) in devices.Index())
            db.PingTargets.Add(new PingTargetState { DeviceId = device.Id, Target = device.Address, DeviceVersion = device.Version,
                Enabled = true, State = Reachability.Reachable, Outcome = PingOutcome.Success, MeasuredAt = sampleTime, LatencyMilliseconds = index + 1, DueAt = now });
        await db.SaveChangesAsync(token);
        return (devices.Select(device => device.Id).ToArray(), sampleTime);
    }
}
