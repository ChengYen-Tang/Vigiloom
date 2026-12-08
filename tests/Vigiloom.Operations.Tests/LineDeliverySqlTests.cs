using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Application.Line;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class LineDeliverySqlTests(TestContext context)
{
    [TestMethod]
    public Task NotificationsAreGroupedAfterConfiguredWindow() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using WebApplicationFactory<Program> factory = await CreateHostAsync(database.ConnectionString, token);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        LineChannel channel = scope.ServiceProvider.GetRequiredService<LineChannel>();
        Guid actor = Guid.CreateVersion7();
        Assert.IsTrue(await channel.SaveAsync(new(false, "test-token", "test-secret", 10), actor, token));
        await channel.RecordCandidatesAsync(["Cgroup"], token);
        LineGroupView group = (await channel.GetAsync(token)).Groups.Single();
        Assert.IsTrue(await channel.SetGroupAsync(group.Id, "Ops", true, actor, token));
        Assert.IsTrue(await channel.SaveAsync(new(true, null, null), actor, token));
        IDbContextFactory<OperationsDbContext> contexts = factory.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
        await using (OperationsDbContext db = await contexts.CreateDbContextAsync(token))
        {
            db.Set<Notification>().AddRange(
                new Notification { MessageId = Guid.CreateVersion7(), Source = "ping", OccurredAt = DateTimeOffset.UtcNow, Title = "First", Detail = "Host A" },
                new Notification { MessageId = Guid.CreateVersion7(), Source = "ping", OccurredAt = DateTimeOffset.UtcNow, Title = "Second", Detail = "Host B" });
            for (int i = 0; i < 99; i++)
                db.Set<Notification>().Add(new Notification { MessageId = Guid.CreateVersion7(), Source = "ping",
                    OccurredAt = DateTimeOffset.UtcNow, Title = $"Additional {i}", Detail = "Unavailable" });
            await db.SaveChangesAsync(token);
        }
        MutableClock? clock = new();
        LineDeliveryQueue queue = new(contexts, scope.ServiceProvider.GetRequiredService<OutboxWriter>(), clock);
        await queue.EnqueueNewAsync(token);
        clock.Now = clock.Now.AddSeconds(9);
        await queue.EnqueueNewAsync(token);
        await using (OperationsDbContext db = await contexts.CreateDbContextAsync(token))
            Assert.AreEqual(0, await db.Set<LineDelivery>().CountAsync(token));
        clock.Now = clock.Now.AddSeconds(1);
        await new LineDeliveryQueue(contexts, scope.ServiceProvider.GetRequiredService<OutboxWriter>(), clock).EnqueueNewAsync(token);
        await queue.EnqueueNewAsync(token);
        await using OperationsDbContext result = await contexts.CreateDbContextAsync(token);
        LineDelivery[] deliveries = await result.Set<LineDelivery>().OrderBy(item => item.RowId).ToArrayAsync(token);
        Assert.HasCount(2, deliveries);
        string[] entries = deliveries.SelectMany(item => item.Text.Split("\n\n")).ToArray();
        Assert.HasCount(101, entries);
        Assert.Contains("First\nHost A", entries);
        Assert.Contains("Second\nHost B", entries);
        for (int i = 0; i < 99; i++) Assert.Contains($"Additional {i}\nUnavailable", entries);
    }, context.CancellationToken);

    [TestMethod]
    public Task DeliveryRetryUsesSameLineRequestAfterTransactionRollback() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using WebApplicationFactory<Program> factory = await CreateHostAsync(database.ConnectionString, token);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        LineChannel channel = scope.ServiceProvider.GetRequiredService<LineChannel>();
        Guid actor = Guid.CreateVersion7();
        Assert.IsTrue(await channel.SaveAsync(new(false, "test-token", "test-secret", 0), actor, token));
        await channel.RecordCandidatesAsync(["Cgroup"], token);
        LineGroupView group = (await channel.GetAsync(token)).Groups.Single();
        Assert.IsTrue(await channel.SetGroupAsync(group.Id, "Ops", true, actor, token));
        Assert.IsTrue(await channel.SaveAsync(new(true, null, null), actor, token));
        OperationAuditQueryService audit = scope.ServiceProvider.GetRequiredService<OperationAuditQueryService>();
        OperationAuditPage auditPage = await audit.QueryLineAsync(new OperationAuditQuery(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), 1), token);
        Assert.HasCount(3, auditPage.Items);
        Assert.IsTrue(auditPage.Items.All(entry => entry.ActorId == actor && entry.LineSettings is not null));
        Assert.DoesNotContain("test-token", System.Text.Json.JsonSerializer.Serialize(auditPage));
        Assert.DoesNotContain("test-secret", System.Text.Json.JsonSerializer.Serialize(auditPage));
        IDbContextFactory<OperationsDbContext> contexts = factory.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
        await using (OperationsDbContext db = await contexts.CreateDbContextAsync(token))
        {
            db.Set<Notification>().Add(new Notification { MessageId = Guid.CreateVersion7(), Source = "ping",
                OccurredAt = DateTimeOffset.UtcNow, Title = "Ping alert", Detail = "Host unavailable" });
            await db.SaveChangesAsync(token);
        }
        await scope.ServiceProvider.GetRequiredService<LineDeliveryQueue>().EnqueueNewAsync(token);
        Guid id;
        await using (OperationsDbContext db = await contexts.CreateDbContextAsync(token)) id = (await db.Set<LineDelivery>().SingleAsync(token)).Id;
        LineDeliveryStatus? status = scope.ServiceProvider.GetRequiredService<LineDeliveryStatus>();
        Assert.AreEqual("pending", (await status.GetAsync(id, token))!.Status);
        AcceptedThenConflict transport = new();
        using HttpClient client = new(transport);
        LineDeliveryHandler handler = new(contexts, new LinePushClient(client),
            factory.Services.GetRequiredService<IDataProtectionProvider>(), TimeProvider.System);
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
        {
            await handler.HandleAsync(new(id, LineDeliveryHandler.Type, "{}"), connection, transaction, token);
            await transaction.RollbackAsync(token);
        }
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
        {
            await handler.HandleAsync(new(id, LineDeliveryHandler.Type, "{}"), connection, transaction, token);
            await transaction.CommitAsync(token);
        }
        Assert.HasCount(2, transport.Requests);
        Assert.AreEqual(transport.Requests[0], transport.Requests[1]);
        Assert.AreEqual(id.ToString("D"), transport.Requests[0].Key);
        await using OperationsDbContext result = await contexts.CreateDbContextAsync(token);
        LineDelivery delivery = await result.Set<LineDelivery>().SingleAsync(token);
        Assert.IsNotNull(delivery.FirstAttemptAt);
        Assert.IsNotNull(delivery.CompletedAt);
        Assert.IsNull(delivery.FailureCode);
        Assert.AreEqual("accepted", (await status.GetAsync(id, token))!.Status);

        Guid? cancelled = await scope.ServiceProvider.GetRequiredService<LineDeliveryQueue>().EnqueueTestAsync(group.Id, token);
        Assert.IsNotNull(cancelled);
        Assert.IsTrue(await channel.SetGroupAsync(group.Id, "Ops", false, actor, token));
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
        {
            await handler.HandleAsync(new(cancelled.Value, LineDeliveryHandler.Type, "{}"), connection, transaction, token);
            await transaction.CommitAsync(token);
        }
        Assert.HasCount(2, transport.Requests);
        Assert.AreEqual("disabled", (await status.GetAsync(cancelled.Value, token))!.FailureCode);

        Assert.IsTrue(await channel.SetGroupAsync(group.Id, "Ops", true, actor, token));
        Guid? testId = await scope.ServiceProvider.GetRequiredService<LineDeliveryQueue>().EnqueueTestAsync(group.Id, token);
        Assert.IsNotNull(testId);
        OutboxDispatcher dispatcher = new(database.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance);
        await dispatcher.DispatchAsync(token);
        Assert.AreEqual("accepted", (await status.GetAsync(testId.Value, token))!.Status);
        Assert.HasCount(3, transport.Requests);
        IReadOnlyList<LineDeliverySummary> recent = await status.GetRecentAsync(token);
        Assert.IsTrue(recent.Single(x => x.Id == testId.Value).IsTest);
        Assert.IsFalse(recent.Single(x => x.Id == id).IsTest);
        Assert.AreEqual("accepted", recent.Single(x => x.Id == testId.Value).Status);
        Assert.AreEqual("failed", recent.Single(x => x.Id == cancelled.Value).Status);
        Assert.AreEqual("Ops", recent.Single(x => x.Id == cancelled.Value).GroupName);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT State FROM scheduling.Outbox WHERE MessageId = @id";
        command.Parameters.AddWithValue("@id", testId.Value);
        Assert.AreEqual(2, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
    }, context.CancellationToken);

    private static async Task<WebApplicationFactory<Program>> CreateHostAsync(string connectionString, CancellationToken token)
    {
        ServiceCollection services = new();
        services.AddModuleSqlServer<OperationsDbContext>(connectionString, "operations");
        services.AddModuleSqlServer<SchedulingDbContext>(connectionString, "scheduling");
        using ServiceProvider provider = services.BuildServiceProvider();
        await using (OperationsDbContext db = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
            await db.Database.MigrateAsync(token);
        await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token))
            await db.Database.MigrateAsync(token);
        WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = connectionString }));
            web.ConfigureTestServices(services =>
            {
                HostWorkers.RemoveBackgroundWork(services);
                services.RemoveAll<IDataProtectionProvider>();
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            });
        });
        _ = host.Services;
        return host;
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AcceptedThenConflict : HttpMessageHandler
    {
        public List<(string Key, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string key = request.Headers.GetValues("X-Line-Retry-Key").Single();
            bool repeated = Requests.Any(previous => previous.Key == key);
            Requests.Add((key, await request.Content!.ReadAsStringAsync(cancellationToken)));
            HttpResponseMessage response = new(repeated ? HttpStatusCode.Conflict : HttpStatusCode.OK);
            if (repeated) response.Headers.Add("X-Line-Accepted-Request-Id", "accepted");
            return response;
        }
    }
}
