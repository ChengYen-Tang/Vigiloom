using System.Data.Common;
using System.IO.Compression;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Intelligence.Baselines;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Tests.Fixtures;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class BaselineSourceTests(TestContext context)
{
    [TestMethod]
    [DataRow("compliance-as-code-shadow", "shadow-rule.yml.gz", "file_permissions_etc_shadow", "0640-or-stricter")]
    [DataRow("powerstig-network-selection", "windows-2022.xml.gz", "V-254348", "1")]
    public Task ReviewedSource_IsStagedPublishedAndRemainsAvailableAfterFailedRefresh(string key, string file, string expectedId, string expectedValue) =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            BaselineDefinition definition = BaselineDefinitions.Find(key)!;
            ClientFactory client = new(await ReadFixtureAsync(file, token));
            BaselineRefresh refresh = new(contexts, client, TimeProvider.System);
            Assert.AreEqual(BaselineRefreshResult.Staged, await refresh.RunDueAsync(definition.Key, token));
            BaselineSource source = new(contexts, TimeProvider.System);
            Assert.AreEqual(BaselineSourceAvailability.NoActiveRevision, (await source.GetActiveAsync(definition.Key, token)).Availability);
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            Domain.Intelligence.IntelligenceSource? row = await db.IntelligenceSources.SingleAsync(token);
            Domain.Intelligence.IntelligenceRevision revision = await db.IntelligenceRevisions.SingleAsync(token);
            IntelligencePublication publication = new(contexts, new NoopAudit(), TimeProvider.System);
            Assert.AreEqual(IntelligencePublicationResult.Published, await publication.ActivateAsync(row.Id, revision.Id, null, "", false, Guid.CreateVersion7(), token));
            BaselineSourceSnapshot? selected = await source.GetActiveAsync(definition.Key, token);
            Assert.AreEqual(BaselineSourceAvailability.Ready, selected.Availability);
            Assert.AreEqual(revision.Id, selected.RevisionId);
            Assert.AreEqual(expectedId, selected.Check!.Id);
            Assert.AreEqual(expectedValue, selected.Check.Expected);

            row.LastCheckedAt = DateTimeOffset.UtcNow.AddDays(-2);
            await db.SaveChangesAsync(token);
            client.Content = [1, 2, 3];
            Assert.AreEqual(BaselineRefreshResult.Failed, await refresh.RunDueAsync(definition.Key, token));
            Assert.AreEqual(BaselineSourceAvailability.Ready, (await source.GetActiveAsync(definition.Key, token)).Availability);
            Assert.AreEqual(1, await db.IntelligenceRevisions.CountAsync(token));
            IntelligenceSourceView? view = (await new IntelligenceStatus(contexts, TimeProvider.System).GetSourcesAsync(1, token)).Items.Single();
            Assert.IsNotNull(view.LastError);
            Assert.AreEqual("security-configuration-assessment", view.Description!.Category);
        }, context.CancellationToken);

    [TestMethod]
    public Task IndependentSourcesCanStageTheirFirstRevisionsConcurrently() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            const string linux = "compliance-as-code-shadow";
            const string windows = "powerstig-network-selection";
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
                .UseSqlServer(database.ConnectionString).AddInterceptors(new ConcurrentInserts()).Options;
            Factory contexts = new(options);
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            db.IntelligenceSources.AddRange(new Domain.Intelligence.IntelligenceSource { Key = linux, Enabled = true },
                new Domain.Intelligence.IntelligenceSource { Key = windows, Enabled = true });
            await db.SaveChangesAsync(token);

            BaselineRefresh linuxRefresh = new(contexts, new ClientFactory(await ReadFixtureAsync("shadow-rule.yml.gz", token)), TimeProvider.System);
            BaselineRefresh windowsRefresh = new(contexts, new ClientFactory(await ReadFixtureAsync("windows-2022.xml.gz", token)), TimeProvider.System);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            BaselineRefreshResult[] results = await Task.WhenAll(linuxRefresh.RunDueAsync(linux, deadline.Token),
                windowsRefresh.RunDueAsync(windows, deadline.Token));
            Assert.AreSequenceEqual(new[] { BaselineRefreshResult.Staged, BaselineRefreshResult.Staged }, results);
            Assert.AreEqual(2, await db.IntelligenceRevisions.Select(x => x.SourceId).Distinct().CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task ModifiedArtifact_CannotBePublished() =>
        ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory contexts = new(options);
            BaselineDefinition definition = BaselineDefinitions.Find("powerstig-network-selection")!;
            Domain.Intelligence.IntelligenceSource source = new() { Key = definition.Key, Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow };
            Domain.Intelligence.IntelligenceRevision revision = new()
            {
                SourceId = source.Id, UpstreamVersion = definition.Commit, RetrievedAt = DateTimeOffset.UtcNow,
                Artifact = [1], Digest = System.Security.Cryptography.SHA256.HashData([1]), SchemaVersion = BaselineDefinitions.Schema,
                MappingVersion = BaselineDefinitions.Mapping, LicenseEvidence = definition.LicenseEvidence, RecordCount = 1, Normalized = true
            };
            await using SecurityAnalysisDbContext db = contexts.CreateDbContext();
            db.IntelligenceSources.Add(source);
            db.IntelligenceRevisions.Add(revision);
            await db.SaveChangesAsync(token);
            IntelligencePublication publication = new(contexts, new NoopAudit(), TimeProvider.System);
            Assert.AreEqual(IntelligencePublicationResult.Unavailable, await publication.ActivateAsync(source.Id, revision.Id, null, "", false, Guid.CreateVersion7(), token));
        }, context.CancellationToken);

    private static async Task<byte[]> ReadFixtureAsync(string file, CancellationToken token)
    {
        await using Stream? fixture = typeof(BaselineSourceTests).Assembly.GetManifestResourceStream(
            "Vigiloom.Security.Tests.Intelligence.Fixtures.Baseline." + file);
        Assert.IsNotNull(fixture);
        await using GZipStream decompressed = new(fixture, CompressionMode.Decompress);
        using MemoryStream buffer = new();
        await decompressed.CopyToAsync(buffer, token);
        return buffer.ToArray();
    }

    private sealed class ConcurrentInserts : DbCommandInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [security].[IntelligenceRevisions]", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref arrivals) == 2) ready.TrySetResult();
                await ready.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class Factory(DbContextOptions<SecurityAnalysisDbContext> options) : IDbContextFactory<SecurityAnalysisDbContext>
    {
        public SecurityAnalysisDbContext CreateDbContext() => new(options);
    }
    private sealed class ClientFactory(byte[] content) : IHttpClientFactory
    {
        public byte[] Content { get; set; } = content;
        public HttpClient CreateClient(string name) => new(new Handler(this));
    }
    private sealed class Handler(ClientFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(factory.Content) });
    }
    private sealed class NoopAudit : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
