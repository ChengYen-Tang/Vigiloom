using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Infrastructure.Tests.Work;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class OutboxDispatchTests(TestContext context)
{
    [TestMethod]
    public Task UnavailableTransportPreservesOrderAndLetsLocalWorkContinue() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using SchedulingDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            RecordingHandler events = new("test.event") { Offline = true };
            RecordingHandler local = new("test.local");
            OutboxWriter writer = new([events, local]);
            Guid first = Guid.CreateVersion7();
            Guid second = Guid.CreateVersion7();
            Guid independent = Guid.CreateVersion7();
            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                await writer.WriteAsync(new(first, events.MessageType, "{}"), db, token);
                await writer.WriteAsync(new(second, events.MessageType, "{}"), db, token);
                await writer.WriteAsync(new(independent, local.MessageType, "{}"), db, token);
                await transaction.CommitAsync(token);
            }

            OutboxDispatcher dispatcher = new(database.ConnectionString, [events, local], NullLogger<OutboxDispatcher>.Instance);
            await dispatcher.DispatchAsync(token);
            Assert.AreEqual(first, Assert.ContainsSingle(events.Delivered));
            Assert.AreEqual(independent, Assert.ContainsSingle(local.Delivered));
            events.Offline = false;
            await dispatcher.DispatchAsync(token);
            Assert.AreSequenceEqual(new[] { first, first, second }, events.Delivered);
            Assert.HasCount(1, local.Delivered);
        }, context.CancellationToken);

    [TestMethod]
    public Task TypeSpecificDispatcherClaimsOnlyMatchingReadyAndExpiredMessages() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using SchedulingDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            RecordingHandler events = new("test.event");
            RecordingHandler notifications = new("test.notify");
            RecordingHandler caseVariant = new("test.Event");
            RecordingHandler spaceVariant = new("test.event ");
            OutboxWriter writer = new([events, notifications, caseVariant, spaceVariant]);
            Guid readyEvent = Guid.CreateVersion7();
            Guid expiredEvent = Guid.CreateVersion7();
            Guid expiredNotification = Guid.CreateVersion7();
            Guid similarType = Guid.CreateVersion7();
            Guid spacedType = Guid.CreateVersion7();

            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                await writer.WriteAsync(new(expiredNotification, notifications.MessageType, "{}"), db, token);
                await writer.WriteAsync(new(similarType, caseVariant.MessageType, "{}"), db, token);
                await writer.WriteAsync(new(spacedType, spaceVariant.MessageType, "{}"), db, token);
                await writer.WriteAsync(new(readyEvent, events.MessageType, "{}"), db, token);
                await writer.WriteAsync(new(expiredEvent, events.MessageType, "{}"), db, token);
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE scheduling.Outbox SET State = 1, Attempts = 1, LeaseId = {Guid.CreateVersion7()},
                        LeaseUntil = DATEADD(second, -1, SYSUTCDATETIME())
                    WHERE MessageId IN ({expiredEvent}, {expiredNotification})
                    """, token);
                await transaction.CommitAsync(token);
            }

            OutboxDispatcher dispatcher = new(database.ConnectionString, [events, notifications, caseVariant, spaceVariant], NullLogger<OutboxDispatcher>.Instance);
            await dispatcher.DispatchMessageTypeAsync(events.MessageType, token);
            Assert.AreSequenceEqual(new[] { readyEvent, expiredEvent }, events.Delivered, SequenceOrder.InAnyOrder);
            Assert.IsEmpty(notifications.Delivered);
            Assert.IsEmpty(caseVariant.Delivered);
            Assert.IsEmpty(spaceVariant.Delivered);

            await dispatcher.DispatchAsync(token);
            Assert.AreEqual(expiredNotification, Assert.ContainsSingle(notifications.Delivered));
            Assert.AreEqual(similarType, Assert.ContainsSingle(caseVariant.Delivered));
            Assert.AreEqual(spacedType, Assert.ContainsSingle(spaceVariant.Delivered));
            Assert.HasCount(2, events.Delivered);
        }, context.CancellationToken);

    private sealed class RecordingHandler(string messageType) : IOutboxHandler
    {
        public bool Offline { get; set; }
        public bool KeepRetrying => true;
        public bool IsTransportUnavailable(Exception error) => error is IOException;
        public string MessageType => messageType;
        public List<Guid> Delivered { get; } = [];
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
        {
            Delivered.Add(message.MessageId);
            if (Offline) throw new IOException();
            return Task.CompletedTask;
        }
    }
}
