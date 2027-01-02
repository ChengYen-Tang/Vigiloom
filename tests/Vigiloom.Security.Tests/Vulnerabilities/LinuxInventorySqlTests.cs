using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;
using System.Security.Cryptography;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Vulnerabilities;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Application.Vulnerabilities.Fedora;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Security.Tests.Fixtures;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class LinuxInventorySqlTests(TestContext context)
{
    private sealed class FailingNotificationWriter : INotificationWriter
    {
        public Task WriteAsync(NotificationRequest request, DbConnection connection, DbTransaction transaction, CancellationToken token) =>
            throw new InvalidOperationException("Simulated notification failure");
        public Task WriteBatchAsync(IReadOnlyList<NotificationRequest> requests, DbConnection connection, DbTransaction transaction, CancellationToken token) =>
            throw new InvalidOperationException("Simulated notification failure");
    }
    [TestMethod]
    public Task Fedora_CentralCatalogWorksWithoutDnfAndTracksUpdates() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            MutableClock clock = new(now);
            Factory factory = new(options);
            OwnerResolver resolver = new(owner);
            using FedoraHttp http = new();
            FedoraReassessment job = new(factory, resolver, new OwnerFence(true), clock, NullLogger<FedoraReassessment>.Instance,
                http, new IntelligencePublication(factory, new OperationAuditWriter(), clock));
            VulnerabilityMonitoring monitoring = new(factory, new DeviceSource(owner), resolver, clock,
                new KevCatalog(factory, clock), NullLogger<VulnerabilityMonitoring>.Instance);
            await PublishAsync(db, owner, now, token, InventorySource.HostSystem, InventoryChunkCodec.SchemaVersion,
                new("host", "host", "6.1", "X64", OperatingSystem: "Linux", ProcessArchitecture: "X64",
                    Runtime: ".NET 11", AvailableProcessorCount: 2, OperatingSystemFamily: "Linux", DistributionId: "fedora", DistributionVersion: "42"), 1);
            await Send("0:2.84.3-1.fc42", 1);
            await job.RunAsync(token);
            CurrentVulnerabilityPage before = await Read("CVE-2025-7039");
            Assert.AreEqual(VulnerabilityCoverageStatus.Current, before.Status);
            Assert.AreEqual(new FedoraCoverage(true, 1, 0, 0, 1), before.Fedora);
            Assert.AreEqual(3, before.PackageCount);
            Assert.AreEqual(1, before.UnknownPackageCount);
            Assert.AreEqual("other.x86_64", before.CoverageGaps!.Single().PackageKey);
            Assert.IsFalse(before.GapsHaveMore);
            CurrentVulnerability row = before.Items.Single();
            Assert.AreEqual(0, row.State);
            Assert.AreEqual("FEDORA-2025-16acfe9927", row.AdvisoryId);
            Assert.AreEqual("CVE-2025-7039", row.Fedora!.ReferencedCves.Single());
            Assert.AreEqual("Resolve CVE-2025-7039", (await monitoring.GetAdvisoryAsync(owner.DeviceId, row.Id, token))?.Description);
            Assert.AreEqual("0:2.84.4-1.fc42", row.FixedVersion);
            Assert.IsEmpty((await Read("CVE-2025-0000")).Items);
            await job.RunAsync(token);
            Assert.AreEqual(1, await db.VulnerabilityRuns.CountAsync(token));
            await Send("0:2.84.4-1.fc42", 2);
            Assert.AreEqual(VulnerabilityCoverageStatus.Stale, (await Read(null)).Status);
            await job.RunAsync(token);
            CurrentVulnerabilityPage updated = await Read(null);
            Assert.AreEqual(new FedoraCoverage(true, 0, 1, 0, 1), updated.Fedora);
            CurrentVulnerability after = updated.Items.Single();
            Assert.AreEqual(row.Id, after.Id);
            Assert.AreEqual(1, after.State);
            Assert.AreEqual(2, await db.VulnerabilityEvaluations.CountAsync(token));
            Assert.AreEqual(1, http.Downloads);
            VulnerabilityHistoryPage? history = await monitoring.GetHistoryAsync(owner.DeviceId, row.Id, now.AddDays(-1), now.AddMinutes(1), null, token);
            Assert.IsNotNull(history);
            Assert.HasCount(2, history.Items);
            Assert.AreSequenceEqual(new[] { 0, 1 }, history.Items.Select(x => x.State).Order());
            await db.IntelligenceSources.Where(x => x.Key == "fedora-42-x86_64").ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false), token);
            Assert.AreEqual(VulnerabilityCoverageStatus.Missing, (await Read(null)).Status);

            Task Send(string version, long generation) => PublishAsync(db, owner, now, token, InventorySource.LinuxRpm,
                InventoryChunkCodec.SchemaVersion, new($"glib2:x86_64:{version}", "glib2", version, "x86_64", "Fedora Project"), generation,
                new("acl:x86_64:0:2.3.2-3.fc42", "acl", "0:2.3.2-3.fc42", "x86_64", "Fedora Project"),
                new("other:x86_64:0:2-1.fc42", "other", "0:2-1.fc42", "x86_64", "Third party"));
            async Task<CurrentVulnerabilityPage> Read(string? search) =>
                await monitoring.GetCurrentAsync(owner.DeviceId, 1, search, null, token) ?? throw new AssertFailedException();
        }, context.CancellationToken);

    private sealed class FedoraHttp : HttpMessageHandler, IHttpClientFactory
    {
        public int Downloads { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "dl.fedoraproject.org")
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            Assert.AreEqual("archives.fedoraproject.org", request.RequestUri.Host);
            using MemoryStream bytes = new();
            using (SharpCompress.Compressors.ZStandard.CompressionStream stream = new(bytes, 3, 0, true))
                stream.Write(Encoding.UTF8.GetBytes(FedoraTests.Xml));
            byte[] data = bytes.ToArray();
            string hash = Convert.ToHexStringLower(SHA256.HashData(data));
            string metadata = $"""
                <repomd xmlns="http://linux.duke.edu/metadata/repo"><data type="updateinfo">
                <checksum type="sha256">{hash}</checksum><location href="repodata/{hash}-updateinfo.xml.zst"/></data></repomd>
                """;
            bool manifest = request.RequestUri.AbsolutePath.EndsWith("repomd.xml", StringComparison.Ordinal);
            if (!manifest) Downloads++;
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(manifest ? Encoding.UTF8.GetBytes(metadata) : data) });
        }
    }

    [TestMethod]
    public Task Rpm_HidesMissingAndStaleEvidenceAndPagesPendingVendorUpdates() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            MutableClock clock = new(now);
            Factory factory = new(options);
            VulnerabilityMonitoring monitoring = new(factory, new DeviceSource(owner), new OwnerResolver(owner), clock,
                new KevCatalog(factory, clock), NullLogger<VulnerabilityMonitoring>.Instance);
            InventoryEntry host = new("host", "host", "6.1", "x64", OperatingSystem: "Linux", ProcessArchitecture: "x64",
                Runtime: ".NET 11", AvailableProcessorCount: 2, OperatingSystemFamily: "Linux", DistributionId: "fedora", DistributionVersion: "42");
            InventoryEntry package = new("lib:x86_64:0:1-1", "lib", "0:1-1", "x86_64");
            await PublishAsync(db, owner, now, token, InventorySource.HostSystem, InventoryChunkCodec.SchemaVersion, host, 1);
            await Send(package, 1);
            package = package with { RpmRelease = "fedora:42" };
            Assert.AreEqual(VulnerabilityCoverageStatus.Missing, (await Read()).Status);

            RpmSecurityUpdate[] updates = Enumerable.Range(1, 51).Select(i => new RpmSecurityUpdate($"FEDORA-2026-{i:D4}", "Important", "1:2-3.fc42")).ToArray();
            await Send(package with { RpmUpdates = updates }, 2);
            CurrentVulnerabilityPage first = await Read();
            Assert.AreEqual(VulnerabilityCoverageStatus.UpdatesOnly, first.Status);
            Assert.IsTrue(first.HasMore);
            Assert.IsNotNull(first.Rpm);
            Assert.HasCount(50, first.Rpm.Items);
            Assert.AreEqual("0:1-1", first.Rpm.Items[0].InstalledVersion);
            Assert.AreEqual("1:2-3.fc42", first.Rpm.Items[0].FixedVersion);
            Assert.AreEqual("FEDORA-2026-0051", (await Read(2)).Rpm!.Items.Single().Advisory);
            Assert.AreEqual("FEDORA-2026-0002", (await Read(search: "fedora-2026-0002")).Rpm!.Items.Single().Advisory);

            await Send(package with { RpmRelease = "fedora:41", RpmUpdates = [new("FEDORA-2026-0003", "Low", "3-1")] }, 3);
            Assert.AreEqual(VulnerabilityCoverageStatus.Missing, (await Read()).Status);
            await Send(package with { RpmUpdates = [] }, 4);
            CurrentVulnerabilityPage empty = await Read();
            Assert.AreEqual(VulnerabilityCoverageStatus.UpdatesOnly, empty.Status);
            Assert.IsEmpty(empty.Rpm!.Items);
            clock.Now = now.AddDays(15);
            await PublishAsync(db, owner, clock.Now, token, InventorySource.HostSystem, InventoryChunkCodec.SchemaVersion, host, 2);
            Assert.AreEqual(VulnerabilityCoverageStatus.Stale, (await Read()).Status);

            Task Send(InventoryEntry item, long generation) =>
                PublishAsync(db, owner, now, token, InventorySource.LinuxRpm,
                    item.RpmUpdates is null ? InventoryChunkCodec.SchemaVersion : InventoryChunkCodec.RpmUpdateSchemaVersion, item, generation);
            async Task<CurrentVulnerabilityPage> Read(int page = 1, string? search = null) =>
                await monitoring.GetCurrentAsync(owner.DeviceId, page, search, null, token) ?? throw new AssertFailedException();
        }, context.CancellationToken);

    private static async Task PublishAsync(SecurityAnalysisDbContext db, InventoryOwner owner, DateTimeOffset now, CancellationToken token,
        InventorySource kind, int schema, InventoryEntry item, long generation, params InventoryEntry[] additional)
    {
        InventoryEntry[] items = [item, .. additional];
        (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items);
        InventoryChunk chunk = new(schema, Guid.CreateVersion7(), now, Guid.CreateVersion7(), generation, kind, now,
            InventoryOutcome.Complete, 0, 1, items.Length, measured.Bytes, InventoryDigest.Combine([measured.Digest]), items);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, owner, chunk, now, token);
        Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
        await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
        await transaction.CommitAsync(token);
        db.ChangeTracker.Clear();
    }

    [TestMethod]
    public Task Debian_TracksPackageFixAndReappearance() =>
        ReusableSecurityDatabase.ExecuteWithOperationsAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            DbContextOptions<OperationsDbContext> operationOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            await PublishAsync(db, owner, now, token, InventorySource.HostSystem, InventoryChunkCodec.SchemaVersion,
                new InventoryEntry("host", "host", "6.1", "x64", OperatingSystem: "Linux", ProcessArchitecture: "x64",
                    Runtime: ".NET 10", AvailableProcessorCount: 2, OperatingSystemFamily: "Linux", DistributionId: "debian", DistributionVersion: "12"), 1);
            await PublishPackage("1.0-1", 1);
            IntelligenceSource? source = new() { Key = DebianRevisionStage.SourceKey, Enabled = true, LastSuccessfulCheckAt = now };
            byte[] tracker = """{"openssl":{"CVE-2025-1234":{"description":"Example service interruption","releases":{}}}}"""u8.ToArray();
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = "test", RetrievedAt = now,
                Digest = SHA256.HashData(tracker), Artifact = tracker, SchemaVersion = DebianRevisionStage.SchemaVersion,
                MappingVersion = DebianRevisionStage.MappingVersion, LicenseEvidence = DebianRefresh.LicenseEvidence, RecordCount = 252, Normalized = true };
            source.LastObservedRevisionId = revision.Id;
            db.IntelligenceSources.Add(source);
            db.IntelligenceRevisions.Add(revision);
            db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = revision.Id, ActivatedAt = now });
            db.DebianAdvisories.Add(new DebianAdvisory { RevisionId = revision.Id, Release = "bookworm", SourcePackage = "openssl",
                AdvisoryId = "CVE-2025-1234", State = (int)DebianAdvisoryState.FixedVersion, FixedVersion = "2.0-1" });
            // One source crosses the old page boundary and sorts into the second group of source packages.
            for (int i = 0; i < 251; i++)
                db.DebianAdvisories.Add(new DebianAdvisory { RevisionId = revision.Id, Release = "bookworm", SourcePackage = "lib99",
                    AdvisoryId = $"CVE-2025-{2000 + i}", State = (int)DebianAdvisoryState.FixedVersion, FixedVersion = "2.0-1" });
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
            DebianPackageEvaluation evaluator = new(new Factory(options), TimeProvider.System);
            RecordingDetectionTimeline timeline = new();
            LinuxAssessmentWriter writer = new(new Factory(options), new OwnerFence(true), TimeProvider.System, new NotificationWriter(), timeline: timeline);
            LinuxPackageAssessment? first = await evaluator.EvaluateAsync(owner, TimeSpan.FromHours(1), token);
            Assert.AreEqual(LinuxEvaluationStatus.Ready, first.Status);
            Assert.AreEqual(MatchState.Affected, first.Findings!.Single().State);
            LinuxAssessmentWriter failing = new(new Factory(options), new OwnerFence(true), TimeProvider.System, new FailingNotificationWriter());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.WriteAsync(owner, first, TimeSpan.FromHours(1), token));
            Assert.AreEqual(0, await db.VulnerabilityRuns.CountAsync(token));
            Assert.AreEqual(0, await db.VulnerabilityFindings.CountAsync(token));
            Assert.AreEqual(0, await db.VulnerabilityEvaluations.CountAsync(token));
            Assert.AreEqual(0, await db.VulnerabilityCoverage.CountAsync(token));
            LinuxAssessmentWriter failingTimeline = new(new Factory(options), new OwnerFence(true), TimeProvider.System, timeline: new FailingDetectionTimeline());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failingTimeline.WriteAsync(owner, first, TimeSpan.FromHours(1), token));
            Assert.AreEqual(0, await db.VulnerabilityRuns.CountAsync(token));
            Assert.AreEqual(0, await db.VulnerabilityEvaluations.CountAsync(token));
            Assert.AreEqual(LinuxWriteResult.Written, await writer.WriteAsync(owner, first, TimeSpan.FromHours(1), token));
            Assert.AreEqual(LinuxWriteResult.AlreadyWritten, await writer.WriteAsync(owner, first, TimeSpan.FromHours(1), token));
            Contracts.Events.EventTimelineEntry timelineEntry = Assert.ContainsSingle(timeline.Entries);
            Assert.AreEqual("vulnerability", timelineEntry.Source);
            Assert.AreEqual(owner.DeviceId, timelineEntry.ResourceId);
            Assert.Contains("CVE-2025-1234", timelineEntry.Summary);
            LinuxPackageAssessment unknown = first with { RunId = Guid.CreateVersion7(), Findings = first.Findings!.Select(x => x with { State = MatchState.Unknown }).ToArray() };
            Assert.AreEqual(LinuxWriteResult.Written, await writer.WriteAsync(owner, unknown, TimeSpan.FromHours(1), token));
            LinuxPackageAssessment sameAffected = first with { RunId = Guid.CreateVersion7() };
            Assert.AreEqual(LinuxWriteResult.Written, await writer.WriteAsync(owner, sameAffected, TimeSpan.FromHours(1), token));
            await using (OperationsDbContext operations = new(operationOptions))
                Assert.AreEqual(1, await operations.Set<Notification>().CountAsync(token));
            CurrentVulnerabilityPage current = await new VulnerabilityCurrent(new Factory(options), TimeProvider.System)
                .GetAsync(owner, 1, TimeSpan.FromHours(1), token, debian: true);
            Assert.AreEqual(VulnerabilityCoverageStatus.Current, current.Status);
            Assert.AreEqual("debian-security", current.SourceProvider);
            Assert.AreEqual("CVE-2025-1234", current.Items.Single().AdvisoryId);
            Guid findingId = current.Items.Single().Id;
            using AdvisoryCatalogCache cache = new();
            Factory advisoryFactory = new(options);
            AdvisoryReader advisories = new(advisoryFactory, TimeProvider.System,
                new KevCatalog(advisoryFactory, TimeProvider.System), NullLogger.Instance, cache);
            Assert.AreEqual("Example service interruption", (await advisories.ReadAsync(owner, findingId, token))?.Description);
            Assert.IsNull(await AdvisoryCatalogCache.ReadAsync(cache, db, source.Key, source.Id, revision.Id, "other", "CVE-2025-1234", token));
            LinuxReassessment scheduled = new(new Factory(options), new OwnerResolver(owner), new OwnerFence(true), TimeProvider.System, NullLogger<LinuxReassessment>.Instance, new NotificationWriter());
            await PublishPackage("2.0-1", 2);
            LinuxPackageAssessment? fixedAssessment = await evaluator.EvaluateAsync(owner, TimeSpan.FromHours(1), token);
            Assert.AreEqual(MatchState.Fixed, fixedAssessment.Findings!.Single().State);
            await scheduled.RunAsync(token);
            CurrentVulnerabilityPage afterFix = await new VulnerabilityCurrent(new Factory(options), TimeProvider.System)
                .GetAsync(owner, 1, TimeSpan.FromHours(1), token, debian: true);
            Assert.AreEqual((int)MatchState.Fixed, afterFix.Items.Single().State);
            await using (OperationsDbContext operations = new(operationOptions))
                Assert.AreEqual(2, await operations.Set<Notification>().CountAsync(token));
            await PublishPackage("1.0-1", 3);
            LinuxPackageAssessment? resurfaced = await evaluator.EvaluateAsync(owner, TimeSpan.FromHours(1), token);
            Assert.AreEqual(MatchState.Affected, resurfaced.Findings!.Single().State);
            await scheduled.RunAsync(token);
            VulnerabilityMonitoring monitoring = new(new Factory(options), new DeviceSource(owner), new OwnerResolver(owner), TimeProvider.System,
                new KevCatalog(new Factory(options), TimeProvider.System), NullLogger<VulnerabilityMonitoring>.Instance);
            CurrentVulnerabilityPage? afterReturn = await monitoring.GetCurrentAsync(owner.DeviceId, 1, null, null, token);
            Assert.IsNotNull(afterReturn);
            Assert.AreEqual("debian-security", afterReturn.SourceProvider);
            Assert.AreEqual((int)MatchState.Affected, afterReturn.Items.Single().State);
            await using (OperationsDbContext operations = new(operationOptions))
                Assert.AreEqual(3, await operations.Set<Notification>().CountAsync(token));
            VulnerabilityHistoryPage? history = await new VulnerabilityHistory(new Factory(options)).GetAsync(owner.DeviceId, findingId, now.AddMinutes(-1), now.AddMinutes(1), null, token);
            Assert.IsNotNull(history);
            Assert.HasCount(5, history.Items);
            Assert.AreSequenceEqual(new[] { (int)MatchState.Affected, (int)MatchState.Unknown, (int)MatchState.Affected, (int)MatchState.Fixed, (int)MatchState.Affected }, history.Items.Select(x => x.State).ToArray(), SequenceOrder.InAnyOrder);

            InventoryEntry[] extra = Enumerable.Range(1, 99).Select(i => new InventoryEntry(
                $"lib{i}:amd64", $"lib{i}", "1.0-1", "amd64", SourcePackageName: i == 98 ? "openssl" : $"lib{i}", SourcePackageVersion: i == 98 ? "2.0-1" : "1.0-1")).ToArray();
            await PublishAsync(db, owner, now, token, InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion,
                new InventoryEntry("openssl:amd64", "openssl", "1.0-1", "amd64", SourcePackageName: "openssl", SourcePackageVersion: "1.0-1"), 4, extra);
            LinuxPackageAssessment mixed = await evaluator.EvaluateAsync(owner, TimeSpan.FromHours(1), token);
            Assert.AreEqual(LinuxEvaluationStatus.Ready, mixed.Status);
            IReadOnlyList<LinuxPackageFinding> results = mixed.Findings!;
            Assert.HasCount(350, results);
            Assert.AreEqual(97, results.Count(x => x.Reason == LinuxFindingReason.NoAdvisoryEvidence));
            Assert.AreEqual(MatchState.Affected, results.Single(x => x.PackageKey == "openssl:amd64").State);
            Assert.AreEqual(MatchState.Fixed, results.Single(x => x.PackageKey == "lib98:amd64").State);
            Assert.HasCount(251, results.Where(x => x.PackageKey == "lib99:amd64").Select(x => x.AdvisoryId).Distinct().ToArray());

            Task PublishPackage(string version, long generation) => PublishAsync(db, owner, now, token, InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion,
                new InventoryEntry("openssl:amd64", "openssl", version, "amd64", SourcePackageName: "openssl", SourcePackageVersion: version), generation);
        }, context.CancellationToken);

    [TestMethod]
    public Task Load_RequiresCurrentVerifiedInventoryForResolvedAgent() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)
                    .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryOwner? owner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            await Publish(InventorySource.HostSystem, InventoryChunkCodec.SchemaVersion,
                new InventoryEntry("host", "host", "6.8", "x64", OperatingSystem: "Linux", ProcessArchitecture: "x64",
                    Runtime: ".NET 10", AvailableProcessorCount: 2, OperatingSystemFamily: "Linux", DistributionId: "ubuntu", DistributionVersion: "24.04"));
            await Publish(InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion,
                new InventoryEntry("openssl:amd64", "openssl", "1.2-1", "amd64", SourcePackageName: "openssl", SourcePackageVersion: "1.2-1"),
                secondItem: new InventoryEntry("other:amd64", "other", "1.0-1", "amd64", SourcePackageName: "other", SourcePackageVersion: "1.0-1"),
                thirdItem: new InventoryEntry("libssl:amd64", "libssl", "2.0-1", "amd64", SourcePackageName: "openssl", SourcePackageVersion: "2.0-1"));
            LinuxInventoryEvidence? result = await LinuxInventory.LoadAsync(db, owner, now, TimeSpan.FromHours(1), token);
            Assert.AreEqual(LinuxInventoryStatus.Ready, result.Status);
            Assert.AreEqual("Ubuntu:24.04:LTS", result.Ecosystem);
            Assert.AreEqual("openssl", result.Packages!.Single(x => x.Key == "openssl:amd64").SourcePackageName);
            IntelligenceSource? source = new() { Key = UbuntuRevisionStage.SourceKey, Enabled = true, LastSuccessfulCheckAt = now };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = "test", RetrievedAt = now,
                Digest = new byte[32], Artifact = [1], SchemaVersion = UbuntuRevisionStage.SchemaVersion,
                MappingVersion = UbuntuRevisionStage.MappingVersion, LicenseEvidence = UbuntuRevisionStage.LicenseEvidence, RecordCount = 1 };
            source.LastObservedRevisionId = revision.Id;
            db.IntelligenceSources.Add(source);
            db.IntelligenceRevisions.Add(revision);
            await db.SaveChangesAsync(token);
            byte[] raw = Encoding.UTF8.GetBytes("""
                {"summary":"Example package advisory","details":"Example service interruption",
                "id":"UBUNTU-CVE-2025-0012","modified":"2025-01-01T00:00:00Z","severity":[{"type":"Ubuntu","score":"high"}],"affected":[{"package":{"ecosystem":"Ubuntu:24.04:LTS","name":"openssl"},"ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"2.0-1"}]}]},{"package":{"ecosystem":"Ubuntu:24.04:LTS","name":"openssl"},"ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"3.0-1"},{"fixed":"4.0-1"}]}]}]}
                """);
            UbuntuOsvRecord record = UbuntuOsvReader.Read(raw, 1024);
            UbuntuOsvDocument document = await UbuntuOsvDocument.CreateAsync(record, raw, token);
            UbuntuRevisionWriter writer = await UbuntuRevisionWriter.OpenAsync(new Factory(options), revision.Id, revision.MappingVersion, token);
            await writer.WriteAsync([new(record.Id, document)], token);
            await db.IntelligenceRevisions.Where(x => x.Id == revision.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.Normalized, true), token);
            db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = revision.Id, ActivatedAt = now });
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
            UbuntuPackageEvaluation evaluation = new(new Factory(options), TimeProvider.System);
            HashSet<string> indexed = await UbuntuCandidates.IndexedSourcesAsync(db, "Ubuntu:24.04:LTS",
                [.. Enumerable.Range(0, 256).Select(i => $"absent{i}"), "openssl ", null, "  "], token);
            Assert.AreEqual("openssl", Assert.ContainsSingle(indexed));
            Assert.IsEmpty(await UbuntuCandidates.IndexedSourcesAsync(db, "Ubuntu:24.04:LTS", ["OpenSSL"], token));
            Assert.IsEmpty(await UbuntuCandidates.IndexedSourcesAsync(db, "Ubuntu:22.04:LTS", ["openssl"], token));

            LinuxPackageAssessment? finding = await evaluation.EvaluateAsync(owner, TimeSpan.FromHours(1), token);
            Assert.AreEqual(LinuxEvaluationStatus.Ready, finding.Status);
            Assert.AreEqual(MatchState.Affected, finding.Findings!.Single(x => x.PackageKey == "openssl:amd64").State);
            Assert.AreEqual(UbuntuFixStatus.Available, finding.Findings!.Single(x => x.PackageKey == "openssl:amd64").FixStatus);
            Assert.AreEqual("2.0-1", finding.Findings!.Single(x => x.PackageKey == "openssl:amd64").FixedVersion);
            Assert.AreEqual("high", finding.Findings!.Single(x => x.PackageKey == "openssl:amd64").UbuntuPriority);
            Assert.AreEqual(PackageOrigin.AssumedDistribution, finding.Findings!.Single(x => x.PackageKey == "openssl:amd64").Origin);
            Assert.AreEqual(MatchState.Fixed, finding.Findings!.Single(x => x.PackageKey == "libssl:amd64").State);
            Assert.AreEqual(MatchState.Unknown, finding.Findings!.Single(x => x.PackageKey == "other:amd64").State);
            Assert.IsNull(finding.Findings!.Single(x => x.PackageKey == "other:amd64").AdvisoryId);
            Assert.AreEqual(LinuxFindingReason.NoAdvisoryEvidence, finding.Findings!.Single(x => x.PackageKey == "other:amd64").Reason);
            LinuxAssessmentWriter assessmentWriter = new(new Factory(options), new OwnerFence(true), TimeProvider.System);
            Assert.AreEqual(LinuxWriteResult.Written, await assessmentWriter.WriteAsync(owner, finding, TimeSpan.FromHours(1), token));
            Assert.AreEqual(LinuxWriteResult.AlreadyWritten, await assessmentWriter.WriteAsync(owner, finding, TimeSpan.FromHours(1), token));
            LinuxPackageAssessment nextRun = finding with { RunId = Guid.CreateVersion7() };
            Assert.AreEqual(LinuxWriteResult.Written, await assessmentWriter.WriteAsync(owner, nextRun, TimeSpan.FromHours(1), token));
            Assert.AreEqual(LinuxWriteResult.AlreadyWritten, await assessmentWriter.WriteAsync(owner, finding, TimeSpan.FromHours(1), token));
            LinuxPackageFinding[] modified = finding.Findings!.Select(x => x with { State = MatchState.Unknown }).ToArray();
            Assert.AreEqual(LinuxWriteResult.Conflict, await assessmentWriter.WriteAsync(owner, finding with { Findings = modified }, TimeSpan.FromHours(1), token));
            LinuxPackageFinding[] changedPriority = finding.Findings!.Select(x => x.AdvisoryId is null ? x : x with { UbuntuPriority = "low" }).ToArray();
            Assert.AreEqual(LinuxWriteResult.Conflict, await assessmentWriter.WriteAsync(owner, finding with { Findings = changedPriority }, TimeSpan.FromHours(1), token));
            Assert.AreEqual(2, await db.VulnerabilityFindings.CountAsync(token));
            Assert.AreEqual(4, await db.VulnerabilityEvaluations.CountAsync(token));
            string[] migrations = db.Database.GetMigrations().ToArray();
            int priorityMigration = Array.FindIndex(migrations, x => x.EndsWith("_UbuntuPriority", StringComparison.Ordinal));
            Assert.IsGreaterThan(0, priorityMigration);
            await Assert.ThrowsAsync<SqlException>(() => db.GetService<IMigrator>().MigrateAsync(migrations[priorityMigration - 1], token));
            // Later migrations may already have been rolled back before the protected downgrade failed.
            await db.Database.MigrateAsync(token);
            Assert.AreEqual(4, await db.VulnerabilityEvaluations.CountAsync(x => x.UbuntuPriority == "high", token));
            Domain.Vulnerabilities.VulnerabilityUnknownPackage gap = await db.VulnerabilityUnknownPackages.AsNoTracking().SingleAsync(x => x.RunId == finding.RunId, token);
            Assert.AreEqual("other:amd64", gap.PackageKey);
            Assert.AreEqual((int)LinuxFindingReason.NoAdvisoryEvidence, gap.Reason);
            Assert.AreEqual("other", gap.SourcePackage);
            Assert.AreEqual("1.0-1", gap.BinaryVersion);
            Domain.Vulnerabilities.VulnerabilityRun runEvidence = await db.VulnerabilityRuns.AsNoTracking().SingleAsync(x => x.RunId == finding.RunId, token);
            Assert.AreEqual(revision.Id, runEvidence.RevisionId);
            Assert.AreEqual(owner.AgentId, runEvidence.AgentId);
            Assert.AreEqual(finding.HostSnapshotId, runEvidence.HostSnapshotId);
            Assert.AreEqual(finding.PackageSnapshotId, runEvidence.PackageSnapshotId);
            Assert.AreEqual(LinuxAssessmentWriter.MatcherVersion, runEvidence.MatcherVersion);
            Assert.AreEqual("Ubuntu:24.04:LTS", runEvidence.Ecosystem);
            Domain.Vulnerabilities.VulnerabilityCoverage coverage = await db.VulnerabilityCoverage.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(3, coverage.PackageCount);
            Assert.AreEqual(1, coverage.UnknownPackageCount);
            VulnerabilityCurrent? currentQuery = new(new Factory(options), TimeProvider.System);
            CurrentVulnerabilityPage current = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token);
            Assert.AreEqual(VulnerabilityCoverageStatus.Current, current.Status);
            Assert.HasCount(2, current.Items);
            CurrentVulnerability openssl = current.Items.Single(x => x.PackageKey == "openssl:amd64");
            Assert.AreEqual((int)UbuntuFixStatus.Available, openssl.FixStatus);
            Assert.AreEqual("2.0-1", openssl.FixedVersion);
            Assert.AreEqual("high", openssl.UbuntuPriority);
            Factory advisoryFactory = new(options);
            AdvisoryReader advisories = new(advisoryFactory, TimeProvider.System, new KevCatalog(advisoryFactory, TimeProvider.System), NullLogger.Instance);
            AdvisoryOverview? overview = await advisories.ReadAsync(owner, openssl.Id, token);
            Assert.IsNotNull(overview);
            Assert.AreEqual("Example package advisory", overview.Title);
            Assert.AreEqual("Example service interruption", overview.Description);
            VulnerabilityHistoryPage? history = await new VulnerabilityHistory(new Factory(options)).GetAsync(owner.DeviceId, openssl.Id,
                now.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1), null, token);
            Assert.IsNotNull(history);
            Assert.Contains(x => x.FixStatus == (int)UbuntuFixStatus.Available && x.FixedVersion == "2.0-1", history.Items);
            Assert.IsTrue(history.Items.All(x => x.UbuntuPriority == "high"));
            Assert.AreEqual((int)PackageOrigin.AssumedDistribution, current.Items[0].Origin);
            Assert.AreEqual(1, current.UnknownPackageCount);
            Assert.IsNotNull(current.CoverageGaps);
            Assert.AreEqual("other:amd64", current.CoverageGaps.Single().PackageKey);
            byte[] epssArtifact = new byte[18];
            IntelligenceSource epssSource = new() { Key = EpssSnapshotStage.SourceKey, Enabled = true, LastSuccessfulCheckAt = now };
            IntelligenceRevision epssRevision = new()
            { SourceId = epssSource.Id, UpstreamVersion = "v1", RetrievedAt = now, ReleasedAt = now,
                Digest = SHA256.HashData(epssArtifact), Artifact = epssArtifact, SchemaVersion = EpssSnapshotStage.Schema,
                MappingVersion = EpssSnapshotStage.Mapping, LicenseEvidence = EpssRefresh.LicenseEvidence, RecordCount = 1, Normalized = true };
            IntelligenceSource kevSource = new() { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = now };
            IntelligenceRevision kevRevision = new()
            { SourceId = kevSource.Id, UpstreamVersion = "v1", RetrievedAt = now,
                Digest = SHA256.HashData([1]), Artifact = [1], SchemaVersion = KevCatalogValidator.SchemaRevision,
                MappingVersion = KevUpdate.MappingVersion, LicenseEvidence = KevUpdate.LicenseEvidence, RecordCount = 1, Normalized = true };
            db.IntelligenceSources.AddRange(epssSource, kevSource);
            db.IntelligenceRevisions.AddRange(epssRevision, kevRevision);
            db.IntelligenceActivations.AddRange(new IntelligenceActivation { SourceId = epssSource.Id, RevisionId = epssRevision.Id, ActivatedAt = now },
                new IntelligenceActivation { SourceId = kevSource.Id, RevisionId = kevRevision.Id, ActivatedAt = now });
            db.IntelligenceActivationEvents.Add(new IntelligenceActivationEvent { SourceId = kevSource.Id, RevisionId = kevRevision.Id, Scheduled = true, OccurredAt = now });
            db.EpssScores.Add(new EpssScoreRecord { RevisionId = epssRevision.Id, Cve = "CVE-2025-0012", Probability = 0.85m, Percentile = 0.99m });
            db.KevRecords.Add(new KevRecord { RevisionId = kevRevision.Id, CveId = "CVE-2025-0012", VendorProject = "test", Product = "test", VulnerabilityName = "test", Description = "test", RequiredAction = "test" });
            await db.SaveChangesAsync(token);
            KevSnapshot kevSnapshot = await new KevCatalog(new Factory(options), TimeProvider.System).GetActiveAsync(token);
            CurrentVulnerabilityPage? ranked = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot);
            Assert.AreEqual("Ready", ranked.KevStatus);
            Assert.AreEqual("Ready", ranked.EpssStatus);
            Assert.AreEqual("openssl:amd64", ranked.Items[0].PackageKey);
            Assert.IsTrue(ranked.Items[0].KnownExploited);
            Assert.AreEqual(0.85m, ranked.Items[0].EpssProbability);
            CurrentVulnerabilityPage expiresDuringQuery = await new VulnerabilityCurrent(new Factory(options), new QueryExpiryClock(now.AddSeconds(1)))
                .GetAsync(owner, 1, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot);
            Assert.IsTrue(expiresDuringQuery.RankingChanged);
            Assert.IsEmpty(expiresDuringQuery.Items);
            List<Guid> addedFindings = new();
            for (int i = 0; i < 52; i++)
            {
                Domain.Vulnerabilities.VulnerabilityFinding added = new()
                {
                    DeviceId = owner.DeviceId, SourceId = source.Id, IdentityHash = SHA256.HashData(Encoding.UTF8.GetBytes($"rank-{i}")),
                    PackageKey = $"rank-{i:D2}", AdvisoryId = $"UBUNTU-CVE-2025-{i + 1000}", CurrentState = 0,
                    FirstEvaluatedAt = now, LastEvaluatedAt = now, LastPackageSnapshotId = coverage.PackageSnapshotId,
                    LastRevisionId = revision.Id, LastRunId = coverage.RunId
                };
                addedFindings.Add(added.Id);
                db.VulnerabilityFindings.Add(added);
                db.VulnerabilityEvaluations.Add(new Vigiloom.Security.Domain.Vulnerabilities.VulnerabilityEvaluation
                {
                    FindingId = added.Id, RunId = coverage.RunId, SourceId = source.Id, RevisionId = revision.Id, AgentId = owner.AgentId,
                    DeviceGeneration = owner.DeviceGeneration, HostSnapshotId = coverage.HostSnapshotId, PackageSnapshotId = coverage.PackageSnapshotId,
                    EvaluatedAt = now, MatcherVersion = LinuxAssessmentWriter.MatcherVersion, SourcePackage = "test", SourceVersion = "1",
                    BinaryVersion = "1", Ecosystem = "Ubuntu:24.04:LTS", Architecture = "amd64", State = 0
                });
            }
            db.EpssScores.Add(new EpssScoreRecord { RevisionId = epssRevision.Id, Cve = "CVE-2025-1051", Probability = 0.99m, Percentile = 0.99m });
            db.KevRecords.Add(new KevRecord { RevisionId = kevRevision.Id, CveId = "CVE-2025-1050", VendorProject = "test", Product = "test", VulnerabilityName = "test", Description = "test", RequiredAction = "test" });
            await db.SaveChangesAsync(token);
            await db.IntelligenceRevisions.Where(x => x.Id == epssRevision.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.RecordCount, 2), token);
            CurrentVulnerabilityPage firstRiskPage = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot);
            CurrentVulnerabilityPage secondRiskPage = await currentQuery.GetAsync(owner, 2, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot, rankingVersion: firstRiskPage.RankingVersion);
            Assert.IsTrue(firstRiskPage.HasMore);
            Assert.AreEqual("openssl:amd64", firstRiskPage.Items[0].PackageKey);
            Assert.AreEqual("rank-50", firstRiskPage.Items[1].PackageKey);
            Assert.AreEqual("rank-51", firstRiskPage.Items[2].PackageKey);
            Assert.IsEmpty(firstRiskPage.Items.Select(x => x.Id).Intersect(secondRiskPage.Items.Select(x => x.Id)));
            await db.VulnerabilityEvaluations.Where(x => addedFindings.Contains(x.FindingId)).ExecuteDeleteAsync(token);
            await db.VulnerabilityFindings.Where(x => addedFindings.Contains(x.Id)).ExecuteDeleteAsync(token);
            await db.EpssScores.Where(x => x.RevisionId == epssRevision.Id && x.Cve == "CVE-2025-1051").ExecuteDeleteAsync(token);
            await db.IntelligenceRevisions.Where(x => x.Id == epssRevision.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.RecordCount, 1), token);
            IntelligenceRevision replacement = new()
            { SourceId = source.Id, UpstreamVersion = "replacement", RetrievedAt = now,
                Digest = SHA256.HashData([2]), Artifact = [2], SchemaVersion = UbuntuRevisionStage.SchemaVersion,
                MappingVersion = UbuntuRevisionStage.MappingVersion, LicenseEvidence = UbuntuRevisionStage.LicenseEvidence, RecordCount = 0 };
            db.IntelligenceRevisions.Add(replacement);
            await db.SaveChangesAsync(token);
            await db.IntelligenceActivations.Where(x => x.SourceId == source.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.RevisionId, replacement.Id), token);
            await db.IntelligenceActivations.Where(x => x.SourceId == source.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.RevisionId, revision.Id), token);
            CurrentVulnerabilityPage changedActivation = await currentQuery.GetAsync(owner, 2, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot, rankingVersion: ranked.RankingVersion);
            Assert.IsTrue(changedActivation.RankingChanged);
            finding = finding with { ActivationVersion = await db.IntelligenceActivations.AsNoTracking().Where(x => x.SourceId == source.Id).Select(x => x.Version).SingleAsync(token) };
            ranked = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot);
            CurrentVulnerabilityPage downgraded = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, includeRisk: false);
            Assert.AreEqual("Unavailable", downgraded.EpssStatus);
            Assert.IsTrue(downgraded.Items.All(x => x.EpssProbability is null && x.KnownExploited is null));
            CurrentVulnerabilityPage changedMode = await currentQuery.GetAsync(owner, 2, TimeSpan.FromHours(1), token, rankingVersion: ranked.RankingVersion, includeRisk: false);
            Assert.IsTrue(changedMode.RankingChanged);
            await db.IntelligenceSources.Where(x => x.Id == epssSource.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.Enabled, false), token);
            CurrentVulnerabilityPage changedPage = await currentQuery.GetAsync(owner, 2, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot, rankingVersion: ranked.RankingVersion);
            Assert.IsTrue(changedPage.RankingChanged);
            Assert.IsEmpty(changedPage.Items);
            CurrentVulnerabilityPage withoutEpss = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, kevSnapshot: kevSnapshot);
            Assert.AreEqual("Unavailable", withoutEpss.EpssStatus);
            Assert.IsTrue(withoutEpss.Items.All(x => x.EpssProbability is null));
            Assert.AreEqual((int)LinuxFindingReason.NoAdvisoryEvidence, current.CoverageGaps.Single().Reason);
            Assert.AreEqual("1.0-1", current.CoverageGaps.Single().BinaryVersion);
            CurrentVulnerabilityPage? unranked = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token);
            Assert.IsEmpty((await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, gapPage: 2, rankingVersion: unranked.RankingVersion)).CoverageGaps!);
            await Assert.ThrowsAsync<ArgumentException>(() => currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, gapPage: 0));
            db.VulnerabilityUnknownPackages.AddRange(Enumerable.Range(0, 51).Select(i => new Vigiloom.Security.Domain.Vulnerabilities.VulnerabilityUnknownPackage
                { RunId = coverage.RunId, PackageKey = $"gap-{i:D2}", Reason = (int)LinuxFindingReason.NoAdvisoryEvidence }));
            await db.SaveChangesAsync(token); db.ChangeTracker.Clear();
            CurrentVulnerabilityPage? gapFirst = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token);
            Assert.HasCount(50, gapFirst.CoverageGaps!);
            Assert.IsTrue(gapFirst.GapsHaveMore);
            CurrentVulnerabilityPage? gapSecond = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, gapPage: 2, rankingVersion: gapFirst.RankingVersion);
            Assert.HasCount(2, gapSecond.CoverageGaps!);
            Assert.IsFalse(gapSecond.GapsHaveMore);
            Assert.IsEmpty(gapFirst.CoverageGaps!.Select(x => x.PackageKey).Intersect(gapSecond.CoverageGaps!.Select(x => x.PackageKey)));
            await db.VulnerabilityUnknownPackages.Where(x => x.RunId == coverage.RunId && x.PackageKey.StartsWith("gap-")).ExecuteDeleteAsync(token);
            CurrentVulnerabilityPage filtered = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, "OPENSSL", 0);
            Assert.HasCount(1, filtered.Items);
            Assert.AreEqual("openssl:amd64", filtered.Items[0].PackageKey);
            Assert.IsEmpty((await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, "%", null)).Items);
            await Assert.ThrowsAsync<ArgumentException>(() => currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token, null, 9));
            LinuxReassessment reassessment = new(new Factory(options), new OwnerResolver(owner), new OwnerFence(true), TimeProvider.System, NullLogger<LinuxReassessment>.Instance);
            int existingRunCount = await db.VulnerabilityRuns.CountAsync(token);
            await reassessment.RunAsync(token);
            Assert.AreEqual(existingRunCount, await db.VulnerabilityRuns.CountAsync(token));
            CurrentVulnerabilityPage farPage = await currentQuery.GetAsync(owner, 5000, TimeSpan.FromHours(1), token, rankingVersion: gapFirst.RankingVersion);
            Assert.IsEmpty(farPage.Items);
            await using (SecurityAnalysisDbContext lockDb = new(options))
            await using (IDbContextTransaction lockTransaction = await lockDb.Database.BeginTransactionAsync(IsolationLevel.Serializable, token))
            using (CancellationTokenSource queryStop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                await lockDb.IntelligenceSources.FromSql($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {source.Id}").SingleAsync(token);
                Task<CurrentVulnerabilityPage> blockedQuery = currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), queryStop.Token);
                List<Exception> failures = new();
                try
                {
                    await Task.Delay(150, token);
                    Assert.IsFalse(blockedQuery.IsCompleted);
                    await lockTransaction.CommitAsync(token);
                    Assert.AreEqual(VulnerabilityCoverageStatus.Current, (await blockedQuery).Status);
                }
                catch (Exception error) { failures.Add(error); }
                finally
                {
                    try { await queryStop.CancelAsync(); } catch (Exception error) { failures.Add(error); }
                    try { await lockTransaction.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
                    try { await blockedQuery; } catch (OperationCanceledException) { } catch (Exception error) { failures.Add(error); }
                }
                if (failures.Count > 0) throw new AggregateException(failures);
            }
            LinuxPackageFinding firstFinding = finding.Findings!.First(x => x.AdvisoryId is not null);
            List<LinuxPackageFinding> largeBatch = Enumerable.Range(0, 129).Select(i => firstFinding with { AdvisoryId = $"UBUNTU-CVE-2025-{i:D4}" }).ToList();
            largeBatch.Add(largeBatch[0]);
            await Assert.ThrowsAsync<InvalidDataException>(() => assessmentWriter.WriteAsync(owner,
                finding with { RunId = Guid.CreateVersion7(), Findings = largeBatch }, TimeSpan.FromHours(1), token));
            Assert.AreEqual(2, await db.VulnerabilityFindings.CountAsync(token));
            Assert.AreEqual(4, await db.VulnerabilityEvaluations.CountAsync(token));
            largeBatch.RemoveAt(largeBatch.Count - 1);
            LinuxPackageAssessment bulk = finding with { RunId = Guid.CreateVersion7(), Findings = largeBatch };
            Assert.AreEqual(LinuxWriteResult.Written, await assessmentWriter.WriteAsync(owner, bulk, TimeSpan.FromHours(1), token));
            LinuxPackageAssessment bulkAgain = bulk with { RunId = Guid.CreateVersion7() };
            Assert.AreEqual(LinuxWriteResult.Written, await assessmentWriter.WriteAsync(owner, bulkAgain, TimeSpan.FromHours(1), token));
            Assert.AreEqual(130, await db.VulnerabilityFindings.CountAsync(token));
            Assert.AreEqual(262, await db.VulnerabilityEvaluations.CountAsync(token));
            LinuxPackageAssessment empty = finding with { RunId = Guid.CreateVersion7(), Findings = [] };
            Assert.AreEqual(LinuxWriteResult.Written, await assessmentWriter.WriteAsync(owner, empty, TimeSpan.FromHours(1), token));
            Assert.AreEqual(LinuxWriteResult.AlreadyWritten, await assessmentWriter.WriteAsync(owner, empty, TimeSpan.FromHours(1), token));
            MutableClock expiringClock = new(DateTimeOffset.UtcNow);
            LinuxAssessmentWriter expiringWriter = new(new Factory(options), new ExpiringOwnerFence(expiringClock), expiringClock);
            LinuxPackageAssessment expiring = finding with { RunId = Guid.CreateVersion7() };
            Assert.AreEqual(LinuxWriteResult.Changed, await expiringWriter.WriteAsync(owner, expiring, TimeSpan.FromHours(1), token));
            Assert.IsFalse(await db.VulnerabilityRuns.AnyAsync(x => x.RunId == expiring.RunId, token));
            Assert.AreEqual(262, await db.VulnerabilityEvaluations.CountAsync(token));
            await using (SecurityAnalysisDbContext fenceDb = new(options))
            await using (IDbContextTransaction transaction = await fenceDb.Database.BeginTransactionAsync(IsolationLevel.Serializable, token))
            {
                Assert.IsTrue(await LinuxAssessmentFence.LockCurrentAsync(fenceDb, new OwnerFence(true), owner, finding, TimeProvider.System, TimeSpan.FromHours(1), token));
                Assert.IsFalse(await LinuxAssessmentFence.LockCurrentAsync(fenceDb, new OwnerFence(false), owner, finding, TimeProvider.System, TimeSpan.FromHours(1), token));
                MutableClock clock = new(now);
                Assert.IsFalse(await LinuxAssessmentFence.LockCurrentAsync(fenceDb, new AdvancingOwnerFence(clock, TimeSpan.FromHours(2)), owner,
                    finding, clock, TimeSpan.FromHours(1), token));
                await transaction.CommitAsync(token);
            }
            InventoryEntry changedPackage = result.Packages!.Single(x => x.Key == "openssl:amd64") with { Version = "2.0-1", SourcePackageVersion = "2.0-1" };
            await Publish(InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion, changedPackage, 2);
            InventoryOwner secondOwner = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            await Publish(InventorySource.HostSystem, InventoryChunkCodec.SchemaVersion,
                new InventoryEntry("host", "host2", "6.8", "x64", OperatingSystem: "Linux", ProcessArchitecture: "x64",
                    Runtime: ".NET 10", AvailableProcessorCount: 2, OperatingSystemFamily: "Linux", DistributionId: "ubuntu", DistributionVersion: "24.04"), target: secondOwner);
            await Publish(InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion, changedPackage, target: secondOwner);
            LinuxReassessment isolated = new(new Factory(options), new FailingOwnerResolver(owner.DeviceId, secondOwner), new OwnerFence(true),
                TimeProvider.System, NullLogger<LinuxReassessment>.Instance);
            await isolated.RunAsync(token);
            Assert.IsTrue(await db.VulnerabilityCoverage.AnyAsync(x => x.DeviceId == secondOwner.DeviceId, token));
            await reassessment.RunAsync(token);
            CurrentVulnerabilityPage refreshed = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token);
            Assert.AreEqual(VulnerabilityCoverageStatus.Current, refreshed.Status);
            Assert.AreEqual((int)MatchState.Fixed, refreshed.Items.Single().State);
            await Publish(InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion,
                changedPackage with { Version = "1.2-1", SourcePackageVersion = "1.2-1" }, 3);
            await reassessment.RunAsync(token);
            CurrentVulnerabilityPage reappeared = await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token);
            Assert.AreEqual((int)MatchState.Affected, reappeared.Items.Single().State);
            Assert.AreEqual(openssl.Id, reappeared.Items.Single().Id);
            VulnerabilityHistoryPage? timeline = await new VulnerabilityHistory(new Factory(options)).GetAsync(owner.DeviceId, openssl.Id,
                now.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1), null, token);
            Assert.IsNotNull(timeline);
            Assert.AreEqual((int)MatchState.Affected, timeline.Items[0].State);
            Assert.AreEqual((int)MatchState.Fixed, timeline.Items[1].State);
            Assert.Contains(x => x.State == (int)MatchState.Affected, timeline.Items.Skip(2));
            int afterRefreshCount = await db.VulnerabilityEvaluations.CountAsync(token);
            IntelligenceRevision newer = new()
            { SourceId = source.Id, UpstreamVersion = "newer", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = Enumerable.Repeat((byte)9, 32).ToArray(), Artifact = [2], SchemaVersion = UbuntuRevisionStage.SchemaVersion,
                MappingVersion = UbuntuRevisionStage.MappingVersion, LicenseEvidence = UbuntuRevisionStage.LicenseEvidence, RecordCount = 1, Normalized = true };
            db.IntelligenceRevisions.Add(newer);
            await db.SaveChangesAsync(token);
            await db.IntelligenceSources.Where(x => x.Id == source.Id).ExecuteUpdateAsync(x => x
                .SetProperty(s => s.LastObservedRevisionId, newer.Id).SetProperty(s => s.LastSuccessfulCheckAt, DateTimeOffset.UtcNow), token);
            Assert.AreEqual(VulnerabilityCoverageStatus.Stale, (await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token)).Status);
            Assert.AreEqual(LinuxEvaluationStatus.SourceUnavailable, (await evaluation.EvaluateAsync(owner, TimeSpan.FromHours(1), token)).Status);
            Assert.AreEqual(LinuxWriteResult.Changed, await assessmentWriter.WriteAsync(owner, finding with { RunId = Guid.CreateVersion7() }, TimeSpan.FromHours(1), token));
            await db.IntelligenceSources.Where(x => x.Id == source.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.Enabled, false), token);
            Assert.AreEqual(VulnerabilityCoverageStatus.Stale, (await currentQuery.GetAsync(owner, 1, TimeSpan.FromHours(1), token)).Status);
            Assert.AreEqual(LinuxWriteResult.Changed, await assessmentWriter.WriteAsync(owner, finding with { RunId = Guid.CreateVersion7() }, TimeSpan.FromHours(1), token));
            Assert.AreEqual(afterRefreshCount, await db.VulnerabilityEvaluations.CountAsync(token));
            Assert.AreEqual(LinuxEvaluationStatus.SourceUnavailable,
                (await evaluation.EvaluateAsync(owner, TimeSpan.FromHours(1), token)).Status);
            await using (SecurityAnalysisDbContext fenceDb = new(options))
            await using (IDbContextTransaction transaction = await fenceDb.Database.BeginTransactionAsync(IsolationLevel.Serializable, token))
            {
                Assert.IsFalse(await LinuxAssessmentFence.LockCurrentAsync(fenceDb, new OwnerFence(true), owner, finding, TimeProvider.System, TimeSpan.FromHours(1), token));
                await transaction.CommitAsync(token);
            }
            Assert.AreEqual(LinuxInventoryStatus.Stale, (await LinuxInventory.LoadAsync(db, owner, now.AddHours(2), TimeSpan.FromHours(1), token)).Status);
            Assert.AreEqual(LinuxInventoryStatus.Missing, (await LinuxInventory.LoadAsync(db, owner with { DeviceGeneration = 2 }, now, TimeSpan.FromHours(1), token)).Status);
            InventoryEntry package = result.Packages!.Single(x => x.Key == "openssl:amd64");
            await Publish(InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion, package, 4, InventoryOutcome.Partial);
            Assert.AreEqual(LinuxInventoryStatus.Incomplete, (await LinuxInventory.LoadAsync(db, owner, now, TimeSpan.FromHours(1), token)).Status);
            await Publish(InventorySource.LinuxDpkg, InventoryChunkCodec.DpkgSourceSchemaVersion, package, 5);
            await db.InventoryChunks.Where(x => x.AgentId == owner.AgentId && x.Source == InventorySource.LinuxDpkg)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.Payload, [1]), token);
            Assert.AreEqual(LinuxInventoryStatus.Invalid, (await LinuxInventory.LoadAsync(db, owner, now, TimeSpan.FromHours(1), token)).Status);
            await db.Database.ExecuteSqlRawAsync("DROP TABLE [security].[EpssScores]", token);
            VulnerabilityMonitoring monitoring = new(new Factory(options), new DeviceSource(owner), new OwnerResolver(owner), TimeProvider.System,
                new KevCatalog(new Factory(options), TimeProvider.System), NullLogger<VulnerabilityMonitoring>.Instance);
            CurrentVulnerabilityPage? afterRiskFailure = await monitoring.GetCurrentAsync(owner.DeviceId, 1, null, null, token);
            Assert.IsNotNull(afterRiskFailure);
            Assert.AreEqual("Unavailable", afterRiskFailure.EpssStatus);
            Assert.IsTrue(afterRiskFailure.Items.All(x => x.EpssProbability is null && x.KnownExploited is null));
            await Publish(InventorySource.HostSystem, InventoryChunkCodec.SchemaVersion,
                new InventoryEntry("host", "host", "6.1", "x64", OperatingSystem: "Linux", ProcessArchitecture: "x64",
                    Runtime: ".NET 10", AvailableProcessorCount: 2, OperatingSystemFamily: "Linux", DistributionId: "alpine", DistributionVersion: "3.21"), 2);
            CurrentVulnerabilityPage? unsupported = await monitoring.GetCurrentAsync(owner.DeviceId, 1, null, null, token);
            Assert.AreEqual(VulnerabilityCoverageStatus.Unsupported, unsupported!.Status);
            Assert.IsEmpty(unsupported.Items);

            async Task Publish(InventorySource source, int schema, InventoryEntry item, long generation = 1, InventoryOutcome outcome = InventoryOutcome.Complete, InventoryEntry? secondItem = null, InventoryEntry? thirdItem = null, InventoryOwner? target = null)
            {
                InventoryEntry[] items = (secondItem, thirdItem) switch { (not null, not null) => [item, secondItem, thirdItem],
                    (not null, null) => [item, secondItem], _ => [item] };
                (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items);
                InventoryChunk chunk = new(schema, Guid.CreateVersion7(), now, Guid.CreateVersion7(), generation, source, now,
                    outcome, 0, 1, items.Length, measured.Bytes, InventoryDigest.Combine([measured.Digest]), items);
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                InventoryStaging.Result? staged = await InventoryStaging.StoreAsync(db, target ?? owner, chunk, now, token);
                Assert.AreEqual(InventoryStaging.Disposition.Ready, staged.Disposition);
                await InventoryPublication.FinishAsync(db, staged.State!, staged.Snapshot!, now, token);
                await transaction.CommitAsync(token);
                db.ChangeTracker.Clear();
            }
        }, context.CancellationToken);

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }

    private sealed class OwnerFence(bool current) : IAgentOwnerVerifier
    {
        public Task<bool> IsCurrentAsync(InventoryOwner owner, CancellationToken token) => Task.FromResult(current);
    }

    private sealed class OwnerResolver(InventoryOwner owner) : IAgentOwnerResolver
    {
        public Task<InventoryOwner?> ResolveAsync(Guid deviceId, CancellationToken token) => Task.FromResult<InventoryOwner?>(deviceId == owner.DeviceId ? owner : null);
    }

    private sealed class DeviceSource(InventoryOwner owner) : IDeviceAgentSource
    {
        public Task<DeviceAgentState?> GetAsync(Guid deviceId, CancellationToken token) =>
            Task.FromResult<DeviceAgentState?>(deviceId == owner.DeviceId ? new(owner.DeviceId, owner.DeviceGeneration, true) : null);
    }

    private sealed class QueryExpiryClock(DateTimeOffset start) : TimeProvider
    {
        private int calls;
        public override DateTimeOffset GetUtcNow() => Interlocked.Increment(ref calls) >= 3 ? start.AddDays(4) : start;
    }

    private sealed class FailingOwnerResolver(Guid failingDevice, InventoryOwner other) : IAgentOwnerResolver
    {
        public Task<InventoryOwner?> ResolveAsync(Guid deviceId, CancellationToken token) => deviceId == failingDevice
            ? throw new InvalidDataException("Synthetic device failure.") : Task.FromResult<InventoryOwner?>(deviceId == other.DeviceId ? other : null);
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AdvancingOwnerFence(MutableClock clock, TimeSpan elapsed) : IAgentOwnerVerifier
    {
        public Task<bool> IsCurrentAsync(InventoryOwner owner, CancellationToken token)
        {
            clock.Now += elapsed;
            return Task.FromResult(true);
        }
    }

    private sealed class ExpiringOwnerFence(MutableClock clock) : IAgentOwnerVerifier
    {
        private int calls;
        public Task<bool> IsCurrentAsync(InventoryOwner owner, CancellationToken token)
        {
            if (++calls == 2) clock.Now += TimeSpan.FromHours(2);
            return Task.FromResult(true);
        }
    }
}
