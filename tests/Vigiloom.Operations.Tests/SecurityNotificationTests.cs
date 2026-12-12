extern alias SecurityHost;

using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SecurityNotificationTests(TestContext context)
{
    [TestMethod]
    public Task SecurityNotificationSharesSourceTransaction() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
        Type? type = typeof(SecurityHost::Program).Assembly.GetType("Vigiloom.Security.EventNotificationWriter", throwOnError: true)!;
        INotificationWriter writer = (INotificationWriter)Activator.CreateInstance(type, new OutboxWriter([new Handler()], maxPayloadLength: null))!;
        NotificationRequest notification = new(Guid.CreateVersion7(), "sigma", DateTimeOffset.UtcNow, "Security alert", new string('測', 25000));
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
        {
            await writer.WriteAsync(notification, connection, transaction, token);
            await transaction.RollbackAsync(token);
        }
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
        {
            await writer.WriteBatchAsync([notification, notification], connection, transaction, token);
            await transaction.CommitAsync(token);
        }
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Payload FROM scheduling.Outbox";
        string? payload = (string?)await command.ExecuteScalarAsync(token);
        Assert.IsNotNull(payload);
        Infrastructure.Messaging.ServiceEvent? work = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(payload);
        Assert.IsNotNull(work);
        Assert.AreEqual(NotificationWork.Kind, work.Kind);
        Assert.AreEqual(notification, JsonSerializer.Deserialize<NotificationRequest>(work.Payload));
        command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox";
        Assert.AreEqual(1, (int)(await command.ExecuteScalarAsync(token))!);
    }, context.CancellationToken);

    private sealed class Handler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) => throw new NotSupportedException();
    }
}
