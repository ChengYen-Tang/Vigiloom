extern alias ResourcesHost;
extern alias HostMonitoring;
extern alias SecurityHost;
extern alias OperationsHost;

using ResourcesHost::Vigiloom.Resources.AgentPackages;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using HostMonitoring::Vigiloom.HostMonitoring.Application;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using HostAgentStatus = HostMonitoring::Vigiloom.HostMonitoring.Domain.HostAgentStatus;
using OperationsHost::Vigiloom.Operations.HostLogs;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ResourcesHost::Vigiloom.Resources.Application.AgentIdentity;
using ResourcesHost::Vigiloom.Resources.Application.AgentPackages;
using OperationsHost::Vigiloom.Operations.Persistence;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.UpdateSecurity;
using Vigiloom.Updater.Core.Updates;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[DoNotParallelize]
public sealed class AgentServiceUpdateTests(TestContext context)
{
    [TestMethod]
    [Timeout(1800000, CooperativeCancellation = true)]
    public Task Linux_RetainsBatchAcrossRollbackUpgradeAndDowngrade() => RunScenarioAsync(windows: false);

    [TestMethod]
    [Timeout(1800000, CooperativeCancellation = true)]
    public Task Windows_RetainsBatchAcrossRollbackUpgradeAndDowngrade() => RunScenarioAsync(windows: true);

    private Task RunScenarioAsync(bool windows)
    {
        if (Environment.GetEnvironmentVariable(windows ? "VIGILOOM_WINDOWS_AGENT_TEST" : "VIGILOOM_SYSTEMD_AGENT_TEST") != "1")
            Assert.Inconclusive("This test runs only in its dedicated disposable service runner.");
        if ((windows ? !OperatingSystem.IsWindows() : !OperatingSystem.IsLinux()) || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("The service test requires its dedicated GitHub-hosted runner.");

        return SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDatabase, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDatabase, middleToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDatabase, token) =>
        {
            string workspace = Required("GITHUB_WORKSPACE");
            string prefix = windows ? "VIGILOOM_WINDOWS_" : "VIGILOOM_SYSTEMD_";
            string initial = Required(prefix + "INITIAL_AGENT");
            string updater = Required(prefix + "UPDATER");
            string replacementUpdater = Required(prefix + "REPLACEMENT_UPDATER");
            string archivePath = Required(prefix + "UPDATE_ARCHIVE");
            string initialArchivePath = Required(prefix + "INITIAL_ARCHIVE");
            string rid = windows ? Required("VIGILOOM_WINDOWS_RID") : "linux-x64";
            if (windows && rid is not ("win-x64" or "win-x86"))
                throw new InvalidOperationException("The Windows service test requires a supported runtime identifier.");
            string path = Path.Combine(Required("RUNNER_TEMP"), $"vigiloom-service-{Guid.CreateVersion7():N}");
            Directory.CreateDirectory(path);
            try
            {
                using SignedAgentPackages packages = new(await File.ReadAllBytesAsync(initialArchivePath, token),
                    await File.ReadAllBytesAsync(archivePath, token), rid);
                string output = Path.Combine(path, "output");
                string bundle = Path.Combine(path, "bundle");
                Directory.CreateDirectory(bundle);
                if (windows)
                {
                    await RunAsync("powershell.exe", token, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        Path.Combine(workspace, "packaging/agent/windows/bundle.ps1"), "-AgentPublish", initial, "-UpdaterPublish", updater,
                        "-OutputDirectory", output);
                    ZipFile.ExtractToDirectory(Path.Combine(output, $"vigiloom-agent-{rid}.zip"), bundle);
                    await VerifyWindowsRuntimePreflightAsync(bundle, token);
                }
                else
                {
                    await RunAsync("bash", token, Path.Combine(workspace, "packaging/agent/linux/bundle.sh"), initial, updater, output,
                        Path.Combine(Required("RUNNER_TEMP"), "native", "unpack"));
                    await RunAsync("tar", token, "-xzf", Path.Combine(output, "vigiloom-agent-linux-x64.tar.gz"), "-C", bundle);
                }

                using RSA caKey = RSA.Create(2048);
                CertificateRequest caRequest = new("CN=Vigiloom Systemd Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                using X509Certificate2 ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
                string caPath = Path.Combine(path, "ca.pem");
                await File.WriteAllTextAsync(caPath, ca.ExportCertificatePem(), token);
                string caDerPath = Path.Combine(path, "ca.cer");
                await File.WriteAllBytesAsync(caDerPath, ca.Export(X509ContentType.Cert), token);
                using RSA serverKey = RSA.Create(2048);
                CertificateRequest serverRequest = new("CN=Vigiloom Systemd Test", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                SubjectAlternativeNameBuilder san = new(); san.AddIpAddress(IPAddress.Loopback);
                serverRequest.CertificateExtensions.Add(san.Build());
                serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
                using X509Certificate2 unsigned = serverRequest.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-4), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
                using X509Certificate2 generatedCertificate = unsigned.CopyWithPrivateKey(serverKey);
                byte[] pfx = generatedCertificate.Export(X509ContentType.Pfx);
                using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
                CryptographicOperations.ZeroMemory(pfx);
                AgentTransportGate gate = new();
                using HttpClient publisher = packages.CreateClient();
                PackageLibraryTransport transport = new(Path.Combine(path, "cache"));
                using DistributedAgentSite site = await DistributedAgentSite.StartAsync(resourcesDatabase.ConnectionString, hostDatabase.ConnectionString,
                    operationsDatabase.ConnectionString, certificate, gate, transport, new GitHubAgentReleases(publisher), token);
                IDbContextFactory<ResourcesDbContext> resources = site.Resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                IDbContextFactory<HostMonitoringDbContext> agents = site.Host.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>();
                IDbContextFactory<CentralLogsDbContext> logs = site.Operations.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>();
                using HttpClient hostClient = site.Host.CreateClient();
                Uri server = site.GatewayAddress;
                await using AsyncServiceScope scope = site.Host.Services.CreateAsyncScope();
                await using AsyncServiceScope resourceScope = site.Resources.Services.CreateAsyncScope();
                Guid actor = Guid.CreateVersion7();
                HostAgentConfiguration configuration = scope.ServiceProvider.GetRequiredService<HostAgentConfiguration>();
                AgentSettingsView? configured = await configuration.UpdateAsync(null, new(new(10, 60, 1), ""), actor, token);
                Assert.IsNotNull(configured);
                PackageCatalog library = resourceScope.ServiceProvider.GetRequiredService<PackageCatalog>();
                foreach (string? version in new[] { "1.0.0", "1.1.0", "1.2.0" })
                    Assert.IsTrue(await library.DownloadAsync(version, rid, token));

                string script = Path.Combine(workspace, windows ? "tests/Vigiloom.Web.Tests/Fixtures/windows-service-agent.ps1" : "tests/Vigiloom.Web.Tests/Fixtures/linux-systemd-agent.sh");
                await using ServiceAgentProcess installed = windows
                    ? await ServiceAgentProcess.InstallWindowsAsync(script, bundle, caDerPath, server, "test-admin", "test-password", token)
                    : await ServiceAgentProcess.InstallLinuxAsync(script, bundle, caPath, server, "test-admin", "test-password", token);
                Device device;
                await using (ResourcesDbContext db = await resources.CreateDbContextAsync(token)) device = await db.Devices.SingleAsync(token);
                Guid agentId = await WaitForAgentAsync(agents, device.Id, rid, token);
                if (!windows) await VerifyLinuxInstallationPermissionsAsync(token);
                string updaterState = windows
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VigiloomAgent", "Updater")
                    : "/var/lib/vigiloom/updater";
                string logPath = windows
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VigiloomAgent", "Agent", "cursor-test.log")
                    : "/var/lib/vigiloom/agent/cursor-test.log";
                await AppendLogAsync(windows, logPath, "before-update", token);
                HostLogConfigurationResult logSource = await scope.ServiceProvider.GetRequiredService<HostMonitoringLogConfiguration>().CreateAsync(device.Id,
                    new(AgentLogSourceKind.TextFile, "update-cursor-test", logPath, true, AgentTextLogMode.SingleLine), actor, token);
                Assert.AreEqual(HostLogConfigurationStatus.Success, logSource.Status);
                Assert.IsNotNull(logSource.Source);
                // Exercise the packaged maintenance script under the actual service account.
                // The restart also picks up settings created while enrollment was finishing.
                string alternate = new UriBuilder(server) { Host = "localhost" }.Uri.AbsoluteUri;
                Assert.AreNotEqual(server.AbsoluteUri, alternate);
                if (windows)
                    await RunAsync("powershell.exe", token, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        Path.Combine(bundle, "change-server.ps1"), "-Server", alternate);
                else
                    await RunAsync("sudo", token, "-n", "bash", Path.Combine(bundle, "change-server.sh"), "--server", alternate);
                DateTimeOffset? appliedAt = null;
                await WaitUntilAsync(async () =>
                {
                    await using HostMonitoringDbContext db = await agents.CreateDbContextAsync(token);
                    HostAgentStatus report = await db.AgentStatuses.AsNoTracking().SingleAsync(x => x.Id == agentId, token);
                    if (report.AppliedConfigurationRevision != configured.Effective.Revision || report.ConfigurationAppliedAt is null) return false;
                    appliedAt = report.ConfigurationAppliedAt;
                    return true;
                }, token);
                gate.BlockSettings();
                await WaitForLogEndAsync(hostClient, agents, agentId, device.Id, logSource.Source.Settings, DateTimeOffset.UtcNow, token);
                byte[] blocked = await gate.Blocked.WaitAsync(TimeSpan.FromMinutes(3), token);
                Assert.IsTrue(AgentMetricBatchCodec.TryRead(blocked, out AgentMetricBatch? original));
                Assert.IsNotNull(original);
                string originalUpdater = await ServiceProcessAsync(windows, agent: false, token);
                string originalAgent = await ServiceProcessAsync(windows, agent: true, token);
                Assert.AreNotEqual("0", originalUpdater);
                Assert.AreNotEqual("0", originalAgent);

                AgentAssignments assignments = resourceScope.ServiceProvider.GetRequiredService<AgentAssignments>();
                await SetServiceRunningAsync(windows, running: false, token);
                Assert.AreEqual(originalUpdater, await ServiceProcessAsync(windows, agent: false, token));
                Guid? cancelled = await SetAssignmentAsync(resources, assignments, agentId, "1.0.0", actor, token);
                Assert.IsNotNull(cancelled);
                Assert.IsNull(await SetAssignmentAsync(resources, assignments, agentId, null, actor, token));
                Guid? replaced = await SetAssignmentAsync(resources, assignments, agentId, "1.1.0", actor, token);
                Assert.IsNotNull(replaced);
                Guid? current = await SetAssignmentAsync(resources, assignments, agentId, "1.2.0", actor, token);
                Assert.IsNotNull(current);
                Assert.AreNotEqual(cancelled, replaced);
                Assert.AreNotEqual(replaced, current);
                await SetServiceRunningAsync(windows, running: true, token);
                await WaitForResultAsync(agents, agentId, current.Value, AgentUpdateResultKind.Failed, token, TimeSpan.FromMinutes(7));
                UpdateState? failed = windows
                    ? await new UpdateJournal(updaterState).ReadAsync(token)
                    : System.Text.Json.JsonSerializer.Deserialize<UpdateState>(await RunAsync("sudo", token, "-n", "python3", "-c",
                        "import sqlite3,sys; print(sqlite3.connect(sys.argv[1]).execute('SELECT State FROM UpdateJournal WHERE Id=1').fetchone()[0])",
                        Path.Combine(updaterState, "update.db")));
                Assert.IsNotNull(failed);
                Assert.AreEqual(UpdatePhase.Failed, failed.Phase);
                Assert.IsTrue(Directory.Exists(failed.TargetDirectory));
                Assert.AreEqual(originalUpdater, await ServiceProcessAsync(windows, agent: false, token));
                await AssignAndWaitAsync(resources, agents, assignments, agentId, "1.1.0", AgentUpdateResultKind.Succeeded, actor, token, TimeSpan.FromMinutes(7));
                await WaitUntilAsync(() => Task.FromResult(!Directory.Exists(failed.TargetDirectory)), token);
                await WaitUntilAsync(async () =>
                {
                    await using HostMonitoringDbContext db = await agents.CreateDbContextAsync(token);
                    return await db.AgentStatuses.AnyAsync(x => x.Id == agentId && x.RuntimeVersion == "1.1.0", token);
                }, token);
                await AppendLogAsync(windows, logPath, "after-upgrade", token);
                await WaitForLogEndAsync(hostClient, agents, agentId, device.Id, logSource.Source.Settings, DateTimeOffset.UtcNow, token);
                await AssignAndWaitAsync(resources, agents, assignments, agentId, "1.0.0", AgentUpdateResultKind.Succeeded, actor, token, TimeSpan.FromMinutes(7));
                await WaitUntilAsync(async () =>
                {
                    await using HostMonitoringDbContext db = await agents.CreateDbContextAsync(token);
                    return await db.AgentStatuses.AnyAsync(x => x.Id == agentId && x.RuntimeVersion == "1.0.0", token);
                }, token);
                await AppendLogAsync(windows, logPath, "after-downgrade", token);
                await WaitForLogEndAsync(hostClient, agents, agentId, device.Id, logSource.Source.Settings, DateTimeOffset.UtcNow, token);
                Assert.AreEqual(originalUpdater, await ServiceProcessAsync(windows, agent: false, token),
                    "An Agent rollback or downgrade must not replace the Updater.");
                string installedUpdater = Path.Combine(windows
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VigiloomAgent", "Updater")
                    : "/opt/vigiloom/updater", "Vigiloom.Updater.dll");
                byte[] originalHash = SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(updater, "Vigiloom.Updater.dll"), token));
                byte[] replacementHash = SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(replacementUpdater, "Vigiloom.Updater.dll"), token));
                Assert.IsFalse(originalHash.AsSpan().SequenceEqual(replacementHash), "The test requires different Updater builds.");
                Guid? upgradeId = await SetAssignmentAsync(resources, assignments, agentId, "1.1.0", actor, token);
                Assert.IsNotNull(upgradeId);
                installed.TrackReplacement(upgradeId.Value);
                await WaitForResultAsync(agents, agentId, upgradeId.Value, AgentUpdateResultKind.Succeeded, token, TimeSpan.FromMinutes(7));
                await WaitUntilAsync(async () =>
                {
                    if (!File.Exists(installedUpdater)) return false;
                    try
                    {
                        string statusPath = Path.Combine(updaterState, "updater-replacement.status");
                        string status = windows
                            ? File.Exists(statusPath) ? await File.ReadAllTextAsync(statusPath, token) : ""
                            : await RunAsync("sudo", token, "-n", "sh", "-c", "test ! -f /var/lib/vigiloom/updater/updater-replacement.status || cat /var/lib/vigiloom/updater/updater-replacement.status");
                        if (status.Trim() != $"{upgradeId.Value:N} succeeded") return false;
                        string baseDirectory = Path.GetDirectoryName(Path.GetDirectoryName(installedUpdater))!;
                        if (Directory.Exists(Path.Combine(baseDirectory, "Updater.previous")) || Directory.Exists(Path.Combine(baseDirectory, "Updater.next")) ||
                            Directory.Exists(Path.Combine(baseDirectory, "updater.previous")) || Directory.Exists(Path.Combine(baseDirectory, "updater.next"))) return false;
                        byte[] hash = SHA256.HashData(await File.ReadAllBytesAsync(installedUpdater, token));
                        string replacement = await ServiceProcessAsync(windows, agent: false, token);
                        return hash.AsSpan().SequenceEqual(replacementHash) && replacement != "0" && replacement != originalUpdater;
                    }
                    catch (IOException) { return false; }
                }, token, TimeSpan.FromMinutes(4));
                string upgradedUpdater = await ServiceProcessAsync(windows, agent: false, token);
                DateTimeOffset reportAfterUpdate = DateTimeOffset.UtcNow;
                string? lastObservation = null;
                try
                {
                    await WaitUntilAsync(async () =>
                    {
                        await using HostMonitoringDbContext db = await agents.CreateDbContextAsync(token);
                        var row = await db.AgentStatuses.AsNoTracking().Where(x => x.Id == agentId).Select(x => new
                        {
                            x.LastHeartbeatAt, x.RuntimeVersion, x.RuntimeReportedAt, x.ConfigurationReportedAt,
                            x.AppliedConfigurationRevision, x.ConfigurationAppliedAt, x.ConfigurationFailure
                        }).SingleOrDefaultAsync(token);
                        if (row is null) { lastObservation = "Agent missing"; return false; }
                        lastObservation = $"heartbeat={row.LastHeartbeatAt:O}; runtime={row.RuntimeVersion}; runtimeAt={row.RuntimeReportedAt:O}; " +
                            $"configAt={row.ConfigurationReportedAt:O}; revisionMatches={row.AppliedConfigurationRevision == configured.Effective.Revision}; " +
                            $"appliedAtMatches={row.ConfigurationAppliedAt == appliedAt}; failure={row.ConfigurationFailure}; rejections={gate.SettingsRejections}";
                        return row.ConfigurationReportedAt > reportAfterUpdate && row.AppliedConfigurationRevision == configured.Effective.Revision &&
                            row.ConfigurationAppliedAt == appliedAt && row.ConfigurationFailure == AgentConfigurationFailure.Unavailable;
                    }, token);
                }
                catch (TimeoutException error)
                {
                    throw new TimeoutException("Agent configuration observation did not arrive: " + lastObservation, error);
                }
                Assert.AreEqual(upgradedUpdater, await ServiceProcessAsync(windows, agent: false, token));

                if (!windows) await VerifyLinuxInstallationPermissionsAsync(token);
                await using (HostMonitoringDbContext db = await agents.CreateDbContextAsync(token))
                    Assert.IsFalse(await db.UpdateReceipts.AnyAsync(x => x.AgentId == agentId &&
                        (x.UpdateId == cancelled.Value || x.UpdateId == replaced.Value), token));

                string agentBeforeRepair = await ServiceProcessAsync(windows, agent: true, token);
                Assert.AreNotEqual("0", agentBeforeRepair);
                Assert.AreNotEqual(originalAgent, agentBeforeRepair);
                string replacementOutput = Path.Combine(path, "replacement-output");
                string replacementBundle = Path.Combine(path, "replacement-bundle");
                Directory.CreateDirectory(replacementBundle);
                if (windows)
                {
                    await RunAsync("powershell.exe", token, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        Path.Combine(workspace, "packaging/agent/windows/bundle.ps1"), "-AgentPublish", initial,
                        "-UpdaterPublish", replacementUpdater,
                        "-OutputDirectory", replacementOutput);
                    ZipFile.ExtractToDirectory(Path.Combine(replacementOutput, $"vigiloom-agent-{rid}.zip"), replacementBundle);
                }
                else
                {
                    await RunAsync("bash", token, Path.Combine(workspace, "packaging/agent/linux/bundle.sh"), initial,
                        replacementUpdater, replacementOutput, Path.Combine(Required("RUNNER_TEMP"), "native", "unpack"));
                    await RunAsync("tar", token, "-xzf", Path.Combine(replacementOutput, "vigiloom-agent-linux-x64.tar.gz"), "-C", replacementBundle);
                }
                Assert.AreSequenceEqual(replacementHash, SHA256.HashData(await File.ReadAllBytesAsync(installedUpdater, token)));
                // Repair must work even when the installed Updater executable itself is missing.
                if (windows)
                {
                    await RunAsync("powershell.exe", token, "-NoProfile", "-Command",
                        "Stop-Service -Name 'Vigiloom Updater' -ErrorAction Stop");
                    string executable = Path.ChangeExtension(installedUpdater, ".exe");
                    Assert.IsTrue(File.Exists(executable));
                    // The SCM can report Stopped before Windows releases the executable.
                    for (int attempt = 0; ; attempt++)
                    {
                        try { File.Delete(executable); break; }
                        catch (Exception ex) when (attempt < 20 && ex is UnauthorizedAccessException or IOException)
                        {
                            await Task.Delay(250, token);
                        }
                    }
                    Assert.IsFalse(File.Exists(executable));
                }
                else
                {
                    await RunAsync("sudo", token, "-n", "systemctl", "stop", "vigiloom-updater.service");
                    await RunAsync("sudo", token, "-n", "rm", "--", "/opt/vigiloom/updater/Vigiloom.Updater");
                }
                if (windows)
                    await RunAsync("powershell.exe", token, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        Path.Combine(replacementBundle, "repair-updater.ps1"));
                else
                    await RunAsync("sudo", token, "-n", "bash", Path.Combine(replacementBundle, "repair-updater.sh"));
                string repairedUpdater = await ServiceProcessAsync(windows, agent: false, token);
                Assert.AreNotEqual("0", repairedUpdater);
                Assert.AreNotEqual(upgradedUpdater, repairedUpdater);
                Assert.AreEqual(agentBeforeRepair, await ServiceProcessAsync(windows, agent: true, token));
                Assert.AreSequenceEqual(replacementHash, SHA256.HashData(await File.ReadAllBytesAsync(installedUpdater, token)));

                if (windows)
                {
                    await RunAsync("powershell.exe", token, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(bundle, "remove.ps1"));
                    await WaitUntilAsync(async () => await RunAsync("powershell.exe", token, "-NoProfile", "-Command",
                        "@(Get-Service -Name 'Vigiloom Agent','Vigiloom Updater' -ErrorAction SilentlyContinue).Count") == "0", token);
                }
                else
                {
                    await RunAsync("sudo", token, "-n", "bash", Path.Combine(bundle, "remove.sh"));
                    Assert.IsFalse(File.Exists("/etc/systemd/system/vigiloom-agent.service"));
                    Assert.IsFalse(File.Exists("/etc/systemd/system/vigiloom-updater.service"));
                }
                DateTimeOffset removedAt = DateTimeOffset.UtcNow;
                if (windows)
                    await RunAsync("powershell.exe", token, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(bundle, "restore.ps1"));
                else
                    await RunAsync("sudo", token, "-n", "bash", Path.Combine(bundle, "restore.sh"));
                Assert.AreNotEqual("0", await ServiceProcessAsync(windows, agent: true, token));
                Assert.AreNotEqual("0", await ServiceProcessAsync(windows, agent: false, token));
                await WaitUntilAsync(async () =>
                {
                    await using HostMonitoringDbContext db = await agents.CreateDbContextAsync(token);
                    return await db.AgentStatuses.AnyAsync(x => x.Id == agentId && x.LastHeartbeatAt > removedAt && x.RuntimeVersion == "1.1.0", token);
                }, token);

                gate.Allow();
                byte[] replay = await gate.Retried.WaitAsync(TimeSpan.FromMinutes(3), token);
                Assert.AreSequenceEqual(blocked, replay);
                await WaitUntilAsync(async () =>
                {
                    await using HostMonitoringDbContext db = await agents.CreateDbContextAsync(token);
                    return await db.ReceivedBatches.CountAsync(x => x.AgentId == agentId && x.BatchId == original.BatchId, token) == 1;
                }, token);
                await WaitUntilAsync(async () =>
                {
                    await using CentralLogsDbContext db = await logs.CreateDbContextAsync(token);
                    return await db.HostLogs.CountAsync(x => x.AgentId == agentId && x.SourceId == logSource.Source.Settings.SourceId, token) >= 3;
                }, token);
                Guid[] messageIds;
                await using (CentralLogsDbContext db = await logs.CreateDbContextAsync(token))
                    messageIds = await db.HostLogs.Where(x => x.AgentId == agentId && x.SourceId == logSource.Source.Settings.SourceId)
                        .OrderBy(x => x.RowId).Select(x => x.MessageId).ToArrayAsync(token);
                Assert.HasCount(3, messageIds);
                IReadOnlyList<HostLogEntry> records = await new HostLogReader(logs).ReadAsync(agentId, messageIds, token);
                Dictionary<Guid, HostLogEntry> byId = records.ToDictionary(x => x.MessageId);
                Assert.AreSequenceEqual(new[] { "before-update\n", "after-upgrade\n", "after-downgrade\n" }, messageIds.Select(id => byId[id].Content));
                Assert.IsTrue(records.All(x => x.Gap is null));
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        }, middleToken), outerToken), context.CancellationToken);
    }

    private static async Task<Guid> WaitForAgentAsync(IDbContextFactory<HostMonitoringDbContext> contexts, Guid deviceId, string rid, CancellationToken token)
    {
        Guid agentId = default;
        await WaitUntilAsync(async () =>
        {
            await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
            HostAgentStatus? agent = await db.AgentStatuses.AsNoTracking().SingleOrDefaultAsync(x => x.DeviceId == deviceId, token);
            if (agent?.LastHeartbeatAt is null || agent.RuntimeIdentifier != rid) return false;
            agentId = agent.Id; return true;
        }, token);
        return agentId;
    }

    // Windows can reuse a PID across the multiple service restarts in this scenario.
    private static Task<string> ServiceProcessAsync(bool windows, bool agent, CancellationToken token) => windows
        ? RunAsync("powershell.exe", token, "-NoProfile", "-Command", $$"""
            $ErrorActionPreference = 'Stop'
            $serviceId = (Get-CimInstance Win32_Service -Filter "Name='{{(agent ? "Vigiloom Agent" : "Vigiloom Updater")}}'").ProcessId
            if ($serviceId -eq 0) { return '0' }
            $process = Get-CimInstance Win32_Process -Filter "ProcessId=$serviceId" -Property CreationDate
            if (!$process) { return '0' }
            "$serviceId/$($process.CreationDate.ToUniversalTime().Ticks)"
            """)
        : RunAsync("systemctl", token, "show", agent ? "vigiloom-agent.service" : "vigiloom-updater.service", "--property=MainPID", "--value");

    private static async Task AppendLogAsync(bool windows, string path, string line, CancellationToken token)
    {
        if (windows) await File.AppendAllTextAsync(path, line + "\n", token);
        else await RunAsync("sudo", token, "-n", "sh", "-c", "printf '%s\\n' \"$2\" >> \"$1\" && chmod 0644 \"$1\"", "sh", path, line);
    }

    private static async Task WaitForLogEndAsync(HttpClient host, IDbContextFactory<HostMonitoringDbContext> agents,
        Guid agentId, Guid deviceId, AgentLogSourceSetting source,
        DateTimeOffset after, CancellationToken token)
    {
        string observation = "no report";
        try
        {
            await WaitUntilAsync(async () =>
            {
                using HttpResponseMessage response = await host.GetAsync($"/internal/v1/devices/{deviceId:D}/agent-log-status", token);
                HostLogStatusView? status = response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadFromJsonAsync<HostLogStatusView>(cancellationToken: token);
                AgentLogSourceObservation? match = status?.Report.Sources.FirstOrDefault(x => x.SourceId == source.SourceId);
                observation = $"throttled={status?.Report.Throttled}; state={match?.State}; generationMatches={match?.Generation == source.Generation}; observedAt={match?.ObservedAt:O}; ageSeconds={match?.AgeSeconds}; requiredAfter={after:O}";
                return status?.Report.Throttled == false && match is not null && match.Generation == source.Generation &&
                    match.State == AgentLogSourceState.End && match.ObservedAt >= after;
            }, token);
        }
        catch (TimeoutException error)
        {
            await using HostMonitoringDbContext db = await agents.CreateDbContextAsync(token);
            var row = await db.AgentStatuses.AsNoTracking().Where(x => x.Id == agentId).Select(x => new
            {
                x.LastHeartbeatAt, x.RuntimeVersion, x.RuntimeReportedAt, x.QueueReportEpoch, x.QueueReportSequence,
                x.LogStatusReportEpoch, x.LogStatusReportSequence, x.LogStatusReportedAt
            }).SingleOrDefaultAsync(token);
            throw new TimeoutException($"Agent log source did not reach end: {observation}; heartbeat={row?.LastHeartbeatAt:O}; " +
                $"runtime={row?.RuntimeVersion}; runtimeAt={row?.RuntimeReportedAt:O}; " +
                $"epochsMatch={row?.QueueReportEpoch == row?.LogStatusReportEpoch}; " +
                $"sequencesMatch={row?.QueueReportSequence == row?.LogStatusReportSequence}; logReportedAt={row?.LogStatusReportedAt:O}", error);
        }
    }

    private static Task<string> VerifyLinuxInstallationPermissionsAsync(CancellationToken token) =>
        RunAsync("sudo", token, "-n", "-u", "nobody", "--", "/bin/sh", "-c",
            "test -r \"$1\" && test -x \"$1\" && test ! -w \"$1\" && test -d \"$2\" && test ! -w \"$2\" && test -d \"$3\" && test ! -w \"$3\"",
            "sh", "/opt/vigiloom/agent/current/Vigiloom.Agent", "/opt/vigiloom/agent/current", "/opt/vigiloom/agent");

    private static async Task VerifyWindowsRuntimePreflightAsync(string bundle, CancellationToken token)
    {
        string payload = Directory.GetFiles(bundle, "agent-win-*.zip").Single();
        foreach (string config in new[] { "Vigiloom.Agent.runtimeconfig.json", "updater/Vigiloom.Updater.runtimeconfig.json" })
        {
            string backup = payload + ".original";
            File.Copy(payload, backup);
            try
            {
                using (ZipArchive zip = ZipFile.Open(payload, ZipArchiveMode.Update))
                {
                    ZipArchiveEntry? entry = zip.GetEntry(config);
                    Assert.IsNotNull(entry);
                    entry.Delete();
                    using Stream invalid = zip.CreateEntry(config).Open();
                    invalid.WriteByte((byte)'{');
                }
                InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RunAsync("powershell.exe", token,
                    "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(bundle, "install.ps1")));
                Assert.Contains("The bundled Agent or Updater could not start", error.Message);
            }
            finally { File.Move(backup, payload, overwrite: true); }
        }
    }

    private static async Task SetServiceRunningAsync(bool windows, bool running, CancellationToken token)
    {
        if (windows && OperatingSystem.IsWindows())
        {
            WindowsAgentRuntime runtime = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VigiloomAgent", "Agent"));
            if (running) await runtime.StartAsync(token);
            else await runtime.StopAsync(token);
        }
        else
            await RunAsync("sudo", token, "-n", "systemctl", running ? "start" : "stop", "vigiloom-agent.service");
    }

    private static async Task AssignAndWaitAsync(IDbContextFactory<ResourcesDbContext> resources, IDbContextFactory<HostMonitoringDbContext> contexts,
        AgentAssignments assignments, Guid agentId, string version, AgentUpdateResultKind result, Guid actor, CancellationToken token,
        TimeSpan? timeout = null)
    {
        Guid? updateId = await SetAssignmentAsync(resources, assignments, agentId, version, actor, token);
        Assert.IsNotNull(updateId);
        await WaitForResultAsync(contexts, agentId, updateId.Value, result, token, timeout);
    }

    private static async Task<Guid?> SetAssignmentAsync(IDbContextFactory<ResourcesDbContext> contexts,
        AgentAssignments assignments, Guid agentId, string? version, Guid actor, CancellationToken token)
    {
        Guid? package = null;
        if (version is not null)
        {
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            package = await db.AgentPackages.Where(x => x.Version == version).Select(x => x.Id).SingleAsync(token);
        }
        AgentVersionAssignmentView? current = await assignments.GetAsync(agentId, token);
        Assert.IsNotNull(current);
        Assert.AreEqual(VersionAssignmentResult.Saved, await assignments.SetAsync(agentId, new(package, current.Revision, actor), token));
        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        AgentVersionAssignment assignment = await verify.AgentVersionAssignments.AsNoTracking().SingleAsync(x => x.AgentId == agentId, token);
        Assert.AreEqual(package, assignment.PackageId);
        if (package is null) Assert.IsNull(assignment.UpdateId);
        else Assert.IsNotNull(assignment.UpdateId);
        return assignment.UpdateId;
    }

    private static async Task WaitForResultAsync(IDbContextFactory<HostMonitoringDbContext> contexts,
        Guid agentId, Guid updateId, AgentUpdateResultKind result, CancellationToken token, TimeSpan? timeout) =>
        await WaitUntilAsync(async () =>
        {
            await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
            return await db.UpdateReceipts.AnyAsync(x => x.AgentId == agentId && x.UpdateId == updateId && x.Result == result, token);
        }, token, timeout);

    private static async Task WaitUntilAsync(Func<Task<bool>> check, CancellationToken token, TimeSpan? timeout = null)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < (timeout ?? TimeSpan.FromMinutes(4)))
        {
            if (await check()) return;
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
        throw new TimeoutException("The expected Agent integration event did not arrive.");
    }

    private static async Task<string> RunAsync(string file, CancellationToken token, params string[] arguments)
    {
        ProcessStartInfo start = new(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (OperatingSystem.IsWindows() && file.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)) WindowsPowerShell.Configure(start);
        foreach (string? argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {file}.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        string result = await output;
        string diagnostic = await error;
        if (process.ExitCode != 0) throw new InvalidOperationException($"{file} failed: {result} {diagnostic}");
        return result.Trim();
    }

    private static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"The test requires {name}.");
}
