using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigiloom.Contracts.Operations;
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
public sealed class LegacyEventDeliveryTests(TestContext context)
{
    [TestMethod]
    public async Task PendingTemporalEventStillCompletesAfterSwitch()
    {
        var address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to an isolated Temporal instance.");
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            DbContextOptions<SchedulingDbContext> Scheduling(string connection) => new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(connection, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(Scheduling(source.ConnectionString))) await db.Database.MigrateAsync(token);
            await using (var db = new SchedulingDbContext(Scheduling(target.ConnectionString))) await db.Database.MigrateAsync(token);
            var queue = "vigiloom-legacy-test-" + Guid.CreateVersion7().ToString("N");
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Operations"] = target.ConnectionString });
            builder.Services.AddModuleSqlServer<OperationsDbContext>(target.ConnectionString, "operations");
            builder.Services.AddVigiloomTemporalClient(address, "default");
            builder.Services.AddScoped<NotificationWriter>();
            builder.Services.AddScoped<OperationAuditWriter>();
            builder.Services.AddScoped<TimelineWriter>();
            builder.Services.AddVigiloomTemporalWorker<OperationsWorkHandler>(queue);
            using var host = builder.Build();
            var factory = host.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (var db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var audit = new OperationAudit(Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow,
                new GroupChanged(GroupAction.Created, 0, 0));
            Guid id = default;
            try
            {
                using var scope = host.Services.CreateScope();
                await using (var db = new SchedulingDbContext(Scheduling(source.ConnectionString)))
                await using (var transaction = await db.Database.BeginTransactionAsync(token))
                {
                    id = await scope.ServiceProvider.GetRequiredService<TemporalWorkWriter>().WriteAsync(db, queue,
                        new ServiceWork(OperationAuditWork.Kind, JsonSerializer.Serialize(audit)), token);
                    await transaction.CommitAsync(token);
                }
                // Dispatch the old pending record before the legacy receiver is running.
                await new OutboxDispatcher(source.ConnectionString, scope.ServiceProvider.GetServices<IOutboxHandler>(),
                    NullLogger<OutboxDispatcher>.Instance).DispatchAsync(token);
                await host.StartAsync(token);
                await scope.ServiceProvider.GetRequiredService<ServiceWorkClient>().Get(id.ToString("D"))
                    .GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), token);
                var query = new OperationAuditQuery(audit.OccurredAt.AddMinutes(-1), audit.OccurredAt.AddMinutes(1));
                var result = await new OperationAuditQueryService(factory).QueryGroupsAsync(query, token);
                Assert.AreEqual(audit.ActorId, Assert.ContainsSingle(result.Items).ActorId);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
                if (id != default)
                {
                    using var scope = host.Services.CreateScope();
                    try
                    {
                        await scope.ServiceProvider.GetRequiredService<ITemporalClient>().WorkflowService.DeleteWorkflowExecutionAsync(new()
                        { Namespace = "default", WorkflowExecution = new() { WorkflowId = id.ToString("D") } });
                    }
                    catch (RpcException error) when (error.Code == RpcException.StatusCode.NotFound) { }
                }
            }
        }, outer), context.CancellationToken);
    }
}
