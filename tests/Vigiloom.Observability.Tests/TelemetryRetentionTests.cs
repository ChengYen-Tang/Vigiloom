using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Observability.Tests.Fixtures;
using Vigiloom.Contracts.Operations;
using Vigiloom.Observability.Application.Telemetry.Retention;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TelemetryRetentionTests(TestContext context)
{
    [TestMethod]
    public Task CleanupPreservesRecentSpansAndSharedContexts() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            Factory factory = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("retention", new byte[32], now.AddDays(-30));
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now.AddDays(-30)), now.AddDays(-30));
            await using (ServiceObservabilityDbContext db = factory.CreateDbContext())
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source); db.Services.Add(service);
                TraceContext sharedTrace = new() { ServiceId = service.Id, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
                TraceContext oldTrace = new() { ServiceId = service.Id, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
                TraceSpan Span(TraceContext ctx, DateTimeOffset at) => new() { ServiceId = service.Id, Context = ctx,
                    StartedAt = at, EndedAt = at, ReceivedAt = now, TraceId = new byte[16], SpanId = new byte[8], SpanPayload = [] };
                db.TraceSpans.AddRange(Span(sharedTrace, now.AddDays(-8)), Span(sharedTrace, now.AddDays(-1)), Span(oldTrace, now.AddDays(-8)));
                await db.SaveChangesAsync(token);
            }
            TelemetryRetentionCleanup cleanup = new(factory);
            Assert.AreEqual((0L, 2L), await cleanup.RunAsync(token));
            Assert.AreEqual((0L, 0L), await cleanup.RunAsync(token));
            await using ServiceObservabilityDbContext check = factory.CreateDbContext();
            Assert.AreEqual(1, await check.TraceSpans.CountAsync(token));
            Assert.AreEqual(1, await check.TraceContexts.CountAsync(token));
            TelemetryHistory history = new(factory);
            Assert.HasCount(1, (await history.TracesAsync(service.Id, now.AddDays(-2), now, 1, null, token)).Items);
        }, context.CancellationToken);

    [TestMethod]
    public Task SettingsRequirePreviewAndCommitWithAudit() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            Factory factory = new(options);
            await using (ServiceObservabilityDbContext db = factory.CreateDbContext()) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
            EventAuditWriter auditWriter = new(new OutboxWriter([new NoopTemporalOutboxHandler()]));
            TelemetryRetentionSettings settings = new(factory, auditWriter, new EphemeralDataProtectionProvider(), new EmptyApplicationLogCounter());
            Guid actor = Guid.CreateVersion7();
            Contracts.Services.TelemetryRetentionSnapshot original = await settings.GetAsync(token);
            Assert.AreEqual(14, original.LogDays); Assert.AreEqual(7, original.TraceDays);
            Assert.AreEqual(30, original.MetricRawDays); Assert.AreEqual(365, original.MetricRollupDays);
            Assert.AreEqual(365, original.HealthDays);
            Contracts.Services.TelemetryRetentionInput input = new(10, 5, original.Version, null, 20, 300, 180);
            await Assert.ThrowsAsync<ArgumentException>(() => settings.UpdateAsync(input, actor, token));
            Contracts.Services.TelemetryRetentionPreview? preview = await settings.PreviewAsync(new(10, 5, original.Version, 20, 300, 180), actor, token);
            Assert.IsNotNull(preview);
            await Assert.ThrowsAsync<ArgumentException>(() => settings.UpdateAsync(input with { ConfirmationToken = preview.ConfirmationToken }, Guid.CreateVersion7(), token));
            await Assert.ThrowsAsync<ArgumentException>(() => settings.UpdateAsync(input with { ConfirmationToken = preview.ConfirmationToken, MetricRawDays = 19 }, actor, token));
            await Assert.ThrowsAsync<ArgumentException>(() => settings.UpdateAsync(input with { ConfirmationToken = preview.ConfirmationToken, HealthDays = 179 }, actor, token));
            Contracts.Services.TelemetryRetentionSnapshot? saved = await settings.UpdateAsync(input with { ConfirmationToken = preview.ConfirmationToken }, actor, token);
            Assert.IsNotNull(saved);
            Assert.AreEqual(10, saved.LogDays); Assert.AreEqual(5, saved.TraceDays);
            Assert.AreEqual(20, saved.MetricRawDays); Assert.AreEqual(300, saved.MetricRollupDays);
            Assert.AreEqual(180, saved.HealthDays);
            ServiceSource source = new("retention settings", new byte[32], DateTimeOffset.UtcNow);
            MonitoredService service = new(new ServiceCandidate(source.Id, "settings", "test", "Settings", DateTimeOffset.UtcNow), DateTimeOffset.UtcNow);
            await using (ServiceObservabilityDbContext db = factory.CreateDbContext()) { db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token); }
            Contracts.Services.ServiceDetails? details = await new ServiceDetailsReader(factory).ReadAsync(service.Id, token);
            Assert.IsNotNull(details);
            Assert.AreEqual(10, details.LogRetentionDays); Assert.AreEqual(5, details.TraceRetentionDays);
            Assert.AreEqual(180, details.HealthRetentionDays);
            Assert.IsNull(await settings.UpdateAsync(input with { ConfirmationToken = preview.ConfirmationToken }, actor, token));
            await using (SchedulingDbContext db = new(schedulingOptions))
            {
                string payload = await db.Database.SqlQueryRaw<string>("SELECT Payload AS [Value] FROM scheduling.Outbox").SingleAsync(token);
                Infrastructure.Messaging.ServiceEvent? work = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(payload);
                Assert.IsNotNull(work);
                OperationAudit? audit = JsonSerializer.Deserialize<OperationAudit>(work.Payload);
                Assert.IsNotNull(audit);
                Assert.AreEqual(actor, audit.ActorId);
                TelemetryRetentionChanged change = Assert.IsInstanceOfType<TelemetryRetentionChanged>(audit.Details);
                Assert.AreEqual(14, change.PreviousLogDays);
                Assert.AreEqual(5, change.CurrentTraceDays);
                Assert.AreEqual(20, change.CurrentMetricRawDays);
                Assert.AreEqual(180, change.CurrentHealthDays);
                await db.Database.ExecuteSqlRawAsync("DROP TABLE [scheduling].[Outbox]", token);
            }
            await Assert.ThrowsAsync<SqlException>(() => settings.UpdateAsync(new(20, 10, saved.Version, null), actor, token));
            Assert.AreEqual(saved, await settings.GetAsync(token));
        }, context.CancellationToken);

    private sealed class Factory(DbContextOptions<ServiceObservabilityDbContext> options) : IDbContextFactory<ServiceObservabilityDbContext>
    {
        public ServiceObservabilityDbContext CreateDbContext() => new(options);
    }

}
