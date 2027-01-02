using System.Formats.Tar;
using System.IO.Compression;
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
using Vigiloom.Contracts.Devices;
using Vigiloom.Resources.Application;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class PackageCatalogTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("install-register")]
    [DataRow("install-prepare install-complete")]
    public async Task InstallerCanBeDownloadedOfflineAndRemoved(string command)
    {
        string path = Path.Combine(Path.GetTempPath(), "vigiloom-installer-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            byte[] contents = Encoding.UTF8.GetBytes("agent package");
            string sha = Convert.ToHexStringLower(SHA256.HashData(contents));
            ReleaseHandler? source = new(contents, sha) { Command = command };
            using HttpClient client = new(source) { BaseAddress = new Uri("https://api.github.com/") };
            IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vigiloom:AgentPackages:CachePath"] = path }).Build();
            AgentInstallerStore store = new(configuration, new GitHubAgentReleases(client),
                new DependencyCache(configuration, source, Microsoft.Extensions.Logging.Abstractions.NullLogger<DependencyCache>.Instance));
            store.Remove("1.2.3", "win-x64");
            Assert.IsTrue(await store.CacheAsync("1.2.3", "win-x64", TestContext.CancellationToken));
            Assert.Contains("/files/Sysmon.zip", source.Requests);
            Assert.Contains("/vc14/vc_redist.x64.exe", source.Requests);
            Assert.Contains("/VirusTotal/yara/releases/download/v4.6.0/yara-4.6.0-2443-win64.zip", source.Requests);
            source.Offline = true;
            await using (Stream? stream = await store.OpenAsync("1.2.3", "win-x64", TestContext.CancellationToken))
            {
                Assert.IsNotNull(stream);
                using MemoryStream copy = new();
                await stream.CopyToAsync(copy, TestContext.CancellationToken);
                Assert.AreSequenceEqual(contents, copy.ToArray());
            }
            store.Remove("1.2.3", "win-x64");
            Assert.IsNull(await store.OpenAsync("1.2.3", "win-x64", TestContext.CancellationToken));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    public Task FleetSelectionPagesAndChecksEachAssignment() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            IServiceCollection services = new ServiceCollection().AddDbContextFactory<ResourcesDbContext>(options =>
                options.UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")));
            await using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<ResourcesDbContext> contexts = provider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Group group = new("Lab", now);
            await using (SchedulingDbContext scheduling = new(new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options))
                await scheduling.Database.MigrateAsync(token);
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Groups.Add(group);
                for (int j = 0; j < 28; j++)
                {
                    Device device = new($"Lab-{j}", $"lab-{j}.example", true, now.AddSeconds(-j));
                    db.Devices.Add(device);
                    db.Agents.Add(new RegisteredAgent { Id = Guid.CreateVersion7(), DeviceId = device.Id, Verifier = new byte[32], CreatedAt = now.AddSeconds(-j) });
                    if (j != 27) db.DeviceGroups.Add(new DeviceGroup(group.Id, device.Id));
                }
                await db.SaveChangesAsync(token);
            }
            string path = Path.Combine(AppContext.BaseDirectory, "fleet-" + Guid.CreateVersion7().ToString("N"));
            try
            {
                byte[] contents = Encoding.UTF8.GetBytes("agent package");
                ReleaseHandler source = new(contents, Convert.ToHexStringLower(SHA256.HashData(contents)));
                using HttpClient client = new(source) { BaseAddress = new Uri("https://api.github.com/") };
                PackageLibraryTransport files = new(path);
                PackageCatalog catalog = new(contexts, new GitHubAgentReleases(client), files, new PackageUsage());
                Assert.IsTrue(await catalog.DownloadAsync("1.2.3", "win-x64", token));
                ResourceWork work = new(new EventOutbox(new OutboxWriter([new TestEventOutboxHandler()])));
                AgentAssignments assignments = new(contexts, files, work, TimeProvider.System, new HostVersion());
                FleetQuery query = new(false, 0, group.Id, "Lab", "win-", "1.0.0", AgentConnectionState.Online);
                FleetPage first = await assignments.ReadFleetAsync(query, token);
                Assert.HasCount(25, first.Rows);
                Assert.AreEqual(25, first.NextOffset);
                FleetPage last = await assignments.ReadFleetAsync(query with { Offset = first.NextOffset!.Value }, token);
                Assert.HasCount(2, last.Rows);
                Assert.IsNull(last.NextOffset);
                Assert.HasCount(27, first.Rows.Concat(last.Rows).Select(x => x.AgentId).Distinct());
                Assert.IsEmpty((await assignments.ReadFleetAsync(query with { Platform = "linux-" }, token)).Rows);
                Guid package = first.Packages.Single().Id;
                FleetCommand command = new(Guid.CreateVersion7(), [new(first.Rows[0].AgentId, package, ""),
                    new(first.Rows[1].AgentId, package, "invalid"), new(last.Rows[0].AgentId, package, "")]);
                FleetOutcome[] results = await assignments.AssignFleetAsync(command, token);
                Assert.AreEqual(2, results.Count(x => x.Result == VersionAssignmentResult.Saved));
                Assert.AreEqual(VersionAssignmentResult.Conflict, results[1].Result);
                Assert.IsTrue((await assignments.AssignFleetAsync(command, token)).All(x => x.Result == VersionAssignmentResult.Conflict));
                FleetPage history = await assignments.ReadFleetAsync(new(true, 0), token);
                Assert.HasCount(2, history.Rows);
                Assert.IsTrue(history.Rows.All(x => x.Target == "1.2.3" && x.Current));
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        }, TestContext.CancellationToken);

    [TestMethod]
    public async Task LegacyInstallerIsNotOfferedAsAutomaticRegistration()
    {
        string path = Path.Combine(Path.GetTempPath(), "vigiloom-installer-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            byte[] contents = Encoding.UTF8.GetBytes("legacy package");
            ReleaseHandler source = new(contents, Convert.ToHexStringLower(SHA256.HashData(contents))) { SupportsRegistration = false };
            using HttpClient client = new(source) { BaseAddress = new Uri("https://api.github.com/") };
            IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vigiloom:AgentPackages:CachePath"] = path }).Build();
            AgentInstallerStore store = new(configuration, new GitHubAgentReleases(client),
                new DependencyCache(configuration, source, Microsoft.Extensions.Logging.Abstractions.NullLogger<DependencyCache>.Instance));
            Assert.IsFalse(await store.CacheAsync("1.2.3", "win-x64", TestContext.CancellationToken));
            Assert.IsFalse(store.IsCached("1.2.3", "win-x64"));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [TestMethod]
    [DataRow("win-x64")]
    [DataRow("linux-x64-compat")]
    public Task ImportsOneInstallerAndServesTheOriginalUpdateOffline(string rid) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using TempFolder folder = new();
            bool windows = rid.StartsWith("win-", StringComparison.Ordinal);
            string extension = windows ? ".exe" : "";
            using MemoryStream payload = new();
            using (ZipArchive zip = new(payload, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (Stream agent = zip.CreateEntry("Vigiloom.Agent" + extension).Open()) agent.WriteByte(1);
                using (Stream updater = zip.CreateEntry("updater/Vigiloom.Updater" + extension).Open()) updater.WriteByte(2);
            }
            byte[] update = payload.ToArray();
            byte[] contents = Bundle(rid, update);
            string hash = Convert.ToHexStringLower(SHA256.HashData(contents));
            ReleaseHandler source = new(contents, hash) { BundleRid = rid };
            using HttpClient client = new(source) { BaseAddress = new Uri("https://api.github.com/") };
            GitHubAgentReleases releases = new(client);
            IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Vigiloom:AgentPackages:CachePath"] = folder.Path }).Build();
            AgentInstallerStore installers = new(configuration, releases,
                new DependencyCache(configuration, source, Microsoft.Extensions.Logging.Abstractions.NullLogger<DependencyCache>.Instance));
            IServiceCollection services = new ServiceCollection().AddDbContextFactory<ResourcesDbContext>(options =>
                options.UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")));
            await using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<ResourcesDbContext> contexts = provider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            PackageLibraryTransport files = new(folder.Path);
            PackageCatalog catalog = new(contexts, releases, files, new PackageUsage(), installers);
            Assert.IsTrue(await catalog.DownloadAsync("1.2.3", rid, token));
            Assert.IsTrue(await catalog.DownloadAsync("1.2.3", rid, token));
            Assert.ContainsSingle(source.Requests.Where(path => path.EndsWith("/" + GitHubAgentReleases.InstallerName(rid), StringComparison.Ordinal)));
            source.Offline = true;
            AgentPackageView item = (await catalog.GetVersionsAsync(["1.2.3"], token)).Single();
            Assert.IsTrue(item.Cached);
            Assert.AreEqual(hash, item.Installer?.Sha256);
            Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(update)), item.Sha256);
            Assert.AreEqual(update.LongLength, item.Size);
            await using (Stream? archive = await files.OpenCachedAsync(item.Sha256, item.Size, token))
            {
                Assert.IsNotNull(archive);
                using MemoryStream copy = new();
                await archive.CopyToAsync(copy, token);
                Assert.AreSequenceEqual(update, copy.ToArray());
            }
            await using (Stream? installer = await installers.OpenAsync("1.2.3", rid, token))
            {
                Assert.IsNotNull(installer);
                Assert.AreEqual(contents.LongLength, installer.Length);
            }
            Assert.AreEqual(AgentPackageRemovalResult.Removed, await catalog.RemoveAsync(item.Id, token));
            Assert.IsFalse(installers.IsCached("1.2.3", rid));
            Assert.IsNull(await files.OpenCachedAsync(item.Sha256, item.Size, token));
        }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BadInstallerOrInvalidNestedArchiveDoesNotEnterTheCache(bool badHash)
    {
        using TempFolder folder = new();
        const string rid = "linux-x64";
        byte[] contents = Bundle(rid, [1, 2, 3]);
        ReleaseHandler source = new(contents, badHash ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(contents))) { BundleRid = rid };
        using HttpClient client = new(source) { BaseAddress = new Uri("https://api.github.com/") };
        GitHubAgentReleases releases = new(client);
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Vigiloom:AgentPackages:CachePath"] = folder.Path }).Build();
        AgentInstallerStore installers = new(configuration, releases,
            new DependencyCache(configuration, source, Microsoft.Extensions.Logging.Abstractions.NullLogger<DependencyCache>.Instance));
        PackageCatalog catalog = new(null!, releases, new PackageLibraryTransport(folder.Path), new PackageUsage(), installers);
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.DownloadAsync("1.2.3", rid, TestContext.CancellationToken));
        Assert.IsFalse(installers.IsCached("1.2.3", rid));
        Assert.IsEmpty(Directory.EnumerateFiles(folder.Path, "*", SearchOption.AllDirectories).Where(file => !file.EndsWith(".lock", StringComparison.Ordinal)));
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
        internal string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }

    private static byte[] Bundle(string rid, byte[] update)
    {
        using MemoryStream output = new();
        string name = $"agent-{rid}.zip";
        if (rid.StartsWith("win-", StringComparison.Ordinal))
        {
            using ZipArchive archive = new(output, ZipArchiveMode.Create, leaveOpen: true);
            using Stream entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
            entry.Write(update);
        }
        else
        {
            using GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true);
            using TarWriter tar = new(gzip);
            using MemoryStream content = new(update);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./" + name) { DataStream = content });
        }
        return output.ToArray();
    }

    [TestMethod]
    public Task DownloadsAndListsPackageFromResourceDatabase() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "vigiloom-package-" + Guid.CreateVersion7().ToString("N"));
            try
            {
                IServiceCollection services = new ServiceCollection().AddDbContextFactory<ResourcesDbContext>(options =>
                    options.UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")));
                await using ServiceProvider provider = services.BuildServiceProvider();
                IDbContextFactory<ResourcesDbContext> contexts = provider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                byte[] contents = Encoding.UTF8.GetBytes("agent package");
                string sha = Convert.ToHexStringLower(SHA256.HashData(contents));
                ReleaseHandler? source = new(contents, sha);
                using HttpClient client = new(source) { BaseAddress = new Uri("https://api.github.com/") };
                PackageUsage? usage = new() { InUse = true };
                PackageLibraryTransport files = new(path);
                PackageCatalog catalog = new(contexts, new GitHubAgentReleases(client), files, usage);
                List<int> progress = [];
                Assert.IsTrue(await catalog.DownloadAsync("1.2.3", "win-x64", token, (installer, percent) =>
                {
                    Assert.IsFalse(installer);
                    progress.Add(percent);
                    return Task.CompletedTask;
                }));
                Assert.AreEqual(100, progress.Last());
                Assert.IsTrue(await catalog.DownloadAsync("1.2.3", "win-x64", token));
                AgentPackageView item = (await catalog.ListAsync(1, token)).Items.Single();
                Assert.AreEqual("1.2.3", item.Version);
                Assert.AreEqual(sha, item.Sha256);
                Assert.IsTrue(item.Cached);
                Assert.AreEqual(7, item.Id.Version);
                Assert.AreEqual(AgentPackageRemovalResult.InUse, await catalog.RemoveAsync(item.Id, token));
                usage.InUse = false;
                Device device = new("Server", "server.example", true, DateTimeOffset.UtcNow);
                RegisteredAgent agent = new() { Id = Guid.CreateVersion7(), DeviceId = device.Id, Verifier = new byte[32], CreatedAt = DateTimeOffset.UtcNow };
                await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
                {
                    db.Devices.Add(device);
                    db.Agents.Add(agent);
                    db.AgentVersionAssignments.Add(new AgentVersionAssignment { AgentId = agent.Id, PackageId = item.Id,
                        UpdateId = Guid.CreateVersion7(), AssignedBy = Guid.CreateVersion7(), AssignedAt = DateTimeOffset.UtcNow });
                    await db.SaveChangesAsync(token);
                }
                Assert.AreEqual(AgentPackageRemovalResult.InUse, await catalog.RemoveAsync(item.Id, token));
                AgentAssignments assignments = new(contexts, files, null!, TimeProvider.System, new HostVersion());
                AgentPackageAccess access = new(assignments, files, contexts);
                AgentVersionTarget? target = await assignments.GetTargetAsync(agent.Id, token);
                Assert.IsNotNull(target);
                source.Offline = true;
                AgentVersionAssignmentView? view = await assignments.GetAsync(agent.Id, token);
                Assert.AreEqual(target.UpdateId, view?.UpdateId);
                Assert.AreEqual("1.0.0", view?.ReportedVersion);
                Assert.AreEqual("1.2.3", view?.PackageVersion);
                Assert.IsNotNull(await access.ReadManifestAsync(agent.Id, target.ManifestSha256 + ".json", token));
                Assert.IsNull(await access.OpenArchiveAsync(agent.Id, new string('f', 64), token));
                await using (Stream? archive = await access.OpenArchiveAsync(agent.Id, sha, token))
                {
                    Assert.IsNotNull(archive);
                    using MemoryStream copied = new();
                    await archive.CopyToAsync(copied, token);
                    Assert.AreSequenceEqual(contents, copied.ToArray());
                }
                // A second service instance uses its own DI container and the shared cache and database.
                IServiceCollection otherServices = new ServiceCollection().AddDbContextFactory<ResourcesDbContext>(options =>
                    options.UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")));
                await using ServiceProvider otherProvider = otherServices.BuildServiceProvider();
                IDbContextFactory<ResourcesDbContext> otherContexts = otherProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                PackageLibraryTransport otherFiles = new(path);
                AgentAssignments otherAssignments = new(otherContexts, otherFiles, null!, TimeProvider.System, new HostVersion());
                AgentPackageAccess otherAccess = new(otherAssignments, otherFiles, otherContexts);
                Assert.AreSequenceEqual(await access.ReadManifestAsync(agent.Id, target.ManifestSha256 + ".json", token),
                    await otherAccess.ReadManifestAsync(agent.Id, target.ManifestSha256 + ".json", token));
                await using (Stream? archive = await otherAccess.OpenArchiveAsync(agent.Id, sha, token))
                {
                    Assert.IsNotNull(archive);
                    using MemoryStream copied = new();
                    await archive.CopyToAsync(copied, token);
                    Assert.AreSequenceEqual(contents, copied.ToArray());
                }
                await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
                {
                    db.AgentVersionAssignments.Remove(await db.AgentVersionAssignments.SingleAsync(a => a.AgentId == agent.Id, token));
                    await db.SaveChangesAsync(token);
                }
                Assert.AreEqual(AgentPackageRemovalResult.Removed, await catalog.RemoveAsync(item.Id, token));
                Assert.IsNull(await access.OpenArchiveAsync(agent.Id, sha, token));
                Assert.IsNull(await otherAccess.OpenArchiveAsync(agent.Id, sha, token));
                Assert.IsFalse((await catalog.ListAsync(1, token)).Items.Single().Cached);
                await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
                {
                    AgentPackage? oldPackage = await db.AgentPackages.SingleAsync(p => p.Id == item.Id, token);
                    oldPackage.ManifestSha256 = new string('c', 64);
                    await db.SaveChangesAsync(token);
                }
                source.Offline = false;
                Assert.IsTrue(await catalog.DownloadAsync("1.2.3", "win-x64", token));
                Assert.IsTrue((await catalog.ListAsync(1, token)).Items.Single().Cached);
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        }, TestContext.CancellationToken);

    private sealed class ReleaseHandler(byte[] contents, string hash) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        public System.Collections.Concurrent.ConcurrentBag<string> Requests { get; } = [];
        public string? BundleRid { get; init; }
        public bool Offline { get; set; }
        public string Command { get; init; } = "install-register";
        public bool SupportsRegistration { get; set; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsolutePath);
            if (Offline) throw new HttpRequestException("GitHub is unavailable.");
            if (request.RequestUri!.Host == "api.github.com")
            {
                if (request.RequestUri.AbsolutePath.Contains("/contents/", StringComparison.Ordinal))
                {
                    string script = Convert.ToBase64String(Encoding.UTF8.GetBytes(SupportsRegistration ? Command : "legacy installer"));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"encoding\":\"base64\",\"content\":\"{script}\"}}", Encoding.UTF8, "application/json") });
                }
                string json = BundleRid is { } rid
                    ? $$"""{"tag_name":"agent-v1.2.3","assets":[{"name":"{{GitHubAgentReleases.InstallerName(rid)}}","size":{{contents.Length}},"digest":"sha256:{{hash}}"}]}"""
                    : $$"""{"tag_name":"agent-v1.2.3","assets":[{"name":"agent-win-x64.zip","size":{{contents.Length}},"digest":"sha256:{{hash}}"},{"name":"vigiloom-agent-win-x64.zip","size":{{contents.Length}},"digest":"sha256:{{hash}}"}]}""";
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
        public Task<FleetObservations> ReadFleetAsync(FleetLookup lookup, CancellationToken token) =>
            Task.FromResult(new FleetObservations(lookup.Agents.Select(id =>
                new FleetRuntime(id, "1.0.0", "win-x64", AgentCpuFeatures.Standard, DateTimeOffset.UtcNow, 30, 0)).ToArray(), []));

        public Task<AgentVersionObservation?> GetAsync(Guid agentId, CancellationToken token) =>
            Task.FromResult<AgentVersionObservation?>(new("1.0.0", "win-x64", DateTimeOffset.UtcNow, null));
    }
}
