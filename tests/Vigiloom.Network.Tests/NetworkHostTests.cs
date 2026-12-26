extern alias NetworkHost;
extern alias GatewayHost;
extern alias OperationsHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Hangfire;
using Hangfire.SqlServer;
using Hangfire.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Persistence;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Network.Application;
using Vigiloom.Network.Application.SpeedTests;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Network.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class NetworkHostTests(TestContext context)
{
    [TestMethod]
    public void SpeedtestHttpHandlersArePooledAcrossMeasurements()
    {
        using WebApplicationFactory<NetworkHost::Program> network = new WebApplicationFactory<NetworkHost::Program>().WithWebHostBuilder(web =>
        {
            web.UseSetting("ConnectionStrings:Network", "Server=localhost;Database=unused;Integrated Security=true;Encrypt=false");
            web.UseSetting("Hangfire:Enabled", "false");
            web.ConfigureTestServices(services =>
            {
                foreach (ServiceDescriptor? item in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                    x.ImplementationType?.Name is "WorkDispatcher" or "PingWorker" or "SpeedWorker" or "NetworkDiagnosticsPublisher").ToArray()) services.Remove(item);
            });
        });
        using HttpClient startup = network.CreateClient();
        IHttpMessageHandlerFactory factory = network.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        using HttpMessageHandler first = factory.CreateHandler(SpeedtestNetProbe.HttpClientName);
        using HttpMessageHandler second = factory.CreateHandler(SpeedtestNetProbe.HttpClientName);
        Assert.AreSame(first, second);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public Task ReportsScannerStateToIndependentOperationsService() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (networkDb, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, token) =>
        {
            DbContextOptions<NetworkDbContext> networkOptions = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(networkDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
            await using (NetworkDbContext db = new(networkOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> scheduleOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(networkDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduleOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            using WebApplicationFactory<OperationsHost::Program> operations = new WebApplicationFactory<OperationsHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Production");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("ConnectionStrings:Operations", operationsDb.ConnectionString);
                web.UseSetting("ConnectionStrings:Scheduling", operationsDb.ConnectionString);
            });
            operations.UseKestrel(0);
            using HttpClient operationsClient = operations.CreateClient();
            string address = operations.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using WebApplicationFactory<NetworkHost::Program> network = new WebApplicationFactory<NetworkHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Production");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("ConnectionStrings:Network", networkDb.ConnectionString);
                web.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                web.UseSetting("Services:Operations:Url", address);
            });
            using HttpClient networkClient = network.CreateClient();
            WorkerDiagnosticsInfo? received = null;
            for (int i = 0; i < 80; i++)
            {
                received = await operationsClient.GetFromJsonAsync<WorkerDiagnosticsInfo>("/internal/v1/diagnostics/workers", token);
                if (received!.Workers.Any(x => x.Ping.LastSuccess != null || x.Ping.LastFailure != null)) break;
                await Task.Delay(250, token);
            }
            Assert.Contains(x => x.Ping.LastSuccess != null || x.Ping.LastFailure != null, received!.Workers);
        }, outer), context.CancellationToken);

    [TestMethod]
    public Task IndependentHostRunsPingAndQueuesTransition() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        DbContextOptions<NetworkDbContext> networkOptions = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
        DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (NetworkDbContext db = new(networkOptions)) await db.Database.MigrateAsync(token);
        await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
        SqlServerStorage setup = new(database.ConnectionString, SchedulingRegistration.StorageOptions(prepareSchema: true));
        using (setup.GetConnection()) { }
        Guid id = Guid.CreateVersion7();
        byte[] version = new byte[8];
        bool published = true;
        bool withdrawDuringRead = false;
        bool narrowDuringRead = false;
        int policyReads = 0;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan bucket = TimeSpan.FromMinutes(5);
        DateTimeOffset allowedBucket = now.AddTicks(-(now.UtcTicks % bucket.Ticks)).AddMinutes(-10);
        DateTimeOffset publishedSince = allowedBucket.AddMinutes(-2);
        WebApplicationBuilder resourceBuilder = WebApplication.CreateSlimBuilder();
        resourceBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication resources = resourceBuilder.Build();
        resources.MapGet("/internal/v1/device-management/{deviceId:guid}", (Guid deviceId) =>
            deviceId == id ? Results.Ok(new DeviceDetails(id, "Example", "example.org", [], false, true, false,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Convert.ToBase64String(version))) : Results.NotFound());
        resources.MapGet("/internal/v1/publications/devices/{deviceId:guid}", (Guid deviceId) =>
        {
            int read = Interlocked.Increment(ref policyReads);
            if (withdrawDuringRead && read == 2) published = false;
            return deviceId == id && published ? Results.Ok(new PublishedDevicePolicy(id, "Public Example", "example.org", true,
                narrowDuringRead && read == 2 ? allowedBucket.AddMinutes(5) : publishedSince, Convert.ToBase64String(version))) : Results.NotFound();
        });
        Guid disabled = Guid.CreateVersion7();
        Guid withdrawn = Guid.CreateVersion7();
        Guid changed = Guid.CreateVersion7();
        int batchReads = 0;
        bool legacyPolicies = false;
        resources.MapPost("/internal/v1/publications/devices/lookup", (Guid[] ids) =>
        {
            if (legacyPolicies) return Results.NotFound();
            int read = Interlocked.Increment(ref batchReads);
            List<PublishedDevicePolicy> policies = [];
            foreach (Guid deviceId in ids.Reverse())
            {
                if (deviceId != id && deviceId != disabled && deviceId != withdrawn && deviceId != changed) continue;
                if (deviceId == withdrawn && read % 2 == 0) continue;
                string name = deviceId == changed && read % 2 == 0 ? "Changed" : "Public Example";
                policies.Add(new(deviceId, name, "example.org", deviceId != disabled, publishedSince, Convert.ToBase64String(version)));
            }
            return Results.Ok(policies);
        });
        await resources.StartAsync(token);
        string resourceAddress = resources.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await using (NetworkDbContext db = new(networkOptions))
        {
            db.PingTargets.Add(new PingTargetState { DeviceId = id, Target = "example.org", DeviceVersion = version,
                Enabled = true, Successes = 1, DueAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
            foreach (DateTimeOffset start in new[] { allowedBucket.AddDays(-7), allowedBucket.AddDays(-6), allowedBucket.AddMinutes(-5), allowedBucket })
            {
                PingRollup rollup = new(id, "example.org", "central", start);
                rollup.Add(new PingSample(id, "example.org", null, "central", 1, start, start, PingOutcome.Success, 3));
                db.PingRollups.Add(rollup);
            }
            await db.SaveChangesAsync(token);
        }
        using WebApplicationFactory<NetworkHost::Program> host = new WebApplicationFactory<NetworkHost::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Hangfire:Enabled", "true");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Network"] = database.ConnectionString, ["ConnectionStrings:Scheduling"] = database.ConnectionString, ["Hangfire:Enabled"] = "true", ["Services:Identity:Url"] = "http://identity",
                ["Vigiloom:Gateway:TrustedProxies:0"] = "127.0.0.1", ["Services:Resources:Url"] = resourceAddress }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDataProtectionProvider>();
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                services.RemoveAll<IApiCredentialValidation>();
                services.AddSingleton<IApiCredentialValidation, CredentialValidation>();
                services.RemoveAll<IDevicePingSource>();
                services.AddSingleton<IDevicePingSource>(new Source(id, version));
                services.RemoveAll<IPingProbe>();
                services.AddSingleton<IPingProbe, Probe>();
                foreach (ServiceDescriptor? item in services.Where(item => item.ImplementationType?.Name is "WorkDispatcher" or "SpeedWorker").ToArray()) services.Remove(item);
            });
        });
        host.UseKestrel(0);
        host.StartServer();
        using (IStorageConnection jobs = host.Services.GetRequiredService<JobStorage>().GetConnection())
        {
            List<RecurringJobDto> recurring = jobs.GetRecurringJobs();
            foreach (string? jobId in new[] { "vigiloom-speed-test", "vigiloom-speed-retention", "vigiloom-ping-retention", "vigiloom-ping-rollup-backfill" })
            {
                RecurringJobDto job = recurring.Single(item => item.Id == jobId);
                Assert.AreEqual("network", job.Job.Queue);
            }
        }
        string address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using HttpClient client = new() { BaseAddress = new Uri(address) };
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.23");
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/speed-tests?from=2026-01-01T00%3A00%3A00Z&to=2026-01-02T00%3A00%3A00Z", token))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/settings/speed-tests", token))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/devices/{id:D}/ping", token))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/speed-tests", new { }, token))
            Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/speed-tests?from=2026-01-01T00%3A00%3A00Z&to=2026-01-02T00%3A00%3A00Z", token))
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync("/api/v1/settings/speed-tests", token))
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/devices/{id:D}/ping", token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            DevicePingStatus? status = await response.Content.ReadFromJsonAsync<DevicePingStatus>(cancellationToken: token);
            Assert.IsNotNull(status);
            Assert.AreEqual("example.org", Assert.ContainsSingle(status.Targets).Target);
        }
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/ping/statuses", new[] { new PingDeviceSnapshot(id, version, ["example.org"]) }, token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Dictionary<Guid, DevicePingStatus>? statuses = await response.Content.ReadFromJsonAsync<Dictionary<Guid, DevicePingStatus>>(cancellationToken: token);
            Assert.IsNotNull(statuses);
            Assert.AreEqual("example.org", Assert.ContainsSingle(statuses[id].Targets).Target);
        }
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/speed/history", new SpeedHistoryQuery(now.AddDays(-1), now), token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsNotNull(await response.Content.ReadFromJsonAsync<SpeedHistoryPage>(cancellationToken: token));
        }
        using (WebApplicationFactory<GatewayHost::Program> gateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Clusters:network:Destinations:network:Address"] = address,
                ["Services:Identity:Url"] = "http://identity"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApiCredentialValidation>();
                services.AddSingleton<IApiCredentialValidation, CredentialValidation>();
            });
        }))
        using (HttpClient throughGateway = gateway.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
        {
            using (HttpResponseMessage denied = await throughGateway.GetAsync("/api/v1/speed-tests?from=2026-01-01T00%3A00%3A00Z&to=2026-01-02T00%3A00%3A00Z", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            throughGateway.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
            using (HttpResponseMessage allowed = await throughGateway.GetAsync("/api/v1/speed-tests?from=2026-01-01T00%3A00%3A00Z&to=2026-01-02T00%3A00%3A00Z", token))
                Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
            using (HttpResponseMessage internalApi = await throughGateway.GetAsync("/internal/v1/ping/settings", token))
                Assert.AreEqual(HttpStatusCode.NotFound, internalApi.StatusCode);
        }
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/ping/history", new PingHistoryQuery(id, allowedBucket, allowedBucket.AddMinutes(5), "example.org", "central"), token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsNotNull(await response.Content.ReadFromJsonAsync<PingHistoryPage>(cancellationToken: token));
        }
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            await using NetworkDbContext db = new(networkOptions);
            if (await db.PingSamples.AnyAsync(deadline.Token)) break;
            await Task.Delay(100, deadline.Token);
        }
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox";
        Assert.AreEqual(1, (int)(await command.ExecuteScalarAsync(token))!);
        Guid actor = Guid.CreateVersion7();
        PingSettingsSnapshot? pingSettings = await client.GetFromJsonAsync<PingSettingsSnapshot>("/internal/v1/ping/settings", token);
        Assert.IsNotNull(pingSettings);
        PingSettingsInput pingInput = new(pingSettings.IntervalSeconds, pingSettings.TimeoutSeconds, pingSettings.FailureThreshold,
            pingSettings.SuccessThreshold, pingSettings.MaxConcurrency, pingSettings.Version);
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/ping/settings", new PingSettingsCommand(pingInput, actor), token))
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/ping/settings", new PingSettingsCommand(pingInput, actor), token))
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        PingRetentionSnapshot? pingRetention = await client.GetFromJsonAsync<PingRetentionSnapshot>("/internal/v1/ping/retention", token);
        Assert.IsNotNull(pingRetention);
        PingRetentionPreviewRequest pingPreviewRequest = new(1, 1, pingRetention.Version);
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/ping/retention/preview", new PingRetentionPreviewCommand(pingPreviewRequest, actor), token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            PingRetentionPreview? preview = await response.Content.ReadFromJsonAsync<PingRetentionPreview>(cancellationToken: token);
            Assert.IsNotNull(preview);
            using HttpResponseMessage update = await client.PostAsJsonAsync("/internal/v1/ping/retention", new PingRetentionCommand(new PingRetentionInput(1, 1, pingRetention.Version, preview.ConfirmationToken), actor), token);
            Assert.AreEqual(HttpStatusCode.OK, update.StatusCode);
        }
        SpeedSettingsSnapshot? speedSettings = await client.GetFromJsonAsync<SpeedSettingsSnapshot>("/internal/v1/speed/settings", token);
        Assert.IsNotNull(speedSettings);
        SpeedSettingsInput input = new(false, 6, 2, 40, speedSettings.Version);
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/speed/settings", new SpeedSettingsCommand(input, actor), token))
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/speed/settings", new SpeedSettingsCommand(input, actor), token))
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        SpeedRetentionSnapshot? retention = await client.GetFromJsonAsync<SpeedRetentionSnapshot>("/internal/v1/speed/retention", token);
        Assert.IsNotNull(retention);
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/speed/retention/preview", new SpeedRetentionPreviewCommand(30, retention.Version, actor), token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            SpeedRetentionPreview? preview = await response.Content.ReadFromJsonAsync<SpeedRetentionPreview>(cancellationToken: token);
            Assert.IsNotNull(preview);
            using HttpResponseMessage update = await client.PostAsJsonAsync("/internal/v1/speed/retention", new SpeedRetentionCommand(new SpeedRetentionInput(30, retention.Version, preview.ConfirmationToken), actor), token);
            Assert.AreEqual(HttpStatusCode.OK, update.StatusCode);
        }
        using (HttpResponseMessage response = await client.PostAsync($"/internal/v1/speed/{Guid.CreateVersion7():D}/cancel", null, token))
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{id:D}/ping", token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsFalse((await response.Content.ReadAsStringAsync(token)).Contains("example.org", StringComparison.Ordinal));
            PublicDevice? result = await response.Content.ReadFromJsonAsync<PublicDevice>(cancellationToken: token);
            Assert.IsNotNull(result);
            Assert.AreEqual("Public Example", result.Name);
            Assert.IsTrue(result.HasPublicHistory);
            Assert.AreEqual(1d, result.LatencyMilliseconds);
            Assert.IsNotNull(result.ObservedAt);
        }
        string from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        string to = Uri.EscapeDataString(allowedBucket.AddMinutes(5).ToString("O"));
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{id:D}/ping/history?from={from}&to={to}", token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            PublicDeviceHistory? history = await response.Content.ReadFromJsonAsync<PublicDeviceHistory>(cancellationToken: token);
            Assert.IsNotNull(history);
            Assert.AreEqual(allowedBucket, Assert.ContainsSingle(history.Points).From);
        }
        string laterFrom = Uri.EscapeDataString(allowedBucket.AddMinutes(1).ToString("O"));
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{id:D}/ping/history?from={laterFrom}&to={to}", token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsEmpty((await response.Content.ReadFromJsonAsync<PublicDeviceHistory>(cancellationToken: token))!.Points);
        }
        publishedSince = allowedBucket.AddDays(-10);
        string past = Uri.EscapeDataString(allowedBucket.AddDays(-8).ToString("O"));
        string until = Uri.EscapeDataString(allowedBucket.AddDays(-5).ToString("O"));
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{id:D}/ping/history?from={past}&to={until}", token))
        {
            response.EnsureSuccessStatusCode();
            PublicDeviceHistory? history = await response.Content.ReadFromJsonAsync<PublicDeviceHistory>(cancellationToken: token);
            Assert.IsNotNull(history);
            Assert.AreSequenceEqual([allowedBucket.AddDays(-7), allowedBucket.AddDays(-6)], history.Points.Select(point => point.From));
        }
        await using (NetworkDbContext samples = new(networkOptions))
        {
            DateTimeOffset measured = allowedBucket.AddDays(-7).AddSeconds(10);
            samples.PingSamples.Add(new(id, "example.org", "192.0.2.1", "central", 2, measured, measured, PingOutcome.Success, 3));
            await samples.SaveChangesAsync(token);
        }
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/public-ping/history",
            new PingHistoryQuery(id, allowedBucket.AddDays(-8), allowedBucket.AddDays(-5), "untrusted.example", "central"), token))
        {
            response.EnsureSuccessStatusCode();
            PingHistoryPage? page = await response.Content.ReadFromJsonAsync<PingHistoryPage>(cancellationToken: token);
            Assert.IsNotNull(page);
            Assert.IsEmpty(page.Options);
            Assert.HasCount(2, page.Buckets);
            PingHistorySample sample = Assert.ContainsSingle(page.Items);
            Assert.AreEqual(3d, sample.LatencyMilliseconds);
            Assert.IsNull(sample.Target);
            Assert.IsNull(sample.ResolvedAddress);
        }
        publishedSince = allowedBucket.AddMinutes(-2);
        PingHistoryQuery oldRange = new(id, allowedBucket.AddDays(-8), allowedBucket.AddDays(-5), null, "central");
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/public-ping/history", oldRange, token))
        {
            response.EnsureSuccessStatusCode();
            PingHistoryPage? page = await response.Content.ReadFromJsonAsync<PingHistoryPage>(cancellationToken: token);
            Assert.IsNotNull(page);
            Assert.IsEmpty(page.Items);
            Assert.IsEmpty(page.Buckets);
            Assert.AreEqual(0L, page.Total);
            Assert.IsNull(page.LastObservedAt);
        }
        narrowDuringRead = true;
        policyReads = 0;
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/public-ping/history", oldRange, token))
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        policyReads = 0;
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{id:D}/ping/history?from={from}&to={to}", token))
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        narrowDuringRead = false;
        using (HttpResponseMessage response = await client.GetAsync($"/internal/v1/ping/{id:D}/publication-preview", token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            PublicDeviceHistory? history = await response.Content.ReadFromJsonAsync<PublicDeviceHistory>(cancellationToken: token);
            Assert.IsNotNull(history);
            Assert.Contains(point => point.From == allowedBucket, history.Points);
            Assert.IsTrue(history.Points.All(point => point.From >= allowedBucket));
        }
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/public-ping", new[] { id }, token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            PublicDevice[]? batch = await response.Content.ReadFromJsonAsync<PublicDevice[]>(cancellationToken: token);
            Assert.IsNotNull(batch);
            Assert.AreEqual(id, Assert.ContainsSingle(batch).Id);
        }
        Assert.AreEqual(2, batchReads);
        Guid[] requested = [id, changed, Guid.CreateVersion7(), withdrawn, disabled];
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/public-ping", requested, token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            PublicDevice[]? page = await response.Content.ReadFromJsonAsync<PublicDevice[]>(cancellationToken: token);
            Assert.IsNotNull(page);
            Assert.AreSequenceEqual(new[] { id, disabled }, page.Select(device => device.Id).ToArray());
            Assert.AreEqual(4, batchReads);
        }
        // Both withdrawn and modified policies have samples but must be excluded on the second read.
        await using (NetworkDbContext samples = new(networkOptions))
        {
            foreach (Guid sample in new[] { changed, withdrawn, disabled })
            {
                PingRollup point = new(sample, "example.org", "central", allowedBucket);
                point.Add(new PingSample(sample, "example.org", null, "central", 1, allowedBucket, allowedBucket, PingOutcome.Success, 9));
                point.Add(new PingSample(sample, "example.org", null, "central", 1, allowedBucket, allowedBucket, PingOutcome.Success, 5));
                samples.PingRollups.Add(point);
            }
            await samples.SaveChangesAsync(token);
        }
        string latencyStart = Uri.EscapeDataString(allowedBucket.AddMinutes(-5).ToString("O"));
        string latencyUrl = $"/internal/v1/public-ping/latency?from={latencyStart}&to={to}";
        using (HttpResponseMessage response = await client.PostAsJsonAsync(latencyUrl, requested, token))
        {
            response.EnsureSuccessStatusCode();
            PublicLatencyBucket[]? points = await response.Content.ReadFromJsonAsync<PublicLatencyBucket[]>(cancellationToken: token);
            Assert.IsNotNull(points);
            Assert.AreEqual(new PublicLatencyBucket(allowedBucket, 10, 2), Assert.ContainsSingle(points));
            Assert.AreEqual(6, batchReads);
        }
        using (HttpResponseMessage response = await client.PostAsJsonAsync(latencyUrl, new[] { id, id }, token))
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        legacyPolicies = true;
        policyReads = 0;
        using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/public-ping", new[] { id }, token))
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            PublicDevice[]? page = await response.Content.ReadFromJsonAsync<PublicDevice[]>(cancellationToken: token);
            Assert.IsNotNull(page);
            Assert.AreEqual(id, Assert.ContainsSingle(page).Id);
            Assert.AreEqual(2, policyReads);
        }
        withdrawDuringRead = true;
        policyReads = 0;
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{id:D}/ping", token))
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        published = true;
        policyReads = 0;
        using (HttpResponseMessage response = await client.GetAsync($"/api/v1/public/devices/{id:D}/ping/history?from={from}&to={to}", token))
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        published = true;
        policyReads = 0;
        using (HttpResponseMessage response = await client.GetAsync($"/internal/v1/ping/{id:D}/publication-preview", token))
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }, context.CancellationToken);

    private sealed class Source(Guid id, byte[] version) : IDevicePingSource
    {
        public async IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync([EnumeratorCancellation] CancellationToken token, Guid? deviceId = null)
        {
            if (deviceId is null || deviceId == id) yield return new(id, version, ["example.org"]);
            await Task.CompletedTask;
        }
        public Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token) => Task.FromResult(true);
        public Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token) => Task.FromResult(new DeviceMonitoringContext("Example", []));
    }
    private sealed class Probe : IPingProbe
    {
        public Task<PingMeasurement> MeasureAsync(string target, int timeoutSeconds, CancellationToken token) => Task.FromResult(new PingMeasurement(PingOutcome.Success, target, 1));
    }
    private sealed class CredentialValidation : IApiCredentialValidation
    {
        public Task<VerifiedApiCredentialResponse?> VerifyAsync(string value, CancellationToken token) =>
            Task.FromResult<VerifiedApiCredentialResponse?>(value == "valid" ? new(Guid.CreateVersion7(), "test", false) : null);
    }
}
