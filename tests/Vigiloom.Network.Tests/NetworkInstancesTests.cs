extern alias NetworkHost;

using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Network.Application;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;
using Vigiloom.Network.Tests.Fixtures;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Network.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class NetworkInstancesTests(TestContext context)
{
    [TestMethod]
    public async Task DeviceEventUpdatesNetworkTargetThroughRabbit()
    {
        string? port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
            await using (NetworkDbContext db = new(options)) await db.Database.MigrateAsync(token);
            DbContextOptions<ResourcesDbContext> resourceOptions = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using (ResourcesDbContext db = new(resourceOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
            Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
            string suffix = Guid.CreateVersion7().ToString("N");
            EventSubscription subscription = new("test.network." + suffix, [nameof(NetworkDeviceChanged)]);
            EventSubscription agent = new("test.agent." + suffix, [nameof(AgentDeviceChanged)]);
            EventTopology topology = new("test.network.exchange." + suffix, [subscription, agent]);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["RabbitMQ:HostName"] = "127.0.0.1", ["RabbitMQ:Port"] = port }).Build();
            ServiceCollection services = new();
            services.AddSingleton<IConfiguration>(config);
            services.AddSingleton(TimeProvider.System);
            services.AddPooledDbContextFactory<NetworkDbContext>(builder => builder.UseSqlServer(database.ConnectionString));
            services.AddSingleton<IDevicePingSource>(new TestDevicePingSource(new PooledDbContextFactory<ResourcesDbContext>(resourceOptions)));
            services.AddScoped<IOperationAuditWriter<OperationAudit>>(_ => new EventAuditWriter(new OutboxWriter([])));
            services.AddScoped<PingSettings>();
            services.AddScoped<PingStore>();
            services.AddScoped<NetworkHost::Vigiloom.Network.DeviceChangeHandler>();
            services.AddScoped<IServiceEventHandler, EventWorkAdapter<NetworkHost::Vigiloom.Network.DeviceChangeHandler>>();
            using ServiceProvider provider = services.BuildServiceProvider();
            await using RabbitConnection connection = new(config);
            using RabbitEventReceiver receiver = new(connection, topology, subscription,
                provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<RabbitEventReceiver>.Instance);
            try
            {
                await receiver.StartAsync(token);
                await using RabbitEventPublisher publisher = new(connection, topology);
                EventOutboxHandler handler = new(publisher);
                await using (ResourcesDbContext db = new(resourceOptions))
                await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
                {
                    db.Devices.Add(device);
                    await new DeviceChangeOutbox(new ResourceWork(new EventOutbox(new OutboxWriter([handler]))))
                        .CommitAsync(db, device, token);
                }
                await new OutboxDispatcher(database.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance).DispatchAsync(token);
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                while (true)
                {
                    await using NetworkDbContext db = new(options);
                    if (await db.PingTargets.AnyAsync(x => x.DeviceId == device.Id && x.Target == "router.example" && x.Enabled, timeout.Token)) break;
                    await Task.Delay(100, timeout.Token);
                }
            }
            finally
            {
                await receiver.StopAsync(CancellationToken.None);
                RabbitMQ.Client.IConnection broker = await connection.GetAsync(CancellationToken.None);
                await using RabbitMQ.Client.IChannel channel = await broker.CreateChannelAsync(cancellationToken: CancellationToken.None);
                await channel.QueueDeleteAsync(subscription.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
                await channel.QueueDeleteAsync(agent.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
                await channel.ExchangeDeleteAsync(topology.Exchange, cancellationToken: CancellationToken.None);
            }
        }, context.CancellationToken);
    }

    [TestMethod]
    public Task TwoNetworkHostsShareDueTargets() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
        DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (NetworkDbContext db = new(options)) await db.Database.MigrateAsync(token);
        await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
        byte[] version = new byte[8];
        PingDeviceSnapshot[] devices = [ new PingDeviceSnapshot(Guid.CreateVersion7(), version, ["first.example"]),
            new PingDeviceSnapshot(Guid.CreateVersion7(), version, ["second.example"]) ];
        await using (NetworkDbContext db = new(options))
        {
            db.PingSettings.Add(new PingSetting { MaxConcurrency = 1, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            foreach (PingDeviceSnapshot? device in devices)
                db.PingTargets.Add(new PingTargetState { DeviceId = device.Id, Target = device.Targets[0], DeviceVersion = version,
                    Enabled = true, DueAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
            await db.SaveChangesAsync(token);
        }
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Probe firstProbe = new(release.Task);
        Probe secondProbe = new(release.Task);
        WebApplicationFactory<NetworkHost::Program> Create(Probe probe) => new WebApplicationFactory<NetworkHost::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.UseSetting("Temporal:EnableNetworkWorker", "false");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Network"] = database.ConnectionString, ["Hangfire:Enabled"] = "false", ["Temporal:EnableNetworkWorker"] = "false" }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDevicePingSource>();
                services.AddSingleton<IDevicePingSource>(new Source(devices));
                services.RemoveAll<IPingProbe>();
                services.AddSingleton<IPingProbe>(probe);
                foreach (ServiceDescriptor? item in services.Where(item => item.ImplementationType?.Name is "WorkDispatcher" or "SpeedWorker").ToArray()) services.Remove(item);
            });
        });
        try
        {
            using WebApplicationFactory<NetworkHost::Program> first = Create(firstProbe);
            using HttpClient firstClient = first.CreateClient();
            string firstTarget = await firstProbe.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            using WebApplicationFactory<NetworkHost::Program> second = Create(secondProbe);
            using HttpClient secondClient = second.CreateClient();
            string secondTarget = await secondProbe.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            Assert.AreNotEqual(firstTarget, secondTarget);
            release.TrySetResult();
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                await using NetworkDbContext db = new(options);
                if (await db.PingSamples.CountAsync(deadline.Token) == 2) break;
                await Task.Delay(100, deadline.Token);
            }
        }
        finally { release.TrySetResult(); }
    }, context.CancellationToken);

    private sealed class Source(PingDeviceSnapshot[] devices) : IDevicePingSource
    {
        public async IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync([EnumeratorCancellation] CancellationToken token, Guid? deviceId = null)
        {
            foreach (PingDeviceSnapshot device in devices)
                if (deviceId is null || device.Id == deviceId) yield return device;
            await Task.CompletedTask;
        }
        public Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token) => Task.FromResult(true);
        public Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token) => Task.FromResult(new DeviceMonitoringContext("Device", []));
    }
    private sealed class Probe(Task release) : IPingProbe
    {
        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<PingMeasurement> MeasureAsync(string target, int timeoutSeconds, CancellationToken token)
        {
            Started.TrySetResult(target);
            await release.WaitAsync(token);
            return new(PingOutcome.Success, target, 1);
        }
    }
}
