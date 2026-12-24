using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Operations.Domain;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class EventAuditIntegrationTests(TestContext context)
{
    [TestMethod]
    public async Task EventsSurviveBrokerFailureAndOfflineReceiverWithoutDuplicateEffects()
    {
        string? port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(source.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> targetScheduling = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(target.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(targetScheduling)) await db.Database.MigrateAsync(token);
            string suffix = Guid.CreateVersion7().ToString("N");
            EventSubscription subscription = new("test.operations." + suffix,
                [OperationAuditWork.Kind, PingTransitionDelivery.Kind, HealthTransitionDelivery.Kind, NotificationWork.Kind]);
            EventTopology topology = new("test.operations.exchange." + suffix, [subscription]);
            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Operations"] = target.ConnectionString,
                ["RabbitMQ:HostName"] = "127.0.0.1", ["RabbitMQ:Port"] = port
            });
            builder.Services.AddModuleSqlServer<OperationsDbContext>(target.ConnectionString, "operations");
            builder.Services.AddVigiloomEvents(topology);
            builder.Services.AddScoped<NotificationWriter>();
            builder.Services.AddScoped<OperationAuditWriter>();
            builder.Services.AddScoped<TimelineWriter>();
            builder.Services.AddSingleton<DeliveryTracker>();
            builder.Services.AddScoped<OperationsWorkHandler>();
            builder.Services.AddVigiloomEventReceiver<TrackingHandler>(subscription, consumerCount: 2);
            using IHost host = builder.Build();
            IDbContextFactory<OperationsDbContext> factory = host.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            OperationAudit audit = new(Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow,
                new GroupChanged(GroupAction.Created, 0, 0));
            NotificationRequest securityNotification = new(Guid.CreateVersion7(), "sigma", audit.OccurredAt, "Security alert", "Rule matched");
            try
            {
                using IServiceScope scope = host.Services.CreateScope();
                EventAuditWriter writer = new(scope.ServiceProvider.GetRequiredService<OutboxWriter>());
                await using SqlConnection sql = new(source.ConnectionString);
                await sql.OpenAsync(token);
                await using (SqlTransaction tx = (SqlTransaction)await sql.BeginTransactionAsync(token))
                {
                    await writer.AppendAsync(sql, tx, audit, token);
                    EventOutbox events = scope.ServiceProvider.GetRequiredService<EventOutbox>();
                    PingTransition ping = new(Guid.CreateVersion7(), "router.example", 5, audit.OccurredAt,
                        Reachability.Reachable, Reachability.Unreachable, new DeviceMonitoringContext("Router", []));
                    PingTransition recovered = ping with { Generation = 6, OccurredAt = audit.OccurredAt.AddSeconds(1),
                        Previous = Reachability.Unreachable, Current = Reachability.Reachable };
                    HealthTransition health = new(Guid.CreateVersion7(), Guid.CreateVersion7(), null, 6,
                        ServiceHealthState.Unhealthy, audit.OccurredAt, "Orders", "production");
                    await events.WriteAsync(new(Guid.CreateVersion7(), PingTransitionDelivery.Kind,
                        JsonSerializer.Serialize(new PingTransitionDelivery(recovered, 5))), sql, tx, token);
                    await events.WriteAsync(new(Guid.CreateVersion7(), PingTransitionDelivery.Kind,
                        JsonSerializer.Serialize(new PingTransitionDelivery(ping, 0))), sql, tx, token);
                    await events.WriteAsync(new(Guid.CreateVersion7(), HealthTransitionDelivery.Kind,
                        JsonSerializer.Serialize(new HealthTransitionDelivery(health, 0, []))), sql, tx, token);
                    await events.WriteAsync(new(Guid.CreateVersion7(), NotificationWork.Kind,
                        JsonSerializer.Serialize(securityNotification)), sql, tx, token);
                    await tx.CommitAsync(token);
                }
                await using SqlCommand select = sql.CreateCommand();
                select.CommandText = "SELECT TOP (1) Payload FROM scheduling.Outbox ORDER BY RowId";
                ServiceEvent message = JsonSerializer.Deserialize<ServiceEvent>((string)(await select.ExecuteScalarAsync(token))!)!;
                DeliveryTracker? tracker = host.Services.GetRequiredService<DeliveryTracker>();
                tracker.Id = message.Id;
                IConfigurationRoot unavailableConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["RabbitMQ:HostName"] = "127.0.0.1", ["RabbitMQ:Port"] = "1" }).Build();
                await using (RabbitConnection unavailable = new(unavailableConfig))
                {
                    await using RabbitEventPublisher publisher = new(unavailable, topology);
                    EventOutboxHandler handler = new(publisher);
                    OutboxDispatcher retry = new(source.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance);
                    await retry.DispatchAsync(token);
                }
                select.CommandText = """
                    SELECT COUNT(*) FROM scheduling.Outbox
                    WHERE State = 0 AND AvailableAt <= SYSUTCDATETIME() AND LeaseId IS NULL
                      AND ((MessageId = @first AND Attempts = 1 AND LastFailureCode = 'transport_unavailable')
                           OR (MessageId <> @first AND Attempts = 0))
                    """;
                select.Parameters.Add("@first", System.Data.SqlDbType.UniqueIdentifier).Value = message.Id;
                Assert.AreEqual(5, (int)(await select.ExecuteScalarAsync(token))!);
                OutboxDispatcher dispatcher = new(source.ConnectionString, scope.ServiceProvider.GetServices<IOutboxHandler>(), NullLogger<OutboxDispatcher>.Instance);
                await dispatcher.DispatchAsync(token);
                // The broker retains the message until the receiving service starts.
                await host.StartAsync(token);
                OperationAuditQuery query = new(audit.OccurredAt.AddMinutes(-1), audit.OccurredAt.AddMinutes(1));
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                while ((await new OperationAuditQueryService(factory).QueryGroupsAsync(query, timeout.Token)).Items.Count == 0)
                    await Task.Delay(100, timeout.Token);
                while (true)
                {
                    await using OperationsDbContext targetDb = await factory.CreateDbContextAsync(timeout.Token);
                    bool pingRecovered = await targetDb.Set<PingAlert>().AnyAsync(item => item.RecoveredAt != null, timeout.Token);
                    int healthCount = await targetDb.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM operations.ServiceHealthAlerts").SingleAsync(timeout.Token);
                    bool securitySaved = await targetDb.Set<Notification>().AnyAsync(item => item.MessageId == securityNotification.MessageId, timeout.Token);
                    if (pingRecovered && healthCount == 1 && securitySaved) break;
                    await Task.Delay(100, timeout.Token);
                }
                // A repeated delivery must not duplicate the business record.
                await scope.ServiceProvider.GetRequiredService<RabbitEventPublisher>().PublishAsync(message, token);
                await tracker.Repeated.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                OperationAuditPage result = await new OperationAuditQueryService(factory).QueryGroupsAsync(query, token);
                Assert.HasCount(1, result.Items);
                Assert.AreEqual(audit.ActorId, result.Items.Single().ActorId);
                await using OperationsDbContext applied = await factory.CreateDbContextAsync(token);
                Assert.AreEqual(6L, (await applied.Set<PingTransitionCursor>().SingleAsync(token)).Generation);
                Assert.AreEqual(1, await applied.Set<PingAlert>().CountAsync(token));
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
                RabbitMQ.Client.IConnection connection = await host.Services.GetRequiredService<RabbitConnection>().GetAsync(CancellationToken.None);
                await using RabbitMQ.Client.IChannel channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);
                await channel.QueueDeleteAsync(subscription.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
                await channel.ExchangeDeleteAsync(topology.Exchange, cancellationToken: CancellationToken.None);
            }
        }, outerToken), context.CancellationToken);
    }

    private sealed class DeliveryTracker
    {
        private int count;
        public Guid Id { get; set; }
        public TaskCompletionSource Repeated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Record(Guid id)
        {
            if (id == Id && Interlocked.Increment(ref count) == 2) Repeated.TrySetResult();
        }
    }

    private sealed class TrackingHandler(OperationsWorkHandler handler, DeliveryTracker tracker) : IServiceEventHandler
    {
        public async Task HandleAsync(ServiceEvent message, CancellationToken token)
        {
            await handler.ExecuteAsync(new(message.Kind, message.Payload, message.Id.ToString("D")), token);
            tracker.Record(message.Id);
        }
    }
}
