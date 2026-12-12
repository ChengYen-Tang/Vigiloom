using System.Net;
using System.Data.Common;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Security.Application.Intelligence.SignatureBase;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SignatureRefreshTests(TestContext context)
{
    private const string First = "eb8c53cb08ed103d031fe9c98d1d23e94904839d";

    [TestMethod]
    public Task Refresh_AllowsAnotherSourceToInsertItsFirstRevision() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        RevisionInsertGate pending = new();
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
            .UseSqlServer(database.ConnectionString).Options;
        Factory contexts = new(new DbContextOptionsBuilder<SecurityAnalysisDbContext>(options).AddInterceptors(pending).Options);
        IntelligenceSource signature = new() { Key = "signature-base", Enabled = true };
        IntelligenceSource other = new() { Key = "cisa-kev", Enabled = true };
        await using SecurityAnalysisDbContext writer = new(options);
        writer.IntelligenceSources.AddRange(signature, other);
        await writer.SaveChangesAsync(token);

        using MemoryStream archive = SignatureArchiveTests.Archive(commit: First);
        byte[] bytes = archive.ToArray();
        ClientFactory clients = new(request => request.RequestUri!.Host == "api.github.com"
            ? new(HttpStatusCode.OK) { Content = new StringContent($"{{\"sha\":\"{First}\"}}") }
            : new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        Task<SignatureRefreshResult> refresh = new SignatureRefresh(contexts, clients, TimeProvider.System).RunDueAsync(token);
        Task<int>? insert = null;
        try
        {
            await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            writer.IntelligenceRevisions.Add(new IntelligenceRevision
            {
                SourceId = other.Id, UpstreamVersion = "perf-fixture", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = SHA256.HashData([1]), Artifact = [1], SchemaVersion = "fixture", MappingVersion = "fixture", LicenseEvidence = "fixture"
            });
            long started = Stopwatch.GetTimestamp();
            insert = writer.SaveChangesAsync(token);
            Assert.AreEqual(1, await insert.WaitAsync(TimeSpan.FromSeconds(5), token));
            context.WriteLine($"Independent revision inserted in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms while repository staging was open.");
        }
        finally
        {
            pending.Release.TrySetResult();
            if (insert is not null) await Task.WhenAll(refresh, insert);
            else await refresh;
        }
        Assert.AreEqual(SignatureRefreshResult.Staged, await refresh);
        Assert.AreEqual(2, await writer.IntelligenceRevisions.Select(x => x.SourceId).Distinct().CountAsync(token));
    }, context.CancellationToken);

    [TestMethod]
    public Task Refresh_RestoresPurgedUpstreamRevision() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
        Factory contexts = new(options); TestClock clock = new(DateTimeOffset.UtcNow);
        using MemoryStream archive = SignatureArchiveTests.Archive(commit: First);
        byte[] bytes = archive.ToArray();
        ClientFactory clients = new(request => request.RequestUri!.Host == "api.github.com"
            ? new(HttpStatusCode.OK) { Content = new StringContent($"{{\"sha\":\"{First}\"}}") }
            : new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        SignatureRefresh refresh = new(contexts, clients, clock);
        Assert.AreEqual(SignatureRefreshResult.Staged, await refresh.RunDueAsync(token));
        Guid revisionId;
        await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
        {
            IntelligenceRevision? revision = await db.IntelligenceRevisions.SingleAsync(token); revisionId = revision.Id;
            revision.ContentPurgedAt = clock.GetUtcNow(); revision.Normalized = false;
            await db.IocEntries.ExecuteDeleteAsync(token);
            await db.SignatureFiles.Where(x => x.Path == "yara/example.yar").ExecuteDeleteAsync(token);
            await db.SaveChangesAsync(token);
        }
        clock.Advance(TimeSpan.FromDays(2));
        Assert.AreEqual(SignatureRefreshResult.Staged, await refresh.RunDueAsync(token));
        await using SecurityAnalysisDbContext check = contexts.CreateDbContext();
        IntelligenceRevision restored = await check.IntelligenceRevisions.SingleAsync(token);
        Assert.AreEqual(revisionId, restored.Id); Assert.IsNull(restored.ContentPurgedAt); Assert.IsTrue(restored.Normalized);
        Assert.AreEqual(revisionId, (await check.IntelligenceSources.SingleAsync(token)).LastObservedRevisionId);
        Assert.AreEqual(5, await check.SignatureFiles.CountAsync(token)); Assert.AreEqual(1, await check.IocEntries.CountAsync(token));
    }, context.CancellationToken);

    [TestMethod]
    public Task Evidence_IsBoundedAndChecksEncodingAndIntegrity() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            IntelligenceSource? source = new() { Key = "signature-base", Enabled = true };
            IntelligenceRevision? revision = new()
            { SourceId = source.Id, UpstreamVersion = First, RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = [], SchemaVersion = SignatureRefresh.SchemaVersion, MappingVersion = SignatureRefresh.MappingVersion,
                LicenseEvidence = SignatureRefresh.LicenseEvidence, RecordCount = 1, Normalized = true };
            byte[] bytes = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Repeat("author " + new string('a', 600), 101)));
            SignatureFile? file = new() { RevisionId = revision.Id, Path = "yara/example.yar", Kind = 1, Digest = SHA256.HashData(bytes), Content = bytes };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            { db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision); db.SignatureFiles.Add(file); await db.SaveChangesAsync(token); }
            IntelligenceStatus? status = new(contexts, TimeProvider.System);
            SignatureEvidenceView? evidence = await status.GetSignatureEvidenceAsync(source.Id, revision.Id, file.Path, token);
            Assert.IsNotNull(evidence); Assert.IsTrue(evidence.Truncated); Assert.HasCount(100, evidence.Lines);
            Assert.IsTrue(evidence.Lines[0].Truncated); Assert.AreEqual(512, evidence.Lines[0].Text.Length);
            SignatureEvidenceView? secondPage = await status.GetSignatureEvidenceAsync(source.Id, revision.Id, file.Path, token, page: 2);
            Assert.IsNotNull(secondPage); Assert.HasCount(1, secondPage.Lines); Assert.AreEqual(101, secondPage.Lines[0].Number); Assert.IsFalse(secondPage.Truncated);
            SignatureEvidenceView? context = await status.GetSignatureEvidenceAsync(source.Id, revision.Id, file.Path, token, 51);
            Assert.IsNotNull(context?.Context); Assert.HasCount(21, context.Context);
            Assert.AreEqual(41, context.Context[0].Number); Assert.AreEqual(61, context.Context[^1].Number);
            Assert.IsTrue(context.ContextHasMore);
            SignatureEvidenceView? lastContext = await status.GetSignatureEvidenceAsync(source.Id, revision.Id, file.Path, token, 101);
            Assert.IsNotNull(lastContext?.Context); Assert.AreEqual(101, lastContext.Context[^1].Number); Assert.IsFalse(lastContext.ContextHasMore);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                SignatureFile? saved = await db.SignatureFiles.SingleAsync(token);
                saved.Content = [0xff]; saved.Digest = SHA256.HashData(saved.Content); await db.SaveChangesAsync(token);
            }
            Assert.IsTrue((await status.GetSignatureEvidenceAsync(source.Id, revision.Id, file.Path, token))!.InvalidEncoding);
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                SignatureFile? saved = await db.SignatureFiles.SingleAsync(token);
                saved.Content = [1]; await db.SaveChangesAsync(token);
            }
            Assert.IsFalse((await status.GetSignatureEvidenceAsync(source.Id, revision.Id, file.Path, token))!.IntegrityValid);
        }, context.CancellationToken);

    [TestMethod]
    public Task Refresh_StoresVersionAndPreservesItWhenNewLicenseIsInvalid() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(DateTimeOffset.UtcNow);
            bool invalid = false;
            ClientFactory clients = new(request =>
            {
                if (request.RequestUri!.Host == "api.github.com")
                    return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"sha\":\"{(invalid ? new string('b', 40) : First)}\"}}") };
                using MemoryStream archive = SignatureArchiveTests.Archive(changed: invalid, commit: invalid ? new string('b', 40) : First, yaraBytes: 1_323_582);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive.ToArray()) };
            });
            SignatureRefresh refresh = new(contexts, clients, clock);
            Assert.AreEqual(SignatureRefreshResult.Staged, await refresh.RunDueAsync(token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                IntelligenceRevision revision = await db.IntelligenceRevisions.SingleAsync(token);
                Assert.AreEqual(5, revision.RecordCount);
                Assert.AreEqual(5, await db.SignatureFiles.CountAsync(token));
                Assert.AreEqual(1, await db.IocEntries.CountAsync(token));
                Assert.AreEqual("invalid-hash", (await db.IocEntries.SingleAsync(token)).Reason);
                Assert.AreEqual(0, await db.IntelligenceActivations.CountAsync(token));
                IntelligenceSource source = await db.IntelligenceSources.SingleAsync(token);
                Assert.IsFalse(await IocSourceEligibility.IsEligibleAsync(db, source.Id, revision.Id, token));
                SignatureFilePage? files = await new IntelligenceStatus(contexts, clock).GetSignatureFilesAsync(source.Id, revision.Id, 1, token);
                Assert.IsNotNull(files);
                Assert.HasCount(5, files.Items);
                Assert.Contains(x => x.Kind == "ioc", files.Items);
                Assert.Contains(x => x.Kind == "yara", files.Items);
                Assert.AreEqual(1_323_582, await db.SignatureFiles.Where(x => x.Path == "yara/example.yar").Select(x => x.Content.Length).SingleAsync(token));
                SignatureEvidenceView? evidence = await new IntelligenceStatus(contexts, clock).GetSignatureEvidenceAsync(source.Id, revision.Id, "yara/example.yar", token);
                Assert.IsNotNull(evidence);
                Assert.IsTrue(evidence.IntegrityValid);
                Assert.HasCount(1, evidence.Lines);
                Assert.Contains("author", evidence.Lines[0].Text);
                Assert.IsNull(await new IntelligenceStatus(contexts, clock).GetSignatureEvidenceAsync(source.Id, revision.Id, "iocs/hash-iocs.txt", token));
                Assert.IsNull(await new IntelligenceStatus(contexts, clock).GetSignatureFilesAsync(Guid.CreateVersion7(), revision.Id, 1, token));
            }
            clock.Advance(TimeSpan.FromDays(2));
            invalid = true;
            Assert.AreEqual(SignatureRefreshResult.Failed, await refresh.RunDueAsync(token));
            await using SecurityAnalysisDbContext final = contexts.CreateDbContext();
            Assert.AreEqual(1, await final.IntelligenceRevisions.CountAsync(token));
            Assert.AreEqual(5, await final.SignatureFiles.CountAsync(token));
            Assert.AreEqual(1, await final.IocEntries.CountAsync(token));
            Assert.AreEqual("Signature-Base license unavailable or changed.", (await final.IntelligenceSources.SingleAsync(token)).LastError);
        }, context.CancellationToken);

    [TestMethod]
    public Task ReviewedIocFiles_CanBeSelectedAndReadWithTransactionalAudit() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(DateTimeOffset.UtcNow);
            IntelligenceSource source = new() { Key = "signature-base", Enabled = true, LastSuccessfulCheckAt = clock.GetUtcNow() };
            byte[] artifact = "reviewed-source"u8.ToArray();
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = First, RetrievedAt = clock.GetUtcNow(),
                Digest = SHA256.HashData(artifact), Artifact = artifact, SchemaVersion = SignatureRefresh.SchemaVersion,
                MappingVersion = SignatureRefresh.MappingVersion, LicenseEvidence = SignatureRefresh.LicenseEvidence, RecordCount = 4, Normalized = true };
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                db.IntelligenceSources.Add(source);
                db.IntelligenceRevisions.Add(revision);
                foreach ((string path, string fixture, int kind, bool compressed) in new[] {
                    ("LICENSE", "LICENSE", 2, false), ("README.md", "README.md", 2, false),
                    (IocSourceEligibility.HashPath, "hash-iocs.txt.gz", 0, true), (IocSourceEligibility.C2Path, "c2-iocs.txt.gz", 0, true) })
                {
                    using Stream input = typeof(SignatureRefreshTests).Assembly.GetManifestResourceStream($"Vigiloom.Security.Tests.Intelligence.Fixtures.SignatureBase.{fixture}")!;
                    using MemoryStream uncompressed = new();
                    if (compressed) { using GZipStream gzip = new(input, CompressionMode.Decompress); await gzip.CopyToAsync(uncompressed, token); }
                    else await input.CopyToAsync(uncompressed, token);
                    byte[] bytes = uncompressed.ToArray();
                    db.SignatureFiles.Add(new SignatureFile { RevisionId = revision.Id, Path = path, Kind = kind, Content = bytes, Digest = SHA256.HashData(bytes) });
                }
                await db.SaveChangesAsync(token);
            }
            Guid actor = Guid.CreateVersion7();
            IntelligencePublication fail = new(contexts, new TestAudit(true), clock);
            await Assert.ThrowsAsync<InvalidOperationException>(() => fail.ActivateAsync(source.Id, revision.Id, null, "", false, actor, token));
            await using (SecurityAnalysisDbContext db = contexts.CreateDbContext())
            {
                Assert.AreEqual(0, await db.IntelligenceActivations.CountAsync(token));
                Assert.AreEqual(0, await db.IntelligenceActivationEvents.CountAsync(token));
            }
            TestAudit audit = new(false);
            IntelligencePublication publication = new(contexts, audit, clock);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(source.Id, revision.Id, null, "", false, actor, token));
            Assert.AreEqual(1, audit.Count);
            IocSource consumer = new(contexts, clock);
            IocSourceSnapshot selection = await consumer.GetActiveAsync(token);
            Assert.AreEqual(IocSourceAvailability.Ready, selection.Availability);
            Assert.IsNotNull(selection.Hashes);
            Assert.IsNotNull(selection.Addresses);
            Assert.AreEqual("c11894bdde311ce0deebcdf29bfa1d6dcad9fc545af2a1fc7dbc748a6b1eabfa", Convert.ToHexStringLower(SHA256.HashData(selection.Hashes.Content)));
            Assert.AreEqual("d7116ac4aa0d7521376a6fd56f05194eacedefac54eefcff7ca49a0db233cc86", Convert.ToHexStringLower(SHA256.HashData(selection.Addresses.Content)));
        }, context.CancellationToken);

    [TestMethod]
    public Task IocSource_AcceptsChangedDataAndRequiresConfirmationForReduction() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(DateTimeOffset.UtcNow);
            IntelligenceSource source = new() { Key = "signature-base", Enabled = true, LastSuccessfulCheckAt = clock.GetUtcNow() };
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            db.IntelligenceSources.Add(source);
            IntelligenceRevision first = AddRevision("first", string.Join('\n', Enumerable.Range(0, 10).Select(x => $"host{x}.example.org")), new string('a', 32));
            IntelligenceRevision ninety = AddRevision("ninety", string.Join('\n', Enumerable.Range(0, 9).Select(x => $"host{x}.example.org")), new string('a', 32));
            IntelligenceRevision reduced = AddRevision("reduced", "# Copyright Example\n" + string.Join('\n', Enumerable.Repeat("new.example.org", 20)));
            IntelligenceRevision compensated = AddRevision("compensated", string.Join('\n', Enumerable.Range(0, 20).Select(x => $"new{x}.example.org")));
            IntelligenceRevision conflicting = AddRevision("conflicting", "# license: other terms\nnew.example.org");
            IntelligenceRevision restricted = AddRevision("restricted", "# For non-commercial use only.\nnew.example.org");
            IntelligenceRevision reserved = AddRevision("reserved", "# Copyright Example. All rights reserved.\nnew.example.org");
            IntelligenceRevision restrictedHash = AddRevision("restricted-hash", "new.example.org", new string('a', 32) + ";Non-commercial use only");
            IntelligenceRevision differentTerms = AddRevision("different-terms", "# GPL-3.0\nnew.example.org");
            IntelligenceRevision empty = AddRevision("empty", "# no indicators");
            await db.SaveChangesAsync(token);
            IntelligencePublication publisher = new(contexts, new TestAudit(false), clock);
            Guid actor = Guid.CreateVersion7();
            Assert.AreEqual(IntelligencePublicationResult.Published, await publisher.ActivateAsync(source.Id, first.Id, null, "", false, actor, token));
            IntelligenceActivation active = await db.IntelligenceActivations.AsNoTracking().SingleAsync(token);
            string? version = Convert.ToBase64String(active.Version);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publisher.ActivateAsync(source.Id, ninety.Id, first.Id, version, false, actor, token));
            version = Convert.ToBase64String((await db.IntelligenceActivations.AsNoTracking().SingleAsync(token)).Version);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publisher.ActivateAsync(source.Id, first.Id, ninety.Id, version, false, actor, token));
            version = Convert.ToBase64String((await db.IntelligenceActivations.AsNoTracking().SingleAsync(token)).Version);
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publisher.ActivateAsync(source.Id, conflicting.Id, first.Id, version, true, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publisher.ActivateAsync(source.Id, restricted.Id, first.Id, version, true, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publisher.ActivateAsync(source.Id, reserved.Id, first.Id, version, true, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publisher.ActivateAsync(source.Id, restrictedHash.Id, first.Id, version, true, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publisher.ActivateAsync(source.Id, differentTerms.Id, first.Id, version, true, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publisher.ActivateAsync(source.Id, empty.Id, first.Id, version, true, actor, token));
            SignatureFile? priorFile = db.SignatureFiles.Local.Single(x => x.RevisionId == first.Id && x.Path == IocSourceEligibility.C2Path);
            byte[] originalContent = priorFile.Content;
            priorFile.Content = [1];
            await db.SaveChangesAsync(token);
            Assert.AreEqual(IntelligencePublicationResult.ConfirmationRequired, await publisher.ActivateAsync(source.Id, compensated.Id, first.Id, version, false, actor, token));
            priorFile.Content = originalContent;
            await db.SaveChangesAsync(token);
            Assert.AreEqual(IntelligencePublicationResult.ConfirmationRequired, await publisher.ActivateAsync(source.Id, compensated.Id, first.Id, version, false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.ConfirmationRequired, await publisher.ActivateAsync(source.Id, reduced.Id, first.Id, version, false, actor, token));
            Assert.AreEqual(IntelligencePublicationResult.Published, await publisher.ActivateAsync(source.Id, reduced.Id, first.Id, version, true, actor, token));
            IocSource catalog = new(contexts, clock);
            IocSourceSnapshot selection = await catalog.GetActiveAsync(token);
            Assert.AreEqual(1, selection.ValidCount);
            Assert.AreEqual(reduced.Id, selection.RevisionId);
            Assert.AreNotEqual(version, selection.ActivationVersion);
            Assert.IsNotNull(selection.Addresses);
            Assert.Contains("new.example.org", Encoding.UTF8.GetString(selection.Addresses.Content));

            IntelligenceRevision AddRevision(string label, string c2, string hashes = "# no hashes")
            {
                byte[] artifact = Encoding.UTF8.GetBytes(label);
                IntelligenceRevision revision = new()
                { SourceId = source.Id, UpstreamVersion = First, RetrievedAt = clock.GetUtcNow(),
                    Digest = SHA256.HashData(artifact), Artifact = artifact, SchemaVersion = SignatureRefresh.SchemaVersion,
                    MappingVersion = SignatureRefresh.MappingVersion, LicenseEvidence = SignatureRefresh.LicenseEvidence, RecordCount = 4, Normalized = true };
                db.IntelligenceRevisions.Add(revision);
                Add("LICENSE", Resource("LICENSE"), 2); Add("README.md", Resource("README.md"), 2);
                Add(IocSourceEligibility.HashPath, Encoding.UTF8.GetBytes(hashes), 0);
                Add(IocSourceEligibility.C2Path, Encoding.UTF8.GetBytes(c2), 0);
                return revision;
                void Add(string path, byte[] bytes, int kind) => db.SignatureFiles.Add(new SignatureFile
                    { RevisionId = revision.Id, Path = path, Kind = kind, Content = bytes, Digest = SHA256.HashData(bytes) });
                static byte[] Resource(string name)
                {
                    using Stream input = typeof(SignatureRefreshTests).Assembly.GetManifestResourceStream($"Vigiloom.Security.Tests.Intelligence.Fixtures.SignatureBase.{name}")!;
                    using MemoryStream output = new(); input.CopyTo(output); return output.ToArray();
                }
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task IocSource_RequiresReviewedFilesAndRejectsNestedTermsOrChangedContent() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            TestClock clock = new(DateTimeOffset.UtcNow);
            ClientFactory clients = new(request =>
            {
                if (request.RequestUri!.Host == "api.github.com") return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"sha\":\"{First}\"}}") };
                using MemoryStream archive = SignatureArchiveTests.Archive(includeC2: true);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive.ToArray()) };
            });
            Assert.AreEqual(SignatureRefreshResult.Staged, await new SignatureRefresh(contexts, clients, clock).RunDueAsync(token));
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            IntelligenceSource? source = await db.IntelligenceSources.SingleAsync(token);
            IntelligenceRevision? revision = await db.IntelligenceRevisions.SingleAsync(token);
            Assert.IsTrue(await IocSourceEligibility.IsEligibleAsync(db, source.Id, revision.Id, token));
            db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = source.Id, RevisionId = revision.Id, ActivatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(token);
            IocSource catalog = new(contexts, clock);
            IocSourceSnapshot selection = await catalog.GetActiveAsync(token);
            Assert.AreEqual(IocSourceAvailability.Ready, selection.Availability);
            IocSourceFile? content = selection.Hashes;
            Assert.IsNotNull(content);
            Assert.IsNotNull(selection.Addresses);
            Assert.AreEqual(IocSourceEligibility.HashPath, content.Path);
            Assert.AreEqual(IocSourceEligibility.C2Path, selection.Addresses.Path);
            Assert.AreSequenceEqual("hash;description"u8.ToArray(), content.Content);
            Assert.AreEqual("DRL-1.1", content.License);
            Assert.AreEqual($"https://github.com/Neo23x0/signature-base/blob/{First}/LICENSE", content.LicenseUrl);
            IIocSource matching = catalog;
            IocSourceSnapshot firstMatch = await matching.GetActiveForMatchingAsync(token);
            Assert.IsNotNull(firstMatch.Matcher);
            Assert.IsNull(firstMatch.Hashes);
            Assert.IsNull(firstMatch.Addresses);
            content.Content[0] ^= 0xff;
            IocSourceSnapshot sameContent = await catalog.GetActiveAsync(token);
            Assert.IsNotNull(sameContent.Hashes);
            Assert.AreSequenceEqual("hash;description"u8.ToArray(), sameContent.Hashes.Content);
            Assert.AreSame(firstMatch.Matcher.Value, (await matching.GetActiveForMatchingAsync(token)).Matcher!.Value);
            SignatureFile? file = await db.SignatureFiles.SingleAsync(x => x.Path == IocSourceEligibility.HashPath, token);
            byte[] original = file.Content;
            byte[] originalDigest = file.Digest;
            file.Content = [1];
            await db.SaveChangesAsync(token);
            Assert.IsFalse(await IocSourceEligibility.IsEligibleAsync(db, source.Id, revision.Id, token));
            IocSourceSnapshot corrupt = await catalog.GetActiveAsync(token);
            Assert.AreEqual(IocSourceAvailability.Unavailable, corrupt.Availability);
            Assert.IsNull(corrupt.Hashes);
            Assert.IsNull(corrupt.Addresses);
            Assert.AreEqual(IocSourceAvailability.Unavailable, (await matching.GetActiveForMatchingAsync(token)).Availability);
            file.Content = Encoding.UTF8.GetBytes(new string('a', 64));
            file.Digest = SHA256.HashData(file.Content);
            await db.SaveChangesAsync(token);
            IocSourceSnapshot changedMatch = await matching.GetActiveForMatchingAsync(token);
            Assert.IsNotNull(changedMatch.Matcher);
            Assert.AreNotSame(firstMatch.Matcher.Value, changedMatch.Matcher.Value);
            Assert.AreEqual(firstMatch.ValidCount + 1, changedMatch.ValidCount);
            file.Content = original;
            file.Digest = originalDigest;
            SignatureFile exception = new()
            { RevisionId = revision.Id, Path = "iocs/LICENSE.extra", Kind = 2,
                Content = [1], Digest = SHA256.HashData([1]) };
            db.SignatureFiles.Add(exception);
            revision.RecordCount++;
            await db.SaveChangesAsync(token);
            Assert.IsFalse(await IocSourceEligibility.IsEligibleAsync(db, source.Id, revision.Id, token));
            db.SignatureFiles.Remove(exception);
            revision.RecordCount--;
            await db.SaveChangesAsync(token);
            Assert.IsTrue(await IocSourceEligibility.IsEligibleAsync(db, source.Id, revision.Id, token));
            IntelligenceRevision revokedDigest = new()
            {
                SourceId = source.Id, UpstreamVersion = revision.UpstreamVersion, RetrievedAt = clock.GetUtcNow(),
                Digest = revision.Digest, Artifact = revision.Artifact, SchemaVersion = revision.SchemaVersion,
                MappingVersion = "signature-base-previous", LicenseEvidence = revision.LicenseEvidence, Normalized = true, Revoked = true
            };
            db.IntelligenceRevisions.Add(revokedDigest);
            await db.SaveChangesAsync(token);
            Assert.AreEqual(IocSourceAvailability.Unavailable, (await catalog.GetActiveAsync(token)).Availability);
            db.IntelligenceRevisions.Remove(revokedDigest);
            revision.Revoked = true;
            await db.SaveChangesAsync(token);
            Assert.AreEqual(IocSourceAvailability.Unavailable, (await catalog.GetActiveAsync(token)).Availability);
            revision.Revoked = false;
            source.Enabled = false;
            await db.SaveChangesAsync(token);
            Assert.AreEqual(IocSourceAvailability.Disabled, (await catalog.GetActiveAsync(token)).Availability);
            source.Enabled = true;
            await db.SaveChangesAsync(token);
            clock.Advance(TimeSpan.FromDays(31));
            IocSourceSnapshot stale = await catalog.GetActiveAsync(token);
            Assert.AreEqual(IocSourceAvailability.Stale, stale.Availability);
            Assert.IsNull(stale.Hashes);
            Assert.IsNull(stale.Addresses);
        }, context.CancellationToken);

    [TestMethod]
    public Task Refresh_RollsBackFilesAlreadySavedWhenArchiveFails() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            ClientFactory clients = new(request =>
            {
                if (request.RequestUri!.Host == "api.github.com")
                    return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"sha\":\"{First}\"}}") };
                using MemoryStream archive = SignatureArchiveTests.Archive(lateInvalidEntry: true);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive.ToArray()) };
            });
            Assert.AreEqual(SignatureRefreshResult.Failed, await new SignatureRefresh(contexts, clients, TimeProvider.System).RunDueAsync(token));
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            Assert.AreEqual(0, await db.IntelligenceRevisions.CountAsync(token));
            Assert.AreEqual(0, await db.SignatureFiles.CountAsync(token));
            Assert.AreEqual(0, await db.IocEntries.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Refresh_RejectsChangedPolicyBeforeSavingDownloadedData() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            ClientFactory clients = new(request =>
            {
                if (request.RequestUri!.Host == "api.github.com")
                    return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"sha\":\"{First}\"}}") };
                using SecurityAnalysisDbContext db = contexts.CreateDbContext();
                db.IntelligenceSources.Single().MaximumRecords = 1;
                db.SaveChanges();
                using MemoryStream archive = SignatureArchiveTests.Archive();
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive.ToArray()) };
            });
            Assert.AreEqual(SignatureRefreshResult.Conflict, await new SignatureRefresh(contexts, clients, TimeProvider.System).RunDueAsync(token));
            await using SecurityAnalysisDbContext final = contexts.CreateDbContext();
            Assert.AreEqual(0, await final.IntelligenceRevisions.CountAsync(token));
            Assert.AreEqual(0, await final.SignatureFiles.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task Refresh_CancellationLeavesNoPartialRevision() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            ClientFactory clients = new(request =>
            {
                if (request.RequestUri!.Host == "api.github.com")
                    return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"sha\":\"{First}\"}}") };
                cancellation.Cancel();
                using MemoryStream archive = SignatureArchiveTests.Archive();
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive.ToArray()) };
            });
            await Assert.ThrowsAsync<OperationCanceledException>(() => new SignatureRefresh(contexts, clients, TimeProvider.System).RunDueAsync(cancellation.Token));
            await using SecurityAnalysisDbContext final = contexts.CreateDbContext();
            Assert.AreEqual(0, await final.IntelligenceRevisions.CountAsync(token));
            Assert.AreEqual(0, await final.IocEntries.CountAsync(token));
            Assert.IsNull((await final.IntelligenceSources.SingleAsync(token)).LastError);
        }, context.CancellationToken);

    [TestMethod]
    public Task Issues_CanPageBeyondFiftyThousandLines() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            IntelligenceSource source = new() { Key = "signature-base", Enabled = true };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = First, RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = [], SchemaVersion = SignatureRefresh.SchemaVersion, MappingVersion = SignatureRefresh.MappingVersion,
                LicenseEvidence = SignatureRefresh.LicenseEvidence, RecordCount = 1, Normalized = true };
            SignatureFile file = new() { RevisionId = revision.Id, Path = "iocs/keywords.txt", Kind = 0, Digest = new byte[32], Content = [1] };
            db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision); db.SignatureFiles.Add(file);
            await db.SaveChangesAsync(token);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO [security].[IocEntries] ([SignatureFileRowId], [LineNumber], [Kind], [Reason])
                SELECT {file.RowId}, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'unsupported', 'unrecognized-ioc-format'
                FROM (SELECT TOP (50001) 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers
                """, token);
            IntelligenceStatus status = new(contexts, TimeProvider.System);
            IocIssuePage? page1000 = await status.GetIocIssuesAsync(source.Id, revision.Id, file.Path, 1000, token);
            IocIssuePage? page1001 = await status.GetIocIssuesAsync(source.Id, revision.Id, file.Path, 1001, token);
            Assert.IsNotNull(page1000); Assert.IsTrue(page1000.HasMore);
            Assert.IsNotNull(page1001); Assert.HasCount(1, page1001.Items); Assert.AreEqual(50001, page1001.Items[0].LineNumber);
            Assert.IsFalse(page1001.HasMore);
        }, context.CancellationToken);

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    { public SecurityAnalysisDbContext CreateDbContext() => new(options); }

    private sealed class RevisionInsertGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [security].[IntelligenceRevisions]", StringComparison.Ordinal))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan value) => now += value;
    }

    private sealed class TestAudit(bool fail) : IOperationAuditWriter<OperationAudit>
    {
        public int Count { get; private set; }
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken)
        {
            if (fail) throw new InvalidOperationException("Injected audit failure");
            Count++;
            return Task.CompletedTask;
        }
    }

    private sealed class ClientFactory(Func<HttpRequestMessage, HttpResponseMessage> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response));
        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
        { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request)); }
    }
}
