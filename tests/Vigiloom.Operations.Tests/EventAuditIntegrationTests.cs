using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Operations;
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
    public async Task SourceTransactionDeliversAuditThroughRabbitAfterReceiverStarts()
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
            var subscription = new EventSubscription("test.operations." + suffix, [OperationAuditWork.Kind]);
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
            builder.Services.AddVigiloomEventWorkReceiver<OperationsWorkHandler>(subscription);
            using var host = builder.Build();
            var factory = host.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (var db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var audit = new OperationAudit(Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow,
                new GroupChanged(GroupAction.Created, 0, 0));
            try
            {
                using var scope = host.Services.CreateScope();
                var writer = new EventAuditWriter(scope.ServiceProvider.GetRequiredService<OutboxWriter>());
                await using var sql = new SqlConnection(source.ConnectionString);
                await sql.OpenAsync(token);
                await using (var tx = (SqlTransaction)await sql.BeginTransactionAsync(token))
                {
                    await writer.AppendAsync(sql, tx, audit, token);
                    await tx.CommitAsync(token);
                }
                await using var select = sql.CreateCommand();
                select.CommandText = "SELECT Payload FROM scheduling.Outbox";
                var message = JsonSerializer.Deserialize<ServiceEvent>((string)(await select.ExecuteScalarAsync(token))!)!;
                var dispatcher = new OutboxDispatcher(source.ConnectionString, scope.ServiceProvider.GetServices<IOutboxHandler>(), NullLogger<OutboxDispatcher>.Instance);
                await dispatcher.DispatchAsync(token);
                // The broker retains the message until the receiving service starts.
                await host.StartAsync(token);
                var query = new OperationAuditQuery(audit.OccurredAt.AddMinutes(-1), audit.OccurredAt.AddMinutes(1));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                while ((await new OperationAuditQueryService(factory).QueryGroupsAsync(query, timeout.Token)).Items.Count == 0)
                    await Task.Delay(100, timeout.Token);
                // A repeated delivery must not duplicate the business record.
                await scope.ServiceProvider.GetRequiredService<RabbitEventPublisher>().PublishAsync(message, token);
                await Task.Delay(1000, token);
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
}

