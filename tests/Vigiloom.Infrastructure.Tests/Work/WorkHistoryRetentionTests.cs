using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Infrastructure.Tests.Work;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class WorkHistoryRetentionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task UpgradeRequiresPendingLegacyDeliveriesToFinish() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using SchedulingDbContext db = new(options);
            await db.Database.MigrateAsync("20261125180343_WorkReceipts", token);
            Guid id = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync($"""
                INSERT scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts)
                VALUES ({id}, N'temporal.service-work', N'pending', SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 0)
                """, token);
            SqlException failure = await Assert.ThrowsExactlyAsync<SqlException>(() => db.Database.MigrateAsync(token));
            Assert.AreEqual(51001, failure.Number);
            Assert.AreEqual(1, await db.Database.ExecuteSqlAsync($"UPDATE scheduling.Outbox SET State = 2, CompletedAt = SYSUTCDATETIME() WHERE MessageId = {id} AND State = 0", token));
            await db.Database.MigrateAsync(token);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task DispatcherClaimsDueAndExpiredWorkInAvailabilityOrder() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            Guid pendingFirst = Guid.CreateVersion7();
            Guid expired = Guid.CreateVersion7();
            Guid pendingSecond = Guid.CreateVersion7();
            Guid future = Guid.CreateVersion7();
            Guid active = Guid.CreateVersion7();
            EventTestHandler handler = new() { Fail = false };
            await using (SqlCommand setup = connection.CreateCommand())
            {
                setup.CommandText = """
                    DECLARE @now datetimeoffset = SYSUTCDATETIME();
                    INSERT scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts, LeaseId, LeaseUntil)
                    VALUES (@pendingFirst, @type, N'{}', @now, DATEADD(minute,-5,@now), 0, 0, NULL, NULL),
                           (@expired, @type, N'{}', @now, DATEADD(minute,-5,@now), 1, 1, @lease, DATEADD(minute,-2,@now)),
                           (@pendingSecond, @type, N'{}', @now, DATEADD(minute,-3,@now), 0, 0, NULL, NULL),
                           (@future, @type, N'{}', @now, DATEADD(minute,5,@now), 0, 0, NULL, NULL),
                           (@active, @type, N'{}', @now, DATEADD(minute,-10,@now), 1, 1, @lease, DATEADD(minute,5,@now));
                    """;
                setup.Parameters.AddWithValue("@pendingFirst", pendingFirst);
                setup.Parameters.AddWithValue("@expired", expired);
                setup.Parameters.AddWithValue("@pendingSecond", pendingSecond);
                setup.Parameters.AddWithValue("@future", future);
                setup.Parameters.AddWithValue("@active", active);
                setup.Parameters.AddWithValue("@lease", Guid.CreateVersion7());
                setup.Parameters.AddWithValue("@type", handler.MessageType);
                await setup.ExecuteNonQueryAsync(token);
            }

            OutboxDispatcher dispatcher = new(database.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance);
            await dispatcher.DispatchAsync(token);

            Assert.AreSequenceEqual(new[] { pendingFirst, expired, pendingSecond }, handler.DeliveredIds.ToArray());
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task CompletedEventsReleasePayloadAfterSuccessfulDispatch() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            EventTestHandler? handler = new();
            Guid id = Guid.CreateVersion7();
            string payload = "{\"event\":\"sample\"}";
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using (SqlTransaction tx = (SqlTransaction)await connection.BeginTransactionAsync(token))
            {
                await new OutboxWriter([handler]).WriteAsync(new(id, handler.MessageType, payload), connection, tx, token);
                await tx.CommitAsync(token);
            }
            OutboxDispatcher dispatcher = new(database.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance);
            await dispatcher.DispatchAsync(token);
            await using (SqlCommand check = connection.CreateCommand())
            {
                check.CommandText = "SELECT State, Payload FROM scheduling.Outbox WHERE MessageId = @id";
                check.Parameters.AddWithValue("@id", id);
                await using SqlDataReader reader = await check.ExecuteReaderAsync(token);
                Assert.IsTrue(await reader.ReadAsync(token));
                Assert.AreEqual(0, reader.GetInt32(0));
                Assert.AreEqual(payload, reader.GetString(1));
            }
            await using (SqlCommand retry = connection.CreateCommand())
            {
                retry.CommandText = "UPDATE scheduling.Outbox SET AvailableAt = SYSDATETIMEOFFSET() WHERE MessageId = @id";
                retry.Parameters.AddWithValue("@id", id);
                await retry.ExecuteNonQueryAsync(token);
            }
            handler.Fail = false;
            await dispatcher.DispatchAsync(token);
            await using SqlCommand completed = connection.CreateCommand();
            completed.CommandText = "SELECT State, Payload FROM scheduling.Outbox WHERE MessageId = @id";
            completed.Parameters.AddWithValue("@id", id);
            await using SqlDataReader result = await completed.ExecuteReaderAsync(token);
            Assert.IsTrue(await result.ReadAsync(token));
            Assert.AreEqual(2, result.GetInt32(0));
            Assert.AreEqual("{}", result.GetString(1));
            Assert.AreEqual(payload, handler.DeliveredPayload);
        }, TestContext.CancellationToken);

    private sealed class EventTestHandler : IOutboxHandler
    {
        public string MessageType => EventOutboxHandler.Type;
        public bool KeepRetrying => true;
        public bool ClearPayloadAfterCompletion => true;
        public bool Fail { get; set; } = true;
        public string? DeliveredPayload { get; private set; }
        public List<Guid> DeliveredIds { get; } = [];
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
        {
            if (Fail) throw new InvalidOperationException("Simulated delivery failure.");
            DeliveredPayload = message.Payload;
            DeliveredIds.Add(message.MessageId);
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public Task RemovesOnlyExpiredTerminalServiceDispatches() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using (SqlCommand setup = connection.CreateCommand())
            {
                setup.CommandText = """
                    INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts, CompletedAt)
                    VALUES (@oldDone, @type, N'{}', @old, @old, 2, 1, @old),
                           (@oldFailed, @type, N'{}', @old, @old, 3, 1, NULL),
                           (@pending, @type, N'{}', @old, @old, 0, 0, NULL),
                           (@leased, @type, N'{}', @old, @old, 1, 1, NULL),
                           (@newDone, @type, N'{}', @now, @now, 2, 1, @now),
                           (@eventDone, @eventType, N'{}', @old, @old, 2, 1, @old),
                           (@eventPending, @eventType, N'{}', @old, @old, 0, 0, NULL),
                           (@eventLeased, @eventType, N'{}', @old, @old, 1, 1, NULL),
                           (@eventNew, @eventType, N'{}', @now, @now, 2, 1, @now),
                           (@line, N'line.push.v1', N'{}', @old, @old, 2, 1, @old);
                    """;
                foreach (string? name in new[] { "oldDone", "oldFailed", "pending", "leased", "newDone", "eventDone", "eventPending", "eventLeased", "eventNew", "line" })
                    setup.Parameters.AddWithValue("@" + name, Guid.CreateVersion7());
                setup.Parameters.AddWithValue("@type", "temporal.service-work");
                setup.Parameters.AddWithValue("@eventType", EventOutboxHandler.Type);
                setup.Parameters.AddWithValue("@old", DateTimeOffset.UtcNow.AddDays(-10));
                setup.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow);
                await setup.ExecuteNonQueryAsync(token);
            }

            WorkHistoryRetention retention = new(database.ConnectionString);
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-5);
            Assert.AreEqual(3L, await retention.CountAsync(cutoff, token));
            Assert.AreEqual(1, await retention.DeleteBatchAsync(cutoff, 1, token));
            Assert.AreEqual(2, await retention.DeleteBatchAsync(cutoff, 500, token));
            Assert.AreEqual(0L, await retention.CountAsync(cutoff, token));
            await using SqlCommand count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox";
            Assert.AreEqual(7, (int)(await count.ExecuteScalarAsync(token))!);
        }, TestContext.CancellationToken);
}
