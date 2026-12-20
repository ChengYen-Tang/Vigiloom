using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Application.Intelligence.Sigma;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Resources;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Domain.Integrity;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Domain.Vulnerabilities;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Microsoft.Data.SqlClient;
using Vigiloom.Security.Domain;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Persistence;
using Vigiloom.Security;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SecurityWorkTests(TestContext context)
{
    [TestMethod]
    public Task DeviceDeletionPreservesAuditsAndRejectsLateSecurityWork() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString).Options;
            RegisteredAgentIdentity target = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            RegisteredAgentIdentity sibling = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid actor = Guid.CreateVersion7();
            YaraScans scans = new(new Factory(options), TimeProvider.System);
            YaraScanRequest request = new("/tmp/test", "rule test { condition: true }", 1024, 30);
            YaraScanJob? targetScan = await scans.CreateAsync(target, request, actor, token);
            YaraScanJob? siblingScan = await scans.CreateAsync(sibling, request, actor, token);
            Assert.IsNotNull(targetScan);
            Assert.IsNotNull(siblingScan);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using SecurityAnalysisDbContext db = new(options);
            IntelligenceSource source = new() { Key = "deletion-test" };
            IntelligenceRevision revision = new()
            {
                SourceId = source.Id, UpstreamVersion = "1", RetrievedAt = now, Digest = new byte[32],
                Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", RecordCount = 1
            };
            db.AddRange(source, revision);
            SeedDeviceEvidence(db, target, revision, actor, now);
            Guid siblingRun = SeedDeviceEvidence(db, sibling, revision, actor, now);
            InventorySetting setting = new() { DeviceId = target.DeviceId, UpdatedBy = actor, UpdatedAt = now };
            db.InventorySettings.AddRange(setting, new InventorySetting { UpdatedBy = actor, UpdatedAt = now });
            await db.SaveChangesAsync(token);
            db.InventorySettingAudits.Add(new InventorySettingAudit
            {
                SettingId = setting.Id, DeviceId = target.DeviceId, ActorId = actor, OccurredAt = now,
                EffectiveRevision = "test", ChangeVersion = setting.Version
            });
            await db.SaveChangesAsync(token);
            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            HostHandler host = new([]);
            using HttpClient http = new(host) { BaseAddress = new Uri("http://host/") };
            SecurityWorkHandler consumer = new(config, new TestClients(http));
            Task DeliverAsync<T>(T message) => consumer.ExecuteAsync(new ServiceWork(typeof(T).Name,
                JsonSerializer.Serialize(message), Guid.CreateVersion7().ToString()), token);

            DeviceDeleted deleted = new(target.DeviceId, [target.AgentId]);
            await DeliverAsync(deleted);
            await DeliverAsync(deleted);
            await DeliverAsync(new HostSecurityBatchReady(target.AgentId, targetScan.Id, target.DeviceId, 1, "yara"));
            await DeliverAsync(new YaraScanStarted(targetScan.Id, target.AgentId, target.DeviceId, now));
            await DeliverAsync(new YaraScanStarted(siblingScan.Id, sibling.AgentId, sibling.DeviceId, now));

            Assert.AreEqual(0, host.Gets);
            Assert.IsNull(await scans.CreateAsync(target, request, actor, token));
            Assert.IsNull(await scans.GetAsync(target.DeviceId, targetScan.Id, token));
            Assert.AreEqual(now, (await scans.GetAsync(sibling.DeviceId, siblingScan.Id, token))?.StartedAt);
            Assert.IsFalse(await db.InventorySettings.AnyAsync(x => x.DeviceId == target.DeviceId, token));
            Assert.IsTrue(await db.InventorySettings.AnyAsync(x => x.DeviceId == null, token));
            Assert.AreEqual(actor, await db.InventorySettingAudits.Where(x => x.SettingId == setting.Id)
                .Select(x => x.ActorId).SingleAsync(token));
            Assert.AreEqual(sibling.AgentId, await db.InventoryChunks.Select(x => x.AgentId).SingleAsync(token));
            Assert.AreEqual(sibling.DeviceId, await db.InventorySnapshots.Select(x => x.DeviceId).SingleAsync(token));
            Assert.AreEqual(sibling.AgentId, await db.IntegrityChunks.Select(x => x.AgentId).SingleAsync(token));
            Assert.AreEqual(sibling.DeviceId, await db.IntegrityScans.Select(x => x.DeviceId).SingleAsync(token));
            Assert.AreEqual(sibling.DeviceId, await db.IntegrityScopes.Select(x => x.DeviceId).SingleAsync(token));
            Assert.AreEqual(actor, await db.IntegrityScopeAudits.Where(x => x.DeviceId == target.DeviceId)
                .Select(x => x.ActorId).SingleAsync(token));
            Assert.AreEqual(siblingRun, await db.VulnerabilityEvaluations.Select(x => x.RunId).SingleAsync(token));
            Assert.AreEqual(sibling.DeviceId, await db.VulnerabilityFindings.Select(x => x.DeviceId).SingleAsync(token));
            Assert.AreEqual(siblingRun, await db.VulnerabilityUnknownPackages.Select(x => x.RunId).SingleAsync(token));
            Assert.AreEqual(siblingRun, await db.VulnerabilityInventoryEvidence.Select(x => x.RunId).SingleAsync(token));
            Assert.AreEqual(siblingRun, await db.VulnerabilityRuns.Select(x => x.RunId).SingleAsync(token));
            Assert.IsTrue(await db.IntelligenceRevisions.AnyAsync(x => x.Id == revision.Id, token));
        }, context.CancellationToken);

    private static Guid SeedDeviceEvidence(SecurityAnalysisDbContext db, RegisteredAgentIdentity identity,
        IntelligenceRevision revision, Guid actor, DateTimeOffset now)
    {
        InventoryOwner owner = new(identity.AgentId, identity.DeviceId, identity.DeviceGeneration);
        InventoryChunk chunk = new(InventoryChunkCodec.SchemaVersion, Guid.CreateVersion7(), now,
            Guid.CreateVersion7(), 1, InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 1, 0, 2, new byte[32], []);
        db.InventorySources.Add(new InventorySourceState(owner, chunk.Source));
        db.InventorySnapshots.Add(new InventorySnapshot(owner, chunk, now));
        db.InventoryChunks.Add(new InventoryChunkData(owner.AgentId, chunk, InventoryChunkCodec.Serialize(chunk)));

        IntegrityScopeSetting scope = new() { DeviceId = owner.DeviceId, UpdatedBy = actor, UpdatedAt = now, Revision = 1, DefinitionJson = "{}" };
        db.IntegrityScopes.Add(scope);
        db.IntegrityScopeAudits.Add(new() { ScopeId = scope.Id, DeviceId = owner.DeviceId, ActorId = actor,
            Revision = 1, Action = IntegrityScopeAction.Created, OccurredAt = now });
        db.IntegrityScopeStates.Add(new() { AgentId = owner.AgentId, DeviceId = owner.DeviceId, DeviceGeneration = owner.DeviceGeneration,
            ScopeId = scope.Id, ActiveGeneration = 1 });
        db.IntegrityScans.Add(new() { AgentId = owner.AgentId, DeviceId = owner.DeviceId, DeviceGeneration = owner.DeviceGeneration,
            ScopeId = scope.Id, ScopeRevision = 1, SnapshotId = Guid.CreateVersion7(), Generation = 1, EnqueuedAt = now,
            ObservedAt = now, StartedAt = now, Outcome = IntegrityScanOutcome.Complete, ChunkCount = 1,
            TotalBytes = 2, Digest = new byte[32], Status = IntegrityScanStatus.Staging });
        db.IntegrityChunks.Add(new() { AgentId = owner.AgentId, ScopeId = scope.Id, Generation = 1, Payload = [1, 2] });

        Guid runId = Guid.CreateVersion7();
        db.VulnerabilityRuns.Add(new() { RunId = runId, DeviceId = owner.DeviceId, SourceId = revision.SourceId,
            Digest = new byte[32], CompletedAt = now });
        db.VulnerabilityInventoryEvidence.Add(new() { RunId = runId, Source = InventorySource.WindowsQuickFix });
        db.VulnerabilityUnknownPackages.Add(new() { RunId = runId, PackageKey = "package", Reason = 1 });
        VulnerabilityFinding finding = new() { DeviceId = owner.DeviceId, SourceId = revision.SourceId,
            IdentityHash = new byte[32], PackageKey = "package", AdvisoryId = "advisory", FirstEvaluatedAt = now,
            LastEvaluatedAt = now, LastRevisionId = revision.Id, LastRunId = runId };
        db.VulnerabilityFindings.Add(finding);
        db.VulnerabilityEvaluations.Add(new() { RunId = runId, FindingId = finding.Id, SourceId = revision.SourceId, RevisionId = revision.Id,
            AgentId = owner.AgentId, HostSnapshotId = Guid.CreateVersion7(), EvaluatedAt = now,
            MatcherVersion = "windows-test", Ecosystem = "Windows", Architecture = "x64" });
        return runId;
    }

    [TestMethod]
    public Task RealDetectionHandlersConsumeHostWorkWithoutActiveRules() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            ServiceCollection services = new();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IDbContextFactory<SecurityAnalysisDbContext>>(new Factory(options));
            services.AddSingleton<IHostLogReader, EmptyLogReader>();
            services.AddScoped<ISigmaCatalog, SigmaCatalog>();
            services.AddHostDetection();
            using ServiceProvider provider = services.BuildServiceProvider();
            using IServiceScope scope = provider.CreateScope();
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            using HttpClient http = new(new HostHandler([])) { BaseAddress = new Uri("http://host/") };
            SecurityWorkHandler consumer = new(config, new TestClients(http), scope.ServiceProvider.GetServices<IOutboxHandler>());
            HostLogDispatch dispatch = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1, [Guid.CreateVersion7()]);
            ServiceWork work = new(HostLogDispatch.CombinedMessageType, JsonSerializer.Serialize(dispatch), Guid.CreateVersion7().ToString());
            await consumer.ExecuteAsync(work, token);
            await consumer.ExecuteAsync(work, token);
        }, context.CancellationToken);

    [TestMethod]
    public void SecurityDetectionHandlersCanBeResolved()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IDbContextFactory<SecurityAnalysisDbContext>>(new Factory(new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer("Server=localhost;Database=unused").Options));
        services.AddSingleton<IHostLogReader, EmptyLogReader>();
        services.AddScoped<ISigmaCatalog, SigmaCatalog>();
        services.AddHostDetection();
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IOutboxHandler[] handlers = scope.ServiceProvider.GetServices<IOutboxHandler>().ToArray();
        Assert.Contains(x => x.MessageType == HostLogDispatch.MessageType, handlers);
        Assert.Contains(x => x.MessageType == HostLogDispatch.IocMessageType, handlers);
    }

    private sealed class EmptyLogReader : IHostLogReader
    {
        public Task<IReadOnlyList<HostLogEntry>> ReadAsync(Guid agentId, IReadOnlyCollection<Guid> messageIds, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<HostLogEntry>>([]);
    }

    [TestMethod]
    public Task HostLogDeliveryRunsBothAnalysersOnce() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            using HttpClient http = new(new HostHandler([])) { BaseAddress = new Uri("http://host/") };
            RecordingHandler sigma = new(HostLogDispatch.MessageType);
            RecordingHandler ioc = new(HostLogDispatch.IocMessageType);
            SecurityWorkHandler consumer = new(config, new TestClients(http), [sigma, ioc]);
            HostLogDispatch dispatch = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1, [Guid.CreateVersion7()]);
            ServiceWork work = new(HostLogDispatch.CombinedMessageType, JsonSerializer.Serialize(dispatch), Guid.CreateVersion7().ToString());
            await consumer.ExecuteAsync(work, token);
            await consumer.ExecuteAsync(work, token);
            Assert.AreEqual(1, sigma.Calls);
            Assert.AreEqual(1, ioc.Calls);
            ServiceWork legacyIoc = new(HostLogDispatch.IocMessageType, work.Payload, Guid.CreateVersion7().ToString());
            await consumer.ExecuteAsync(legacyIoc, token);
            Assert.AreEqual(1, sigma.Calls);
            Assert.AreEqual(2, ioc.Calls);
        }, context.CancellationToken);

    private sealed class RecordingHandler(string type) : IOutboxHandler
    {
        public string MessageType => type;
        public int Calls { get; private set; }
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public Task FailedNotificationRollsBackScanChange() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            YaraScans scans = new(new Factory(options), TimeProvider.System, new FailingNotifier());
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => scans.CreateAsync(identity,
                new("/tmp/file", "rule test { condition: true }", 1024, 30), Guid.CreateVersion7(), token));
            await using SecurityAnalysisDbContext db = new(options);
            Assert.AreEqual(0, await db.YaraScans.CountAsync(token));
        }, context.CancellationToken);

    private sealed class FailingNotifier : IYaraScanNotifier
    {
        public Task NotifyAsync(SecurityAnalysisDbContext db, Guid agentId, CancellationToken token) => throw new InvalidOperationException("test failure");
    }

    [TestMethod]
    public Task ScanChangesAndNotificationAreCommittedTogether() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            YaraScanNotifier notifier = new(new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([new EventHandler()])));
            YaraTimelineWriter timeline = new(new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([new EventHandler()])));
            YaraScans scans = new(new Factory(options), TimeProvider.System, notifier, timeline);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            YaraScanJob? created = await scans.CreateAsync(identity, new("/tmp/file", "rule test { condition: true }", 1024, 30), Guid.CreateVersion7(), token);
            Assert.IsNotNull(created);
            Assert.IsTrue(await scans.CancelAsync(identity.DeviceId, created.Id, token));
            Assert.IsFalse(await scans.CancelAsync(identity.DeviceId, created.Id, token));
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox WHERE MessageType = 'rabbitmq.service-event' AND Payload LIKE '%YaraScanChanged%'";
            Assert.AreEqual(2, (int)(await command.ExecuteScalarAsync(token))!);
            command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox WHERE MessageType = 'rabbitmq.service-event' AND Payload LIKE '%event-timeline.append.v1%'";
            Assert.AreEqual(1, (int)(await command.ExecuteScalarAsync(token))!);
        }, context.CancellationToken);

    private sealed class EventHandler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoopHandler : IOutboxHandler
    {
        public string MessageType => TemporalOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [TestMethod]
    public Task SecurityOwnedYaraWorkIsScopedToAgentAndCanBeCancelled() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            YaraScans? scans = new(new Factory(options), TimeProvider.System);
            RegisteredAgentIdentity? identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            RegisteredAgentIdentity other = new(Guid.CreateVersion7(), identity.DeviceId, 1);
            YaraScanJob? created = await scans.CreateAsync(identity, new("/tmp/file", "rule test { condition: true }", 1024, 30), Guid.CreateVersion7(), token);
            Assert.IsNotNull(created);
            Assert.AreEqual(created.Id, (await scans.NextAsync(identity, token))!.Id);
            Assert.IsNull(await scans.NextAsync(other, token));
            Assert.IsTrue(await scans.CancelAsync(identity.DeviceId, created.Id, token));
            Assert.IsNull(await scans.NextAsync(identity, token));
            Assert.AreEqual(YaraScanOutcome.Cancelled, Assert.ContainsSingle(await scans.ListAsync(identity.DeviceId, token)).Result!.Outcome);
        }, context.CancellationToken);

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }

    [TestMethod]
    public Task BaselineResultsAndTimelineAreCommittedTogether() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource source = new() { Key = BaselineSources.LinuxShadow };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = "1", RetrievedAt = now,
                Digest = new byte[32], Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", RecordCount = 1 };
            await using (SecurityAnalysisDbContext db = new(options))
            {
                db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision);
                db.IntelligenceActivationEvents.Add(new() { SourceId = source.Id, RevisionId = revision.Id, OccurredAt = now, Scheduled = true });
                await db.SaveChangesAsync(token);
            }
            Guid agent = Guid.CreateVersion7(); Guid device = Guid.CreateVersion7();
            BaselineBatch batch = new(BaselineBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
                [new(source.Id, revision.Id, "AAAAAAAAAAA=", BaselineSources.LinuxShadowCheck, now, "debian:12", BaselineOutcome.Pass, "private evidence"),
                 new(source.Id, revision.Id, "AAAAAAAAAAA=", BaselineSources.LinuxShadowCheck, now, "debian:12", BaselineOutcome.Fail, "private evidence")]);
            HostHandler host = new(BaselineBatchCodec.Serialize(batch));
            using HttpClient http = new(host) { BaseAddress = new Uri("http://host/") };
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            HostSecurityBatchReady reference = new(agent, batch.BatchId, device, 1, "baseline");
            ServiceWork work = new(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(reference), Guid.CreateVersion7().ToString());
            SecurityWorkHandler failing = new(config, new TestClients(http), workWriter: new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([])));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => failing.ExecuteAsync(work, token));
            await using (SecurityAnalysisDbContext db = new(options)) Assert.AreEqual(0, await db.BaselineObservations.CountAsync(token));
            Assert.AreEqual(0, host.Deletes);
            SecurityWorkHandler consumer = new(config, new TestClients(http), workWriter: new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([new EventHandler()])));
            await consumer.ExecuteAsync(work, token);
            await consumer.ExecuteAsync(work, token);
            await using (SecurityAnalysisDbContext db = new(options)) Assert.AreEqual(2, await db.BaselineObservations.CountAsync(token));
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT Payload FROM scheduling.Outbox WHERE MessageType = 'rabbitmq.service-event'";
            Infrastructure.Messaging.ServiceEvent? envelope = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>((string)(await command.ExecuteScalarAsync(token))!);
            Assert.AreEqual(EventTimelineWork.BatchKind, envelope!.Kind);
            EventTimelineBatch deliveries = JsonSerializer.Deserialize<EventTimelineBatch>(envelope.Payload)!;
            Assert.HasCount(2, deliveries.Items);
            Assert.AreNotEqual(deliveries.Items[0].MessageId, deliveries.Items[1].MessageId);
            Assert.IsTrue(deliveries.Items.All(x => x.Entry.Source == "baseline" && x.Entry.ResourceId == device && !x.Entry.Evidence.Contains("private evidence")));
            command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox WHERE MessageType = 'rabbitmq.service-event'";
            Assert.AreEqual(1, (int)(await command.ExecuteScalarAsync(token))!);
        }, context.CancellationToken);

    [TestMethod]
    public Task DetectionTimelineUsesCallerTransaction() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            IConfigurationRoot config = new ConfigurationBuilder().Build();
            DetectionTimelineWriter writer = new(new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([new EventHandler()])));
            Guid device = Guid.CreateVersion7();
            string longKey = new('測', 2048);
            EventTimelineEntry[] entries = [new("inventory", DateTimeOffset.UtcNow, device, "device", "資產盤點變更：" + longKey, "evidence", $"/devices/{device:D}")];
            await using (SecurityAnalysisDbContext db = new(options))
            {
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                await writer.WriteAsync(db, entries, token);
                await transaction.RollbackAsync(token);
            }
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox";
            Assert.AreEqual(0, (int)(await command.ExecuteScalarAsync(token))!);
            await using (SecurityAnalysisDbContext db = new(options))
            {
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                await writer.WriteAsync(db, entries, token);
                await transaction.CommitAsync(token);
            }
            command.CommandText = "SELECT Payload FROM scheduling.Outbox";
            Infrastructure.Messaging.ServiceEvent? envelope = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>((string)(await command.ExecuteScalarAsync(token))!);
            Assert.AreEqual(EventTimelineWork.BatchKind, envelope!.Kind);
            EventTimelineBatch batch = JsonSerializer.Deserialize<EventTimelineBatch>(envelope.Payload)!;
            EventTimelineEntry entry = Assert.ContainsSingle(batch.Items).Entry;
            Assert.AreEqual(device, entry.ResourceId);
            Assert.AreEqual("資產盤點變更：" + longKey, entry.Summary);
        }, context.CancellationToken);

    [TestMethod]
    public Task RemovedIntegrityScopeDoesNotLeaveARecurringDelivery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            Guid agent = Guid.CreateVersion7();
            Guid device = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntegrityItem item = new(IntegrityKey.Create(IntegrityItemKind.File, ["test"]), IntegrityItemKind.File, new string('a', 64));
            (int Bytes, byte[] Digest) measured = IntegrityDigest.MeasureChunk([item]);
            IntegrityChunk chunk = new(6, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 1, Guid.CreateVersion7(), 1, now,
                IntegrityScanOutcome.Complete, false, null, 0, 1, 1, measured.Bytes, IntegrityDigest.Combine([measured.Digest]), [item]);
            HostHandler host = new(IntegrityChunkCodec.Serialize(chunk));
            using HttpClient http = new(host) { BaseAddress = new Uri("http://host/") };
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            SecurityWorkHandler consumer = new(config, new TestClients(http));
            HostSecurityBatchReady reference = new(agent, chunk.BatchId, device, 1, "integrity");
            ServiceWork work = new(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(reference), Guid.CreateVersion7().ToString());
            await consumer.ExecuteAsync(work, token);
            await consumer.ExecuteAsync(work, token);
            Assert.AreEqual(1, host.Gets);
            Assert.AreEqual(2, host.Deletes);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using SecurityAnalysisDbContext db = new(options);
            Assert.AreEqual(0, await db.IntegrityScans.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task OutOfOrderAndConflictingInventoryKeepsCommittedStaging() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Guid agent = Guid.CreateVersion7();
            Guid device = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryEntry[] items = [new("a", "a", "1", "x64")];
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items);
            InventoryChunk active = new(4, Guid.CreateVersion7(), now, Guid.CreateVersion7(), 2,
                InventorySource.LinuxDpkg, now, InventoryOutcome.Complete, 0, 2, 2, measured.Bytes * 2L,
                InventoryDigest.Combine([measured.Digest, measured.Digest]), items);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            async Task Deliver(InventoryChunk chunk)
            {
                HostHandler host = new(InventoryChunkCodec.Serialize(chunk));
                using HttpClient http = new(host) { BaseAddress = new Uri("http://host/") };
                SecurityWorkHandler consumer = new(config, new TestClients(http));
                HostSecurityBatchReady reference = new(agent, chunk.BatchId, device, 1, "inventory");
                ServiceWork work = new(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(reference), Guid.CreateVersion7().ToString());
                await consumer.ExecuteAsync(work, token);
                Assert.AreEqual(1, host.Deletes);
            }
            await Deliver(active);
            await Deliver(active with { Generation = 3, SnapshotId = Guid.CreateVersion7(), BatchId = Guid.CreateVersion7(), TotalBytes = 4 });
            await Deliver(active with { Generation = 1, SnapshotId = Guid.CreateVersion7(), BatchId = Guid.CreateVersion7() });
            await using SecurityAnalysisDbContext db = new(options);
            InventorySourceState state = await db.InventorySources.SingleAsync(token);
            Assert.AreEqual(2L, state.ActiveGeneration);
            Assert.AreEqual(0L, state.ClosedGeneration);
            Assert.AreEqual(1, await db.InventoryChunks.CountAsync(token));
            Assert.AreEqual(1, await db.InventorySnapshots.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task SavesYaraResultBeforeDeletingHostBatchAndDeduplicatesRetry() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Guid agent = Guid.CreateVersion7();
            Guid device = Guid.CreateVersion7();
            Guid id = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using (SecurityAnalysisDbContext db = new(options))
            {
                db.YaraScans.Add(new YaraScan { Id = id, AgentId = agent, DeviceId = device, RequestedBy = Guid.CreateVersion7(),
                    FilePath = "/tmp/test", Rules = "rule test { condition: true }", MaximumBytes = 1024, TimeoutSeconds = 30, RequestedAt = now });
                await db.SaveChangesAsync(token);
            }
            byte[] payload = YaraResultBatchCodec.Serialize(new(YaraResultBatchCodec.SchemaVersion, id, now,
                new(YaraScanOutcome.Completed, "matched", "", false, now)));
            HostHandler fake = new(payload);
            using HttpClient http = new(fake) { BaseAddress = new Uri("http://host/") };
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            OutboxWriter publisher = new([new EventHandler()]);
            SecurityWorkHandler consumer = new(config, new TestClients(http), timeline: new YaraTimelineWriter(new Vigiloom.Infrastructure.Messaging.EventOutbox(publisher)),
                notifications: new EventNotificationWriter(publisher));
            HostSecurityBatchReady reference = new(agent, id, device, 1, "yara");
            ServiceWork work = new(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(reference), Guid.CreateVersion7().ToString());
            SecurityWorkHandler failing = new(config, new TestClients(http), timeline: new YaraTimelineWriter(new Vigiloom.Infrastructure.Messaging.EventOutbox(new OutboxWriter([]))));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => failing.ExecuteAsync(work, token));
            await using (SecurityAnalysisDbContext beforeRetry = new(options))
                Assert.IsNull((await beforeRetry.YaraScans.SingleAsync(token)).Outcome);
            Assert.AreEqual(0, fake.Deletes);
            await consumer.ExecuteAsync(work, token);
            await consumer.ExecuteAsync(work, token);
            await using SecurityAnalysisDbContext verify = new(options);
            YaraScan scan = await verify.YaraScans.SingleAsync(token);
            Assert.AreEqual("matched", scan.Output);
            Assert.AreEqual((int)YaraScanOutcome.Completed, scan.Outcome);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT Payload FROM scheduling.Outbox WHERE MessageType = 'rabbitmq.service-event'";
            List<Infrastructure.Messaging.ServiceEvent> messages = [];
            await using (SqlDataReader reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) messages.Add(JsonSerializer.Deserialize<Infrastructure.Messaging.ServiceEvent>(reader.GetString(0))!);
            Infrastructure.Messaging.ServiceEvent envelope = messages.Single(x => x.Kind == EventTimelineWork.Kind);
            Contracts.Notifications.NotificationRequest alert = JsonSerializer.Deserialize<Contracts.Notifications.NotificationRequest>(
                messages.Single(x => x.Kind == Contracts.Notifications.NotificationWork.Kind).Payload)!;
            Assert.AreEqual("yara", alert.Source);
            Assert.AreEqual(device, alert.ResourceId);
            EventTimelineDelivery? timeline = JsonSerializer.Deserialize<Vigiloom.Contracts.Events.EventTimelineDelivery>(envelope.Payload);
            Assert.AreEqual(id, timeline!.MessageId);
            Assert.AreEqual(device, timeline.Entry.ResourceId);
            Assert.AreEqual("yara", timeline.Entry.Source);
            Assert.StartsWith("YARA 規則命中", timeline.Entry.Summary);
            Assert.HasCount(2, messages);
            Assert.AreEqual(2, fake.Gets);
            Assert.AreEqual(2, fake.Deletes);
        }, context.CancellationToken);

    [TestMethod]
    public Task RecordsYaraStartOnceAndKeepsFinalStatus() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Guid agent = Guid.CreateVersion7();
            Guid device = Guid.CreateVersion7();
            Guid id = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using (SecurityAnalysisDbContext db = new(options))
            {
                db.YaraScans.Add(new YaraScan { Id = id, AgentId = agent, DeviceId = device, RequestedBy = Guid.CreateVersion7(),
                    FilePath = "/tmp/test", Rules = "rule test { condition: true }", MaximumBytes = 1024, TimeoutSeconds = 30, RequestedAt = now });
                await db.SaveChangesAsync(token);
            }
            using HttpClient http = new();
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            SecurityWorkHandler consumer = new(config, new TestClients(http));
            YaraScanStarted start = new(id, agent, device, now);
            ServiceWork work = new(nameof(YaraScanStarted), JsonSerializer.Serialize(start), Guid.CreateVersion7().ToString());
            await consumer.ExecuteAsync(work, token);
            await consumer.ExecuteAsync(work, token);
            await consumer.ExecuteAsync(new(nameof(YaraScanStarted), JsonSerializer.Serialize(start with { StartedAt = now.AddSeconds(5) }), Guid.CreateVersion7().ToString()), token);
            await using (SecurityAnalysisDbContext db = new(options))
            {
                YaraScan? scan = await db.YaraScans.SingleAsync(token);
                Assert.AreEqual(now, scan.StartedAt);
                scan.Outcome = (int)YaraScanOutcome.Cancelled;
                scan.CompletedAt = now.AddSeconds(10);
                await db.SaveChangesAsync(token);
            }
            await consumer.ExecuteAsync(new(nameof(YaraScanStarted), JsonSerializer.Serialize(start with { StartedAt = now.AddSeconds(20) }), Guid.CreateVersion7().ToString()), token);
            await using SecurityAnalysisDbContext verify = new(options);
            YaraScan result = await verify.YaraScans.SingleAsync(token);
            Assert.AreEqual(now, result.StartedAt);
            Assert.AreEqual((int)YaraScanOutcome.Cancelled, result.Outcome);
            YaraScans? scans = new(new Factory(options), TimeProvider.System);
            Assert.AreEqual(now, (await scans.GetAsync(device, id, token))!.StartedAt);
        }, context.CancellationToken);

    private sealed class TestClients(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class HostHandler(byte[] payload) : HttpMessageHandler
    {
        public int Gets { get; private set; }
        public int Deletes { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get) { Gets++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }); }
            Deletes++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }
}
