extern alias ResourcesHost;
extern alias ObservabilityHost;
extern alias SecurityHost;
extern alias NetworkHost;

using Vigiloom.Operations.LogAdmission;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Application.Line;
using Vigiloom.Operations.Application;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ObservabilityHost::Vigiloom.Observability.Domain;
using ObservabilityHost::Vigiloom.Observability.Persistence;
using SecurityHost::Vigiloom.Security.Persistence;
using NetworkHost::Vigiloom.Network.Persistence;
using NetworkHost::Vigiloom.Network.Domain;
using Vigiloom.Testing.SqlServer;
using OldHostLog = Vigiloom.Operations.Domain.Logs.HostLog;
using OldContext = ObservabilityHost::Vigiloom.Observability.Domain.Telemetry.LogContext;
using OldRecord = ObservabilityHost::Vigiloom.Observability.Domain.Telemetry.LogRecord;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class OperationsMigrationTests(TestContext context)
{
    [TestMethod]
    public Task CopiesExistingHostAndApplicationLogsWithTheirContext() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            ServiceCollection sourceServices = new();
            sourceServices.AddModuleSqlServer<ResourcesDbContext>(source.ConnectionString, "resources");
            sourceServices.AddModuleSqlServer<CentralLogsDbContext>(source.ConnectionString, "logs", migrationHistory: "__EFMigrationsHistory_CentralLogs");
            sourceServices.AddModuleSqlServer<ServiceObservabilityDbContext>(source.ConnectionString, "service");
            sourceServices.AddModuleSqlServer<SecurityAnalysisDbContext>(source.ConnectionString, "security");
            sourceServices.AddModuleSqlServer<NetworkDbContext>(source.ConnectionString, "network");
            sourceServices.AddModuleSqlServer<OperationsDbContext>(source.ConnectionString, "operations");
            sourceServices.AddModuleSqlServer<LogAdmissionDbContext>(source.ConnectionString, "logquota");
            sourceServices.AddModuleSqlServer<SchedulingDbContext>(source.ConnectionString, "scheduling");
            using ServiceProvider sourceProvider = sourceServices.BuildServiceProvider();
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>(), token);
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>(), token);
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>(), token);
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>(), token);
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<NetworkDbContext>>(), token);
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>(), token);
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>(), token);
            await MigrateAsync(sourceProvider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>(), token);
            ServiceCollection targetServices = new();
            targetServices.AddModuleSqlServer<OperationsDbContext>(target.ConnectionString, "operations");
            targetServices.AddModuleSqlServer<LogAdmissionDbContext>(target.ConnectionString, "logquota");
            targetServices.AddModuleSqlServer<CentralLogsDbContext>(target.ConnectionString, "logs", migrationHistory: "__EFMigrationsHistory_CentralLogs");
            targetServices.AddModuleSqlServer<SchedulingDbContext>(target.ConnectionString, "scheduling");
            using ServiceProvider targetProvider = targetServices.BuildServiceProvider();
            await MigrateAsync(targetProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>(), token);
            await MigrateAsync(targetProvider.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>(), token);
            await MigrateAsync(targetProvider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>(), token);
            await MigrateAsync(targetProvider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>(), token);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            LogQuotaAdministration sourceQuota = new(sourceProvider.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>());
            Assert.IsNotNull(await sourceQuota.UpdateAsync(new LogQuotaValues(7, 14, 120, 240), "", Guid.CreateVersion7(),
                (_, _, _, _) => Task.CompletedTask, token));
            Notification notification = new() { MessageId = Guid.CreateVersion7(), Source = "test", Title = "Alert", Detail = "details", OccurredAt = now };
            EphemeralDataProtectionProvider protection = new();
            LineGroup group = new() { ExternalId = "group", Approved = true, LastSeenAt = now };
            LineDelivery delivery = new() { Recipient = group.ExternalId, Text = "Alert", GroupId = group.Id, CreatedAt = now };
            await using (OperationsDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
            {
                db.Set<Notification>().Add(notification); db.Set<LineDelivery>().Add(delivery); db.Set<LineGroup>().Add(group);
                db.Set<LineSettings>().Add(new LineSettings { Enabled = true,
                    ProtectedAccessToken = protection.CreateProtector("Vigiloom.Line.Channel.v1").Protect("token") });
                await db.SaveChangesAsync(token);
                // The monolith being migrated predates the aggregation columns.
                await db.Database.ExecuteSqlRawAsync("""
                    DECLARE @name sysname = (SELECT d.name FROM sys.default_constraints d
                        JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
                        WHERE d.parent_object_id = OBJECT_ID('operations.LineSettings') AND c.name = 'AggregationSeconds');
                    IF @name IS NOT NULL
                    BEGIN
                        DECLARE @sql nvarchar(max) = N'ALTER TABLE operations.LineSettings DROP CONSTRAINT ' + QUOTENAME(@name);
                        EXEC sp_executesql @sql;
                    END;
                    ALTER TABLE operations.LineSettings DROP COLUMN AggregationSeconds, AggregationStartedAt;
                    """, token);
            }
            await using (SchedulingDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token))
            {
                Guid unrelated = Guid.CreateVersion7();
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts) VALUES ({delivery.Id}, 'line.push.v1', '{{}}', {now}, {now}, 0, 0), ({unrelated}, 'other.work', '{{}}', {now}, {now}, 0, 0)", token);
            }
            Device device = new("Server", "server.example", true, now);
            await using (ResourcesDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
            { db.Devices.Add(device); await db.SaveChangesAsync(token); }
            await using (NetworkDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<NetworkDbContext>>().CreateDbContextAsync(token))
            {
                db.PingTargets.Add(new PingTargetState { DeviceId = device.Id, Target = "server.example", DeviceVersion = new byte[8], Enabled = true, DueAt = now, Generation = 42 });
                await db.SaveChangesAsync(token);
            }
            Guid agentId = Guid.CreateVersion7();
            Guid legacyActor = Guid.CreateVersion7();
            Guid oldPackage = Guid.CreateVersion7();
            Guid sigmaWork = Guid.CreateVersion7(); Guid iocWork = Guid.CreateVersion7(); Guid finishedWork = Guid.CreateVersion7();
            Guid eventMessage = Guid.CreateVersion7();
            string workPayload = JsonSerializer.Serialize(new HostLogDispatch(agentId, device.Id, 0, [eventMessage]));
            await using (SchedulingDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token))
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts) VALUES ({sigmaWork}, {HostLogDispatch.MessageType}, {workPayload}, {now}, {now}, 0, 0), ({iocWork}, {HostLogDispatch.IocMessageType}, {workPayload}, {now}, {now}, 1, 1), ({finishedWork}, {HostLogDispatch.MessageType}, {workPayload}, {now}, {now}, 2, 1)", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE scheduling.Outbox SET LeaseId = {Guid.CreateVersion7()}, LeaseUntil = {now.AddMinutes(1)} WHERE MessageId = {iocWork}", token);
            }
            Guid scopeId = Guid.CreateVersion7();
            Guid revision = Guid.CreateVersion7(); Guid securitySource = Guid.CreateVersion7(); Guid eventId = Guid.CreateVersion7();
            Guid ruleTest = Guid.CreateVersion7(); Guid activation = Guid.CreateVersion7(); Guid finding = Guid.CreateVersion7();
            await using (SecurityAnalysisDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.InventoryChanges (AgentId, DeviceId, Source, Generation, ObservedAt, RecordedAt, Kind, [Key], AfterJson) VALUES ({agentId}, {device.Id}, 1, 1, {now}, {now}, 1, 'package', '{{}}')", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.IntegrityChanges (AgentId, DeviceId, ScopeId, ScopeRevision, Generation, ObservedAt, RecordedAt, Kind, [Key], AfterJson, CoverageGap) VALUES ({agentId}, {device.Id}, {scopeId}, 1, 1, {now}, {now}, 1, 'file', '{{}}', 1)", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.BaselineObservations (AgentId,DeviceId,DeviceGeneration,BatchId,SourceId,RevisionId,ActivationVersion,CheckId,ObservedAt,ReceivedAt,OperatingSystem,Outcome) VALUES ({agentId},{device.Id},0,{eventId},{securitySource},{revision},'v1','check',{now},{now},'linux',2)", token);
                // These source records normally reference intelligence data; the timeline only reads their event fields.
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE security.IocDetections NOCHECK CONSTRAINT ALL; ALTER TABLE security.SigmaRuleTests NOCHECK CONSTRAINT ALL; ALTER TABLE security.VulnerabilityFindings NOCHECK CONSTRAINT ALL; ALTER TABLE security.VulnerabilityEvaluations NOCHECK CONSTRAINT ALL;", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.IocDetections (AgentId,DeviceId,MessageId,SourceId,RevisionId,Kind,Value,Field,SourceLine,ReceivedAt,EvaluatedAt) VALUES ({agentId},{device.Id},{eventId},{securitySource},{revision},'domain','example.org','url',1,{now},{now})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.SigmaRuleTests (Id,SourceId,RevisionId,Path,Digest,ActivationVersion,MatcherVersion,SamplesJson,Passed,ActorId,TestedAt) VALUES ({ruleTest},{securitySource},{revision},'rules/test','digest','v1','v1','[]',1,{agentId},{now})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.SigmaRuleActivations (Id,SourceId,Path,TestId,Enabled,UpdatedBy,UpdatedAt) VALUES ({activation},{securitySource},'rules/test',{ruleTest},1,{agentId},{now})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.SigmaDetectionResults (AgentId,DeviceId,DeviceGeneration,MessageId,ActivationId,TestId,ActivationVersion,Result,ReceivedAt,EvaluatedAt) VALUES ({agentId},{device.Id},0,{eventId},{activation},{ruleTest},0x0000000000000001,1,{now},{now})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.VulnerabilityFindings (Id,DeviceId,SourceId,IdentityHash,PackageKey,AdvisoryId,CurrentState,FirstEvaluatedAt,LastEvaluatedAt,LastRevisionId,LastRunId) VALUES ({finding},{device.Id},{securitySource},0x0000000000000000000000000000000000000000000000000000000000000000,'package','CVE-2026-1',1,{now},{now},{revision},{eventId})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO security.VulnerabilityEvaluations (RunId,FindingId,SourceId,RevisionId,AgentId,DeviceGeneration,HostSnapshotId,EvaluatedAt,MatcherVersion,Ecosystem,Architecture,State,Origin,Reason) VALUES ({eventId},{finding},{securitySource},{revision},{agentId},0,{scopeId},{now},'windows-v1','windows','x64',1,1,1)", token);
            }
            AgentLogRecord record = new(eventMessage, now, "host event", null, null, null, null, null);
            AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, Guid.CreateVersion7(),
                AgentLogSourceKind.TextFile, "system", 1, [record]);
            // The source fixture models the historical Agent tables used by migration.
            await using (CentralLogsDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token))
            {
                db.HostLogs.Add(new OldHostLog(agentId, batch, 0, now));
                await db.SaveChangesAsync(token);
                await db.Database.ExecuteSqlRawAsync("""
                    EXEC('CREATE SCHEMA agent');
                    ALTER SCHEMA agent TRANSFER logs.HostLogs;
                    CREATE TABLE agent.Agents (Id uniqueidentifier NOT NULL PRIMARY KEY, DeviceId uniqueidentifier NOT NULL);
                    CREATE TABLE agent.AgentAudits (RowId bigint IDENTITY NOT NULL PRIMARY KEY, DeviceId uniqueidentifier NOT NULL,
                        AgentId uniqueidentifier NULL, ActorId uniqueidentifier NULL, Action nvarchar(128) NOT NULL,
                        OccurredAt datetimeoffset NOT NULL, PreviousPackageId uniqueidentifier NULL, PackageId uniqueidentifier NULL);
                    CREATE TABLE agent.YaraScans (RowId bigint IDENTITY NOT NULL PRIMARY KEY, Id uniqueidentifier NOT NULL,
                        DeviceId uniqueidentifier NOT NULL, CompletedAt datetimeoffset NULL, FilePath nvarchar(1024) NOT NULL, Outcome int NULL);
                    """, token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO agent.Agents (Id, DeviceId) VALUES ({agentId}, {device.Id})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO agent.AgentAudits (DeviceId,AgentId,ActorId,Action,OccurredAt,PreviousPackageId) VALUES ({device.Id},{agentId},{null},'AgentEnrolled',{now.AddSeconds(-2)},{null}), ({device.Id},{agentId},{legacyActor},'VersionAssignmentCancelled',{now.AddSeconds(-1)},{oldPackage})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO agent.YaraScans (Id,DeviceId,CompletedAt,FilePath,Outcome) VALUES ({Guid.CreateVersion7()},{device.Id},{now},'C:/sample',1)", token);
            }
            ServiceSource telemetrySource = new("source", new byte[32], now);
            MonitoredService application = new(new ServiceCandidate(telemetrySource.Id, "orders", "production", "Orders", now), now);
            OldContext logContext = new() { ServiceId = application.Id, ResourcePayload = [1], ScopePayload = [2], ResourceSchemaUrl = "resource", ScopeSchemaUrl = "scope" };
            ObservabilityHost::Vigiloom.Observability.Domain.Health.HealthTarget healthTarget = new(application.Id, null, "https://example.com/health", 30, 5, 1, 1, now);
            await using (ServiceObservabilityDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>().CreateDbContextAsync(token))
            {
                db.Sources.Add(telemetrySource); db.Services.Add(application);
                db.LogRecords.Add(new OldRecord { ServiceId = application.Id, Context = logContext, OccurredAt = now, ReceivedAt = now, RecordPayload = [3] });
                ObservabilityHost::Vigiloom.Observability.Domain.Telemetry.TraceContext traceContext = new()
                    { ServiceId = application.Id, ResourcePayload = [1], ScopePayload = [2], ResourceSchemaUrl = "resource", ScopeSchemaUrl = "scope" };
                db.TraceSpans.Add(new ObservabilityHost::Vigiloom.Observability.Domain.Telemetry.TraceSpan
                    { ServiceId = application.Id, Context = traceContext, StartedAt = now, EndedAt = now, ReceivedAt = now,
                        TraceId = Enumerable.Repeat((byte)1, 16).ToArray(), SpanId = Enumerable.Repeat((byte)2, 8).ToArray(), SpanPayload = [1] });
                db.HealthTargets.Add(healthTarget);
                db.HealthSchedules.Add(new ObservabilityHost::Vigiloom.Observability.Domain.Health.HealthSchedule(healthTarget.Id, true, now));
                await db.SaveChangesAsync(token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO service.HealthObservations (TargetId, LeaseGeneration, NetworkGeneration, SourceVersion, ServiceVersion, TargetVersion, NetworkVersion, Kind, ObservedAt, ReceivedAt) VALUES ({healthTarget.Id}, 1, 1, 0x0000000000000001, 0x0000000000000001, 0x0000000000000001, 0x0000000000000001, 2, {now}, {now})", token);
            }
            Guid auditActor = Guid.CreateVersion7(); Guid auditGroup = Guid.CreateVersion7();
            PingAlert pingAlert = new() { DeviceId = device.Id, Target = "server.example", OpenedAt = now.AddMinutes(-1), RecoveredAt = now };
            PingAlertEvent pingEvent = new() { AlertId = pingAlert.Id, Generation = 42, OccurredAt = now, IsRecovery = true, DeviceName = "Server", GroupsJson = "[]" };
            ServiceHealthAlert serviceAlert = new() { TargetId = healthTarget.Id, ServiceId = application.Id, State = 2, OpenedAt = now.AddMinutes(-2) };
            await using (OperationsDbContext db = await sourceProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
            {
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                db.Set<PingAlert>().Add(pingAlert); db.Set<PingAlertEvent>().Add(pingEvent); db.Set<ServiceHealthAlert>().Add(serviceAlert);
                await db.SaveChangesAsync(token);
                await new OperationAuditWriter().AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
                    new OperationAudit(auditActor, auditGroup, now, new GroupChanged(GroupAction.DevicesChanged, 2, 1)), token);
                await transaction.CommitAsync(token);
            }
            await using (OperationsDbContext db = await targetProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
            {
                db.Set<TimelineRecord>().Add(new TimelineRecord { MessageId = Guid.CreateVersion7(), Source = "yara", Time = now,
                    ResourceId = device.Id, ResourceKind = "device", Summary = "existing", Evidence = "existing", Link = "/" });
                await db.SaveChangesAsync(token);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperationsDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token));
            await using (CentralLogsDbContext db = await targetProvider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token))
            {
                Assert.AreEqual(0, await db.HostLogs.CountAsync(token));
                Assert.AreEqual(0, await db.LogRecords.CountAsync(token));
            }
            await using (OperationsDbContext db = await targetProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
            {
                Assert.AreEqual(0, await db.Set<Notification>().CountAsync(token));
                Assert.AreEqual(0, await db.Set<PingAlert>().CountAsync(token));
                Assert.AreEqual(0, await db.Set<PingAlertEvent>().CountAsync(token));
                Assert.AreEqual(0, await db.Set<ServiceHealthAlert>().CountAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.AuditEvents").SingleAsync(token));
                Assert.AreEqual(0, await db.Set<PingTransitionCursor>().CountAsync(token));
                Assert.AreEqual(0, await db.Set<HealthTransitionCursor>().CountAsync(token));
                await db.Set<TimelineRecord>().ExecuteDeleteAsync(token);
            }
            await using (SchedulingDbContext db = await targetProvider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token))
                Assert.AreEqual(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            await OperationsDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token);
            await using CentralLogsDbContext logs = await targetProvider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token);
            Assert.IsTrue(await logs.HostLogs.AnyAsync(x => x.AgentId == agentId && x.MessageId == record.MessageId && x.Content == "host event", token));
            Assert.IsTrue(await logs.HostLogSecurityReferences.AnyAsync(x => x.DeliveryId == sigmaWork && x.AgentId == agentId && x.MessageId == eventMessage, token));
            Assert.IsTrue(await logs.HostLogSecurityReferences.AnyAsync(x => x.DeliveryId == iocWork && x.AgentId == agentId && x.MessageId == eventMessage, token));
            Assert.IsFalse(await logs.HostLogSecurityReferences.AnyAsync(x => x.DeliveryId == finishedWork, token));
            Domain.Logs.LogRecord copied = await logs.LogRecords.Include(x => x.Context).SingleAsync(token);
            Assert.AreEqual(application.Id, copied.ServiceId);
            CollectionAssert.AreEqual(new byte[] { 3 }, copied.RecordPayload);
            CollectionAssert.AreEqual(new byte[] { 1 }, copied.Context.ResourcePayload);
            LogQuotaAdministration targetQuota = new(targetProvider.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>());
            Assert.AreEqual(120, (await targetQuota.GetAsync(token)).Values.GlobalRate);
            await using (OperationsDbContext db = await targetProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
            {
                Assert.IsTrue(await db.Set<Notification>().AnyAsync(x => x.Id == notification.Id && x.Title == "Alert", token));
                Assert.IsTrue(await db.Set<LineDelivery>().AnyAsync(x => x.Id == delivery.Id && x.CompletedAt == null, token));
                Assert.AreEqual(10, (await db.Set<LineSettings>().SingleAsync(token)).AggregationSeconds);
                PingAlert copiedPing = await db.Set<PingAlert>().SingleAsync(token);
                Assert.AreEqual(pingAlert.Id, copiedPing.Id);
                Assert.AreEqual(pingAlert.RecoveredAt, copiedPing.RecoveredAt);
                PingAlertEvent copiedPingEvent = await db.Set<PingAlertEvent>().SingleAsync(token);
                Assert.AreEqual(pingAlert.Id, copiedPingEvent.AlertId);
                Assert.AreEqual(pingEvent.MessageId, copiedPingEvent.MessageId);
                ServiceHealthAlert copiedServiceAlert = await db.Set<ServiceHealthAlert>().SingleAsync(token);
                Assert.AreEqual(serviceAlert.Id, copiedServiceAlert.Id);
                Assert.AreEqual(application.Id, copiedServiceAlert.ServiceId);
                Assert.AreEqual(42L, (await db.Set<PingTransitionCursor>().SingleAsync(token)).Generation);
                Assert.AreEqual(0L, (await db.Set<HealthTransitionCursor>().SingleAsync(token)).Generation);
                List<TimelineRecord> timeline = await db.Set<TimelineRecord>().ToListAsync(token);
                Assert.HasCount(11, timeline);
                Assert.IsTrue(timeline.Any(x => x.Source == "host-log" && x.ResourceId == device.Id && x.LocalLogRowId != null && x.Evidence.Contains("host event")));
                Assert.IsTrue(timeline.Any(x => x.Source == "service-log" && x.ResourceId == application.Id && x.LocalLogRowId == copied.RowId));
                Assert.IsTrue(timeline.Any(x => x.Source == "yara" && x.ResourceId == device.Id && x.Summary == "YARA 掃描：C:/sample" && x.Evidence.EndsWith("結果 1")));
                Assert.IsTrue(timeline.Any(x => x.Source == "service-trace" && x.ResourceId == application.Id && x.Evidence.Contains("01010101") && x.Evidence.Contains("02020202")));
                Assert.IsTrue(timeline.Any(x => x.Source == "service-health" && x.ResourceId == application.Id && x.Summary == "服務健康檢查：Degraded" && x.Evidence.Contains(healthTarget.Id.ToString("D"))));
                Assert.IsTrue(timeline.Any(x => x.Source == "inventory" && x.ResourceId == device.Id && x.Summary == "資產盤點變更：package"));
                Assert.IsTrue(timeline.Any(x => x.Source == "integrity" && x.ResourceId == device.Id && x.Summary == "完整性變更：file" && x.Evidence.Contains("採集有缺口")));
                Assert.IsTrue(timeline.Any(x => x.Source == "baseline" && x.Summary == "安全基準檢查：check" && x.Evidence.EndsWith("結果 Fail")));
                Assert.IsTrue(timeline.Any(x => x.Source == "ioc" && x.Summary == "IOC 比對線索：domain example.org"));
                Assert.IsTrue(timeline.Any(x => x.Source == "sigma" && x.Summary == "行為規則命中：rules/test" && x.RuleLink == $"/events/rules/{ruleTest:D}"));
                Assert.IsTrue(timeline.Any(x => x.Source == "vulnerability" && x.Summary == "漏洞評估：CVE-2026-1"));
            }
            OperationAuditPage audits = await new OperationAuditQueryService(targetProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>())
                .QueryGroupsAsync(new OperationAuditQuery(now.AddMinutes(-1), now.AddMinutes(1)), token);
            OperationAuditEntry? copiedAudit = audits.Items.Single();
            Assert.AreEqual(auditActor, copiedAudit.ActorId);
            Assert.AreEqual(auditGroup, copiedAudit.ResourceId);
            Assert.AreEqual(2, copiedAudit.Group!.Added);
            OperationAuditPage? agentHistory = await new OperationAuditQueryService(targetProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>())
                .QueryAgentRegistrationAsync(new OperationAuditQuery(now.AddMinutes(-1), now.AddMinutes(1)), token);
            Assert.HasCount(2, agentHistory.Items);
            OperationAuditEntry? assignmentAudit = agentHistory.Items[0];
            Assert.AreEqual(legacyActor, assignmentAudit.ActorId);
            Assert.AreEqual(oldPackage, assignmentAudit.AgentAssignment!.PreviousPackageId);
            Assert.IsNull(assignmentAudit.AgentAssignment.PackageId);
            Assert.AreEqual(AgentRegistrationAction.AgentEnrolled, agentHistory.Items[1].AgentRegistration!.Action);
            Assert.IsTrue(agentHistory.Items[1].AgentRegistration!.AgentActor);
            await using (SchedulingDbContext db = await targetProvider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token))
            {
                Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE MessageId = {delivery.Id} AND MessageType = 'line.push.v1'").SingleAsync(token));
                Assert.AreEqual(3, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
                string migrated = await db.Database.SqlQuery<string>($"SELECT Payload AS [Value] FROM scheduling.Outbox WHERE MessageId = {sigmaWork}").SingleAsync(token);
                TemporalWorkRequest? request = JsonSerializer.Deserialize<TemporalWorkRequest>(migrated);
                Assert.AreEqual("vigiloom.security.logs", request!.TaskQueue);
                Assert.AreEqual(HostLogDispatch.MessageType, request.Work.Kind);
                Assert.AreEqual(workPayload, request.Work.Payload);
                Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE MessageId = {iocWork} AND MessageType = {TemporalOutboxHandler.Type} AND State = 0 AND LeaseId IS NULL").SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE MessageId = {finishedWork}").SingleAsync(token));
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE scheduling.Outbox SET AvailableAt = DATEADD(day, 1, {now}) WHERE MessageType = {TemporalOutboxHandler.Type}", token);
            }
            FakePush push = new();
            using HttpClient http = new(push);
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Operations"] = target.ConnectionString,
                    ["Temporal:Address"] = "127.0.0.1:1"
                }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                    services.RemoveAll<IDataProtectionProvider>();
                    services.AddSingleton<IDataProtectionProvider>(protection);
                    services.RemoveAll<LinePushClient>();
                    services.AddSingleton(new LinePushClient(http));
                });
            });
            using (HttpClient client = host.CreateClient())
            {
                string from = Uri.EscapeDataString(now.AddMinutes(-1).ToString("O"));
                string until = Uri.EscapeDataString(now.AddMinutes(1).ToString("O"));
                HostLogPage? history = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{device.Id:D}?from={from}&until={until}", token);
                Assert.HasCount(1, history!.Items);
                Assert.AreEqual(record.MessageId, history.Items[0].MessageId);
                Assert.AreEqual("host event", history.Items[0].Content);
            }
            await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(token);
            Assert.AreEqual(1, push.Count);
            await using (OperationsDbContext db = await targetProvider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
                Assert.IsNotNull((await db.Set<LineDelivery>().SingleAsync(x => x.Id == delivery.Id, token)).CompletedAt);
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperationsDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token));
        }, outerToken), context.CancellationToken);

    private static async Task MigrateAsync<T>(IDbContextFactory<T> factory, CancellationToken token) where T : DbContext
    {
        await using T db = await factory.CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);
    }

    private sealed class FakePush : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
