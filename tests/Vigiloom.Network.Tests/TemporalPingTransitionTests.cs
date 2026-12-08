using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Network.Application;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Network.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TemporalPingTransitionTests(TestContext context)
{
    [TestMethod]
    public Task PersistsDeliveryWithTransactionAndPreservesPredecessor() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
        EventPingTransitionSink sink = new(new OutboxWriter([new Handler()]));
        PingTransition transition = new(Guid.CreateVersion7(), "example.org", 12, DateTimeOffset.UtcNow,
            Reachability.Reachable, Reachability.Unreachable, new DeviceMonitoringContext("Server", []), 7);
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
        {
            await sink.RecordAsync(transition, connection, transaction, token);
            await transaction.RollbackAsync(token);
        }
        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
        {
            await sink.RecordAsync(transition, connection, transaction, token);
            await transaction.CommitAsync(token);
        }
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT Payload FROM scheduling.Outbox";
        string? payload = (string?)await command.ExecuteScalarAsync(token);
        Assert.IsNotNull(payload);
        Infrastructure.Messaging.ServiceEvent? request = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(payload);
        Assert.IsNotNull(request);
        PingTransitionDelivery? delivery = JsonSerializer.Deserialize<PingTransitionDelivery>(request.Payload);
        Assert.IsNotNull(delivery);
        Assert.AreEqual(7L, delivery.PreviousTransitionGeneration);
        Assert.AreEqual(transition.DeviceId, delivery.Transition.DeviceId);
        command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox";
        Assert.AreEqual(1, (int)(await command.ExecuteScalarAsync(token))!);
    }, context.CancellationToken);

    private sealed class Handler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
