using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Vigiloom.Resources.AgentPackages;
using Vigiloom.Resources.Application.AgentPackages;
using Vigiloom.Resources.Persistence;
using Vigiloom.Resources.Domain;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class PackageCatalogTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task InstallerCanBeDownloadedOfflineAndRemoved()
    {
        var path = Path.Combine(Path.GetTempPath(), "vigiloom-installer-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            var contents = Encoding.UTF8.GetBytes("agent package");
            var sha = Convert.ToHexStringLower(SHA256.HashData(contents));
            var source = new ReleaseHandler(contents, sha);
            using var client = new HttpClient(source) { BaseAddress = new Uri("https://api.github.com/") };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vigiloom:AgentPackages:CachePath"] = path }).Build();
            var store = new AgentInstallerStore(configuration, new GitHubAgentReleases(client));
            store.Remove("1.2.3", "win-x64");
            Assert.IsTrue(await store.CacheAsync("1.2.3", "win-x64", TestContext.CancellationToken));
            source.Offline = true;
            await using (var stream = await store.OpenAsync("1.2.3", "win-x64", TestContext.CancellationToken))
            {
                Assert.IsNotNull(stream);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, TestContext.CancellationToken);
                CollectionAssert.AreEqual(contents, copy.ToArray());
            }
            store.Remove("1.2.3", "win-x64");
            Assert.IsNull(await store.OpenAsync("1.2.3", "win-x64", TestContext.CancellationToken));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    public async Task LegacyInstallerIsNotOfferedAsAutomaticRegistration()
    {
        var path = Path.Combine(Path.GetTempPath(), "vigiloom-installer-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            var contents = Encoding.UTF8.GetBytes("legacy package");
            var source = new ReleaseHandler(contents, Convert.ToHexStringLower(SHA256.HashData(contents))) { SupportsRegistration = false };
            using var client = new HttpClient(source) { BaseAddress = new Uri("https://api.github.com/") };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vigiloom:AgentPackages:CachePath"] = path }).Build();
            var store = new AgentInstallerStore(configuration, new GitHubAgentReleases(client));
            Assert.IsFalse(await store.CacheAsync("1.2.3", "win-x64", TestContext.CancellationToken));
            Assert.IsFalse(store.IsCached("1.2.3", "win-x64"));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    public Task DownloadsAndListsPackageFromResourceDatabase() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "vigiloom-package-" + Guid.CreateVersion7().ToString("N"));
            try
            {
                var services = new ServiceCollection().AddDbContextFactory<ResourcesDbContext>(options =>
                    options.UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")));
                await using var provider = services.BuildServiceProvider();
                var contexts = provider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                await using (var db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                var contents = Encoding.UTF8.GetBytes("agent package");
                var sha = Convert.ToHexStringLower(SHA256.HashData(contents));
                var source = new ReleaseHandler(contents, sha);
                using var client = new HttpClient(source) { BaseAddress = new Uri("https://api.github.com/") };
                var usage = new PackageUsage { InUse = true };
                var files = new PackageLibraryTransport(path);
                var catalog = new PackageCatalog(contexts, new GitHubAgentReleases(client), files, usage);
                Assert.IsTrue(await catalog.DownloadAsync("1.2.3", "win-x64", token));
                Assert.IsTrue(await catalog.DownloadAsync("1.2.3", "win-x64", token));
                var item = (await catalog.ListAsync(1, token)).Items.Single();
                Assert.AreEqual("1.2.3", item.Version);
                Assert.AreEqual(sha, item.Sha256);
                Assert.IsTrue(item.Cached);
                Assert.AreEqual(7, item.Id.Version);
                Assert.AreEqual(AgentPackageRemovalResult.InUse, await catalog.RemoveAsync(item.Id, token));
                usage.InUse = false;
                var device = new Device("Server", "server.example", true, DateTimeOffset.UtcNow);
                var agent = new RegisteredAgent { Id = Guid.CreateVersion7(), DeviceId = device.Id, Verifier = new byte[32], CreatedAt = DateTimeOffset.UtcNow };
                await using (var db = await contexts.CreateDbContextAsync(token))
                {
                    db.Devices.Add(device);
                    db.Agents.Add(agent);
                    db.AgentVersionAssignments.Add(new AgentVersionAssignment { AgentId = agent.Id, PackageId = item.Id,
                        UpdateId = Guid.CreateVersion7(), AssignedBy = Guid.CreateVersion7(), AssignedAt = DateTimeOffset.UtcNow });
                    await db.SaveChangesAsync(token);
                }
                Assert.AreEqual(AgentPackageRemovalResult.InUse, await catalog.RemoveAsync(item.Id, token));
                var assignments = new AgentAssignments(contexts, files, null!, TimeProvider.System, new HostVersion());
                var access = new AgentPackageAccess(assignments, files, contexts);
                var target = await assignments.GetTargetAsync(agent.Id, token);
                Assert.IsNotNull(target);
                source.Offline = true;
                var view = await assignments.GetAsync(agent.Id, token);
                Assert.AreEqual("1.0.0", view?.ReportedVersion);
                Assert.AreEqual("1.2.3", view?.PackageVersion);
                Assert.IsNotNull(await access.ReadManifestAsync(agent.Id, target.ManifestSha256 + ".json", token));
                Assert.IsNull(await access.OpenArchiveAsync(agent.Id, new string('f', 64), token));
                await using (var archive = await access.OpenArchiveAsync(agent.Id, sha, token))
                {
                    Assert.IsNotNull(archive);
                    using var copied = new MemoryStream();
                    await archive.CopyToAsync(copied, token);
                    CollectionAssert.AreEqual(contents, copied.ToArray());
                }
                // A second service instance uses its own DI container and the shared cache and database.
                var otherServices = new ServiceCollection().AddDbContextFactory<ResourcesDbContext>(options =>
                    options.UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")));
                await using var otherProvider = otherServices.BuildServiceProvider();
                var otherContexts = otherProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                var otherFiles = new PackageLibraryTransport(path);
                var otherAssignments = new AgentAssignments(otherContexts, otherFiles, null!, TimeProvider.System, new HostVersion());
                var otherAccess = new AgentPackageAccess(otherAssignments, otherFiles, otherContexts);
                CollectionAssert.AreEqual(await access.ReadManifestAsync(agent.Id, target.ManifestSha256 + ".json", token),
                    await otherAccess.ReadManifestAsync(agent.Id, target.ManifestSha256 + ".json", token));
                await using (var archive = await otherAccess.OpenArchiveAsync(agent.Id, sha, token))
                {
                    Assert.IsNotNull(archive);
                    using var copied = new MemoryStream();
                    await archive.CopyToAsync(copied, token);
                    CollectionAssert.AreEqual(contents, copied.ToArray());
                }
                await using (var db = await contexts.CreateDbContextAsync(token))
                {
                    db.AgentVersionAssignments.Remove(await db.AgentVersionAssignments.SingleAsync(a => a.AgentId == agent.Id, token));
                    await db.SaveChangesAsync(token);
                }
                Assert.AreEqual(AgentPackageRemovalResult.Removed, await catalog.RemoveAsync(item.Id, token));
                Assert.IsNull(await access.OpenArchiveAsync(agent.Id, sha, token));
                Assert.IsNull(await otherAccess.OpenArchiveAsync(agent.Id, sha, token));
                Assert.IsFalse((await catalog.ListAsync(1, token)).Items.Single().Cached);
                await using (var db = await contexts.CreateDbContextAsync(token))
                {
                    var oldPackage = await db.AgentPackages.SingleAsync(p => p.Id == item.Id, token);
                    oldPackage.ManifestSha256 = new string('c', 64);
                    await db.SaveChangesAsync(token);
                }
                source.Offline = false;
                Assert.IsTrue(await catalog.DownloadAsync("1.2.3", "win-x64", token));
                Assert.IsTrue((await catalog.ListAsync(1, token)).Items.Single().Cached);
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        }, TestContext.CancellationToken);

    private sealed class ReleaseHandler(byte[] contents, string hash) : HttpMessageHandler
    {
        public bool Offline { get; set; }
        public bool SupportsRegistration { get; set; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Offline) throw new HttpRequestException("GitHub is unavailable.");
            if (request.RequestUri!.Host == "api.github.com")
            {
                if (request.RequestUri.AbsolutePath.Contains("/contents/", StringComparison.Ordinal))
                {
                    var script = Convert.ToBase64String(Encoding.UTF8.GetBytes(SupportsRegistration ? "install-register" : "legacy installer"));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"encoding\":\"base64\",\"content\":\"{script}\"}}", Encoding.UTF8, "application/json") });
                }
                var json = $$"""{"tag_name":"agent-v1.2.3","assets":[{"name":"agent-win-x64.zip","size":{{contents.Length}},"digest":"sha256:{{hash}}"},{"name":"vigiloom-agent-win-x64.zip","size":{{contents.Length}},"digest":"sha256:{{hash}}"}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(contents) });
        }
    }

    private sealed class PackageUsage : IPackageRuntimeUsage
    {
        public bool InUse { get; set; }
        public Task<bool> IsInstalledAsync(string version, string runtimeIdentifier, CancellationToken token) => Task.FromResult(InUse);
    }

    private sealed class HostVersion : IHostAgentVersion
    {
        public Task<AgentVersionObservation?> GetAsync(Guid agentId, CancellationToken token) =>
            Task.FromResult<AgentVersionObservation?>(new("1.0.0", "win-x64", DateTimeOffset.UtcNow, null));
    }
}
