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
        var port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            var scheduling = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(source.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(scheduling)) await db.Database.MigrateAsync(token);
            var targetScheduling = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(target.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(targetScheduling)) await db.Database.MigrateAsync(token);
            var suffix = Guid.CreateVersion7().ToString("N");
            var subscription = new EventSubscription("test.operations." + suffix,
                [OperationAuditWork.Kind, PingTransitionDelivery.Kind, HealthTransitionDelivery.Kind, NotificationWork.Kind]);
            var topology = new EventTopology("test.operations.exchange." + suffix, [subscription]);
            var builder = Host.CreateApplicationBuilder();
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
            builder.Services.AddVigiloomEventReceiver<TrackingHandler>(subscription);
            using var host = builder.Build();
            var factory = host.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (var db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var audit = new OperationAudit(Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow,
                new GroupChanged(GroupAction.Created, 0, 0));
            var securityNotification = new NotificationRequest(Guid.CreateVersion7(), "sigma", audit.OccurredAt, "Security alert", "Rule matched");
            try
            {
                using var scope = host.Services.CreateScope();
                var writer = new EventAuditWriter(scope.ServiceProvider.GetRequiredService<OutboxWriter>());
                await using var sql = new SqlConnection(source.ConnectionString);
                await sql.OpenAsync(token);
                await using (var tx = (SqlTransaction)await sql.BeginTransactionAsync(token))
                {
                    await writer.AppendAsync(sql, tx, audit, token);
                    var events = scope.ServiceProvider.GetRequiredService<EventOutbox>();
                    var ping = new PingTransition(Guid.CreateVersion7(), "router.example", 5, audit.OccurredAt,
                        Reachability.Reachable, Reachability.Unreachable, new DeviceMonitoringContext("Router", []));
                    var health = new HealthTransition(Guid.CreateVersion7(), Guid.CreateVersion7(), null, 6,
                        ServiceHealthState.Unhealthy, audit.OccurredAt, "Orders", "production");
                    await events.WriteAsync(new(Guid.CreateVersion7(), PingTransitionDelivery.Kind,
                        JsonSerializer.Serialize(new PingTransitionDelivery(ping, 0))), sql, tx, token);
                    await events.WriteAsync(new(Guid.CreateVersion7(), HealthTransitionDelivery.Kind,
                        JsonSerializer.Serialize(new HealthTransitionDelivery(health, 0, []))), sql, tx, token);
                    await events.WriteAsync(new(Guid.CreateVersion7(), NotificationWork.Kind,
                        JsonSerializer.Serialize(securityNotification)), sql, tx, token);
                    await tx.CommitAsync(token);
                }
                await using var select = sql.CreateCommand();
                select.CommandText = "SELECT TOP (1) Payload FROM scheduling.Outbox ORDER BY RowId";
                var message = JsonSerializer.Deserialize<ServiceEvent>((string)(await select.ExecuteScalarAsync(token))!)!;
                var tracker = host.Services.GetRequiredService<DeliveryTracker>();
                tracker.Id = message.Id;
                var unavailableConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["RabbitMQ:HostName"] = "127.0.0.1", ["RabbitMQ:Port"] = "1" }).Build();
                await using (var unavailable = new RabbitConnection(unavailableConfig))
                {
                    var handler = new EventOutboxHandler(new RabbitEventPublisher(unavailable, topology));
                    var retry = new OutboxDispatcher(source.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance);
                    await retry.DispatchAsync(token);
                }
                select.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox WHERE State = 0 AND Attempts = 1";
                Assert.AreEqual(4, (int)(await select.ExecuteScalarAsync(token))!);
                // Advance the retry time only in this isolated test database.
                select.CommandText = "UPDATE scheduling.Outbox SET AvailableAt = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')";
                await select.ExecuteNonQueryAsync(token);
                var dispatcher = new OutboxDispatcher(source.ConnectionString, scope.ServiceProvider.GetServices<IOutboxHandler>(), NullLogger<OutboxDispatcher>.Instance);
                await dispatcher.DispatchAsync(token);
                // The broker retains the message until the receiving service starts.
                await host.StartAsync(token);
                var query = new OperationAuditQuery(audit.OccurredAt.AddMinutes(-1), audit.OccurredAt.AddMinutes(1));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                while ((await new OperationAuditQueryService(factory).QueryGroupsAsync(query, timeout.Token)).Items.Count == 0)
                    await Task.Delay(100, timeout.Token);
                while (true)
                {
                    await using var targetDb = await factory.CreateDbContextAsync(timeout.Token);
                    var pingCount = await targetDb.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM operations.PingAlerts").SingleAsync(timeout.Token);
                    var healthCount = await targetDb.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM operations.ServiceHealthAlerts").SingleAsync(timeout.Token);
                    var securitySaved = await targetDb.Set<Notification>().AnyAsync(item => item.MessageId == securityNotification.MessageId, timeout.Token);
                    if (pingCount == 1 && healthCount == 1 && securitySaved) break;
                    await Task.Delay(100, timeout.Token);
                }
                // A repeated delivery must not duplicate the business record.
                await scope.ServiceProvider.GetRequiredService<RabbitEventPublisher>().PublishAsync(message, token);
                await tracker.Repeated.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                var result = await new OperationAuditQueryService(factory).QueryGroupsAsync(query, token);
                Assert.HasCount(1, result.Items);
                Assert.AreEqual(audit.ActorId, result.Items.Single().ActorId);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
                var connection = await host.Services.GetRequiredService<RabbitConnection>().GetAsync(CancellationToken.None);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken.None);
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
