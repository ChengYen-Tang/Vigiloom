using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data.Common;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Application.Contracts;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Detection;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IocHostLogTests(TestContext context)
{
    [TestMethod]
    public Task MatchingEvent_IsStoredWithSourceAndOriginalEvent() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource source = new() { Key = "signature-base", Enabled = true, IocDetectionEnabled = true, LastSuccessfulCheckAt = now };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = new string('a', 40), RetrievedAt = now,
                Digest = new byte[32], Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", Normalized = true };
            IntelligenceActivation activation = new() { SourceId = source.Id, RevisionId = revision.Id, ActivatedAt = now };
            await using (SecurityAnalysisDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision); db.IntelligenceActivations.Add(activation);
                await db.SaveChangesAsync(token);
            }
            Guid agent = Guid.CreateVersion7(); Guid device = Guid.CreateVersion7(); Guid id = Guid.CreateVersion7();
            const string xml = """
                <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System><EventID>3</EventID><Channel>Microsoft-Windows-Sysmon/Operational</Channel></System><EventData><Data Name="DestinationIp">192.0.2.1</Data></EventData></Event>
                """;
            HostLogEntry log = new(agent, id, Guid.CreateVersion7(), AgentLogSourceKind.WindowsEvent, "Sysmon", 1, now, now, xml, null, 3, null, null, null, null);
            IocSourceSnapshot selection = new(IocSourceAvailability.Ready, source.Id, revision.Id, Convert.ToBase64String(activation.Version), revision.UpstreamVersion, "test", 1, 0);
            Notices notices = new();
            Timeline timeline = new();
            IocHostLogHandler handler = new(new Source(selection), new Logs(log), TimeProvider.System, NullLogger<IocHostLogHandler>.Instance, notices, timeline);
            HostLogDispatch dispatch = new(agent, device, 0, [id]);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
            {
                OutboxMessage message = new(Guid.CreateVersion7(), HostLogDispatch.IocMessageType, JsonSerializer.Serialize(dispatch));
                IocHostLogHandler unavailable = new(new Source(selection with { Availability = IocSourceAvailability.Stale }), new Logs(log), TimeProvider.System, NullLogger<IocHostLogHandler>.Instance);
                await Assert.ThrowsAsync<InvalidOperationException>(() => unavailable.HandleAsync(message, connection, transaction, token));
                IocHostLogHandler replaced = new(new Source(selection with { ActivationVersion = "superseded" }), new Logs(log), TimeProvider.System, NullLogger<IocHostLogHandler>.Instance, notices, timeline);
                await Assert.ThrowsAsync<InvalidOperationException>(() => replaced.HandleAsync(message, connection, transaction, token));
                Assert.IsEmpty(notices.Items);
                Assert.IsEmpty(timeline.Items);
                await handler.HandleAsync(message, connection, transaction, token);
                await transaction.CommitAsync(token);
            }
            await using SecurityAnalysisDbContext verify = new(options);
            Domain.Detection.IocDetection match = await verify.IocDetections.SingleAsync(token);
            Assert.AreEqual(id, match.MessageId);
            Assert.AreEqual(revision.Id, match.RevisionId);
            Assert.AreEqual("192.0.2.1", match.Value);
            Assert.AreEqual("DestinationIp", match.Field);
            NotificationRequest notice = Assert.ContainsSingle(notices.Items);
            Assert.AreEqual("ioc", notice.Source);
            Assert.AreEqual(id, notice.EvidenceId);
            Assert.AreEqual(device, notice.ResourceId);
            EventTimelineEntry entry = Assert.ContainsSingle(timeline.Items);
            Assert.AreEqual("ioc", entry.Source);
            Assert.AreEqual(device, entry.ResourceId);
            Assert.Contains("192.0.2.1", entry.Summary);
            Assert.AreEqual(now, entry.Time);
            await using (SqlTransaction replay = (SqlTransaction)await connection.BeginTransactionAsync(token))
            {
                await handler.HandleAsync(new(Guid.CreateVersion7(), HostLogDispatch.IocMessageType, JsonSerializer.Serialize(dispatch)), connection, replay, token);
                await replay.CommitAsync(token);
            }
            Assert.AreEqual(1, await verify.IocDetections.CountAsync(token));
            Assert.HasCount(1, notices.Items);
            Assert.HasCount(1, timeline.Items);
            IntelligenceSource? savedSource = await verify.IntelligenceSources.SingleAsync(token);
            savedSource.IocDetectionEnabled = false;
            await verify.SaveChangesAsync(token);
            await using SqlTransaction disabledTransaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            IocHostLogHandler disabled = new(new Source(selection with { Availability = IocSourceAvailability.Stale }), new Logs(log), TimeProvider.System, NullLogger<IocHostLogHandler>.Instance);
            await disabled.HandleAsync(new(Guid.CreateVersion7(), HostLogDispatch.IocMessageType, JsonSerializer.Serialize(dispatch)), connection, disabledTransaction, token);
            await disabledTransaction.CommitAsync(token);
        }, context.CancellationToken);

    private sealed class Logs(HostLogEntry log) : IHostLogReader
    {
        public Task<IReadOnlyList<HostLogEntry>> ReadAsync(Guid agentId, IReadOnlyCollection<Guid> messageIds, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<HostLogEntry>>([log]);
    }

    private sealed class Source(IocSourceSnapshot selection) : IIocSource
    {
        public Task<IocSourceSnapshot> GetActiveAsync(CancellationToken cancellationToken) => Task.FromResult(selection with
        {
            Hashes = new("iocs/hash-iocs.txt", "", "", "", "", "", []),
            Addresses = new("iocs/c2-iocs.txt", "", "", "", "", "", "192.0.2.1"u8.ToArray())
        });
    }

    private sealed class Notices : INotificationWriter
    {
        public List<NotificationRequest> Items { get; } = [];
        public Task WriteAsync(NotificationRequest request, DbConnection connection, DbTransaction transaction, CancellationToken token)
        { Items.Add(request); return Task.CompletedTask; }
        public Task WriteBatchAsync(IReadOnlyList<NotificationRequest> requests, DbConnection connection, DbTransaction transaction, CancellationToken token)
        { Items.AddRange(requests); return Task.CompletedTask; }
    }

    private sealed class Timeline : IDetectionTimelineWriter
    {
        public List<EventTimelineEntry> Items { get; } = [];
        public Task WriteAsync(SecurityAnalysisDbContext db, IReadOnlyList<EventTimelineEntry> entries, CancellationToken token)
        { Items.AddRange(entries); return Task.CompletedTask; }
    }
}
