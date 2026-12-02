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
        var port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
            await using (var db = new NetworkDbContext(options)) await db.Database.MigrateAsync(token);
            var resourceOptions = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using (var db = new ResourcesDbContext(resourceOptions)) await db.Database.MigrateAsync(token);
            var schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(schedulingOptions)) await db.Database.MigrateAsync(token);
            var device = new Device("Router", "router.example", false, DateTimeOffset.UtcNow);
            var suffix = Guid.CreateVersion7().ToString("N");
            var subscription = new EventSubscription("test.network." + suffix, [nameof(NetworkDeviceChanged)]);
            var agent = new EventSubscription("test.agent." + suffix, [nameof(AgentDeviceChanged)]);
            var topology = new EventTopology("test.network.exchange." + suffix, [subscription, agent]);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["RabbitMQ:HostName"] = "127.0.0.1", ["RabbitMQ:Port"] = port }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddSingleton(TimeProvider.System);
            services.AddPooledDbContextFactory<NetworkDbContext>(builder => builder.UseSqlServer(database.ConnectionString));
            services.AddSingleton<IDevicePingSource>(new TestDevicePingSource(new PooledDbContextFactory<ResourcesDbContext>(resourceOptions)));
            services.AddScoped<IOperationAuditWriter<OperationAudit>>(_ => new EventAuditWriter(new OutboxWriter([])));
            services.AddScoped<PingSettings>();
            services.AddScoped<PingStore>();
            services.AddScoped<NetworkHost::Vigiloom.Network.DeviceChangeHandler>();
            services.AddScoped<IServiceEventHandler, EventWorkAdapter<NetworkHost::Vigiloom.Network.DeviceChangeHandler>>();
            using var provider = services.BuildServiceProvider();
            await using var connection = new RabbitConnection(config);
            using var receiver = new RabbitEventReceiver(connection, topology, subscription,
                provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<RabbitEventReceiver>.Instance);
            try
            {
                await receiver.StartAsync(token);
                var publisher = new RabbitEventPublisher(connection, topology);
                var handler = new EventOutboxHandler(publisher);
                await using (var db = new ResourcesDbContext(resourceOptions))
                await using (var tx = await db.Database.BeginTransactionAsync(token))
                {
                    db.Devices.Add(device);
                    await new DeviceChangeOutbox(new ResourceWork(new EventOutbox(new OutboxWriter([handler]))))
                        .CommitAsync(db, device, token);
                }
                await new OutboxDispatcher(database.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance).DispatchAsync(token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                while (true)
                {
                    await using var db = new NetworkDbContext(options);
                    if (await db.PingTargets.AnyAsync(x => x.DeviceId == device.Id && x.Target == "router.example" && x.Enabled, timeout.Token)) break;
                    await Task.Delay(100, timeout.Token);
                }
            }
            finally
            {
                await receiver.StopAsync(CancellationToken.None);
                var broker = await connection.GetAsync(CancellationToken.None);
                await using var channel = await broker.CreateChannelAsync(cancellationToken: CancellationToken.None);
                await channel.QueueDeleteAsync(subscription.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
                await channel.QueueDeleteAsync(agent.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
                await channel.ExchangeDeleteAsync(topology.Exchange, cancellationToken: CancellationToken.None);
            }
        }, context.CancellationToken);
    }

    [TestMethod]
    public Task TwoNetworkHostsShareDueTargets() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        var options = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
        var scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (var db = new NetworkDbContext(options)) await db.Database.MigrateAsync(token);
        await using (var db = new SchedulingDbContext(scheduling)) await db.Database.MigrateAsync(token);
        var version = new byte[8];
        var devices = new[] { new PingDeviceSnapshot(Guid.CreateVersion7(), version, ["first.example"]),
            new PingDeviceSnapshot(Guid.CreateVersion7(), version, ["second.example"]) };
        await using (var db = new NetworkDbContext(options))
        {
            db.PingSettings.Add(new PingSetting { MaxConcurrency = 1, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            foreach (var device in devices)
                db.PingTargets.Add(new PingTargetState { DeviceId = device.Id, Target = device.Targets[0], DeviceVersion = version,
                    Enabled = true, DueAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
            await db.SaveChangesAsync(token);
        }
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstProbe = new Probe(release.Task);
        var secondProbe = new Probe(release.Task);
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
                foreach (var item in services.Where(item => item.ImplementationType?.Name is "WorkDispatcher" or "SpeedWorker").ToArray()) services.Remove(item);
            });
        });
        try
        {
            using var first = Create(firstProbe);
            using var firstClient = first.CreateClient();
            var firstTarget = await firstProbe.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            using var second = Create(secondProbe);
            using var secondClient = second.CreateClient();
            var secondTarget = await secondProbe.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            Assert.AreNotEqual(firstTarget, secondTarget);
            release.TrySetResult();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                await using var db = new NetworkDbContext(options);
                if (await db.PingSamples.CountAsync(deadline.Token) == 2) break;
                await Task.Delay(100, deadline.Token);
            }
        }
        finally { release.TrySetResult(); }
    }, context.CancellationToken);

    private sealed class Source(PingDeviceSnapshot[] devices) : IDevicePingSource
    {
        public async IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync([EnumeratorCancellation] CancellationToken token)
        { foreach (var device in devices) yield return device; await Task.CompletedTask; }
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
