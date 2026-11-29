extern alias ResourcesHost;
extern alias HostMonitoring;
extern alias OperationsHost;

using System.Net;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Authentication;
using HostMonitoring::Vigiloom.HostMonitoring.Application;
using OperationsHost::Vigiloom.Operations.Persistence;
using ResourcesHost::Vigiloom.Resources.Application.AgentIdentity;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;
using ResourcesHost::Vigiloom.Resources.AgentPackages;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DistributedAgentSiteTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorInstallsAndRetriesWithoutDuplicatingTheDevice() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDatabase, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDatabase, middleToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDatabase, token) =>
        {
            using var key = RSA.Create(2048);
            var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback);
            certificateRequest.CertificateExtensions.Add(names.Build());
            certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            using var releases = new HttpClient();
            using var site = await DistributedAgentSite.StartAsync(resourcesDatabase.ConnectionString, hostDatabase.ConnectionString,
                operationsDatabase.ConnectionString, certificate, new AgentTransportGate(), new PackageLibraryTransport(Path.Combine(Path.GetTempPath(), "unused-test-cache")),
                new GitHubAgentReleases(releases), token);
            using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, peer, chain, errors) =>
                Vigiloom.BuildingBlocks.Networking.ServerConnection.AcceptCertificate(this, peer, chain, errors) }) { BaseAddress = site.GatewayAddress };
            var input = new AgentInstallationRequest("test-admin", "test-password", null, "install test", "127.0.0.1", Guid.CreateVersion7(), RandomNumberGenerator.GetBytes(32));
            using var denied = await client.PostAsJsonAsync("/api/v1/agent/install", input with { UserName = "test-reader" }, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using var first = await client.PostAsJsonAsync("/api/v1/agent/install", input, token);
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            var created = await first.Content.ReadFromJsonAsync<AgentInstallationResponse>(cancellationToken: token);
            Assert.IsNotNull(created);
            using var retry = await client.PostAsJsonAsync("/api/v1/agent/install", input, token);
            Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
            var repeated = await retry.Content.ReadFromJsonAsync<AgentInstallationResponse>(cancellationToken: token);
            Assert.AreEqual(created, repeated);
            await using var db = await site.Resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await db.Devices.CountAsync(token));
            Assert.AreEqual(created.DeviceId, (await db.Devices.SingleAsync(token)).Id);
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Vigiloom.slnx"))) root = root.Parent;
            Assert.IsNotNull(root);
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var agentDll = Path.Combine(root.FullName, "src", "Agent", "Vigiloom.Agent", "bin", configuration, "net10.0", "Vigiloom.Agent.dll");
            var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(agentDll); start.ArgumentList.Add("install-register"); start.ArgumentList.Add(site.GatewayAddress.ToString());
            using var process = Process.Start(start);
            Assert.IsNotNull(process);
            await process.StandardInput.WriteLineAsync("test-admin");
            await process.StandardInput.WriteLineAsync("test-password");
            process.StandardInput.Close();
            var outputTask = process.StandardOutput.ReadToEndAsync(token);
            var errorTask = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            var output = await outputTask;
            var error = await errorTask;
            Assert.AreEqual(0, process.ExitCode, error);
            var parts = output.Trim().Split(' ', 2);
            Assert.HasCount(2, parts);
            Assert.IsTrue(Guid.TryParse(parts[0], out var installedDevice));
            Assert.IsTrue(parts[1].StartsWith("vle_", StringComparison.Ordinal));
            Assert.IsTrue(await db.Devices.AnyAsync(device => device.Id == installedDevice, token));
            var stateDirectory = Path.Combine(Path.GetTempPath(), "vigiloom-install-identity-" + Guid.CreateVersion7().ToString("N"));
            try
            {
                var agentId = await new IdentityClient(client).EnrollAsync(new IdentityVault(stateDirectory), site.GatewayAddress, parts[1], token);
                Assert.AreEqual(7, agentId.Version);
            }
            finally { if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, recursive: true); }
        }, middleToken), outerToken), context.CancellationToken);

    [TestMethod]
    public Task AgentEnrollmentAndSettingsCrossRealServices() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDatabase, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDatabase, middleToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDatabase, token) =>
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            using var releases = new HttpClient();
            var gate = new AgentTransportGate();
            gate.Allow();
            using var site = await DistributedAgentSite.StartAsync(resourcesDatabase.ConnectionString, hostDatabase.ConnectionString,
                operationsDatabase.ConnectionString, certificate, gate,
                new PackageLibraryTransport(Path.Combine(AppContext.BaseDirectory, "unused-test-cache")), new GitHubAgentReleases(releases), token);
            var device = new Device("test", "127.0.0.1", true, DateTimeOffset.UtcNow);
            await using (var db = await site.Resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
            {
                db.Devices.Add(device);
                await db.SaveChangesAsync(token);
            }
            await using var scope = site.Resources.Services.CreateAsyncScope();
            var issued = await scope.ServiceProvider.GetRequiredService<AgentRegistration>().IssueAsync(device.Id, Guid.CreateVersion7(), token);
            Assert.AreEqual(AgentRegistrationStatus.Success, issued.Status);
            bool sawNameMismatch = false;
            bool AcceptServer(HttpRequestMessage _, X509Certificate2? peer, X509Chain? chain, SslPolicyErrors errors)
            {
                if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) sawNameMismatch = true;
                if (peer is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
                using var custom = new X509Chain();
                custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                custom.ChainPolicy.CustomTrustStore.Add(certificate);
                custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                return custom.Build(peer);
            }
            using (var untrusted = new HttpClient(new HttpClientHandler { UseProxy = false }))
                await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.GetAsync(new Uri(site.GatewayAddress, "/health/live"), token));
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = AcceptServer })
            { BaseAddress = site.GatewayAddress };
            var wrongName = new UriBuilder(site.GatewayAddress) { Host = "localhost" }.Uri;
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri(wrongName, "/health/live"), token));
            Assert.IsTrue(sawNameMismatch);
            var statePath = Path.Combine(AppContext.BaseDirectory, $"agent-session-{Guid.CreateVersion7():N}");
            try
            {
                var vault = new IdentityVault(statePath);
                var agentId = await new IdentityClient(client).EnrollAsync(vault, site.GatewayAddress, issued.Secret!, token);
                await using (var session = vault.Acquire())
                {
                    var identity = await session.ReadAsync(token);
                    Assert.IsNotNull(identity);
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"vla_{agentId:D}.{identity.MachineSecret}");
                }
                using (var transport = new DropFirstSessionResponse(new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = AcceptServer }))
                using (var heartbeatHttp = new HttpClient(transport))
                {
                    var heartbeat = new AgentHeartbeatClient(heartbeatHttp);
                    Assert.AreEqual(HeartbeatResult.Accepted, await heartbeat.SendAsync(vault, site.GatewayAddress, token));
                    Assert.IsTrue(transport.Dropped);
                    var firstSession = await client.GetFromJsonAsync<AgentQueueSession>("/api/v1/agent/queue-session", token);
                    Assert.IsNotNull(firstSession?.Epoch);
                    Assert.AreEqual(HeartbeatResult.Accepted, await heartbeat.SendAsync(vault, site.GatewayAddress, token));
                    var retried = await client.GetFromJsonAsync<AgentQueueSession>("/api/v1/agent/queue-session", token);
                    Assert.AreEqual(firstSession.Epoch, retried!.Epoch);
                    var owner = new AgentSettingsOwner(agentId, site.GatewayAddress.AbsoluteUri, vault.StateDirectory);
                    await using var ledger = await MetricLossLedger.StartAsync(vault, owner, token);
                    await ledger.RecordAsync(1, 2, 7, token);
                    var loss = await ledger.ReadAsync(token);
                    Assert.AreEqual(HeartbeatResult.Accepted, await heartbeat.SendAsync(vault, site.GatewayAddress, null, null, ledger.WriterId, token));
                    await using var hostDb = await site.Host.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>().CreateDbContextAsync(token);
                    var status = await hostDb.AgentStatuses.SingleAsync(x => x.Id == agentId, token);
                    Assert.AreEqual(firstSession.Epoch, status.QueueReportEpoch);
                    Assert.AreEqual(loss.LedgerId, status.MetricLossLedgerId);
                    Assert.AreEqual(7L, status.MetricLossRecords);
                    await ledger.CompleteAsync(token);
                }
                ulong total;
                if (OperatingSystem.IsWindows()) total = Vigiloom.Agent.Platforms.Windows.Metrics.MemoryReader.Read().TotalBytes;
                else if (OperatingSystem.IsLinux()) total = (await Vigiloom.Agent.Platforms.Linux.Metrics.MemoryReader.ReadAsync(token))!.Value.TotalBytes;
                else throw new PlatformNotSupportedException();
                Assert.IsGreaterThan(0UL, total);
                var metricTime = DateTimeOffset.UtcNow;
                var metric = new AgentMetricPoint(Guid.CreateVersion7(), metricTime, AgentMetricKind.MemoryTotalBytes, "test.host.memory", null, total);
                var metricBatch = new AgentMetricBatch(2, Guid.CreateVersion7(), metricTime, [metric]);
                var queue = new DurableBatchQueue(vault, agentId);
                Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueAsync(metricBatch.BatchId, metricTime, 1, AgentMetricBatchCodec.Serialize(metricBatch), token));
                Assert.AreEqual(BatchSendResult.Delivered, (await new AgentBatchClient(client, TimeProvider.System).SendNextAsync(vault, site.GatewayAddress, token)).Status);
                Assert.IsNull(await queue.PeekAsync(token));
                using (var metricClient = site.Host.CreateClient())
                {
                    var from = Uri.EscapeDataString(metricTime.AddMinutes(-1).ToString("O"));
                    var until = Uri.EscapeDataString(metricTime.AddMinutes(1).ToString("O"));
                    var history = await metricClient.GetFromJsonAsync<HostMetricPage>($"/internal/v1/devices/{device.Id:D}/host-metrics?from={from}&until={until}", token);
                    Assert.IsNotNull(history);
                    Assert.AreEqual((double)total, history.Items.Single(x => x.Kind == AgentMetricKind.MemoryTotalBytes).Value);
                }
                await using (var db = await site.Host.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>().CreateDbContextAsync(token))
                    await db.Database.ExecuteSqlRawAsync("DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'); UPDATE [agent].[ReplayPolicies] SET [Phase] = 2, [FreshInstallation] = 1, [ActivatedAt] = DATEADD(hour, -1, @now), [EnforcedAt] = DATEADD(hour, -1, @now) WHERE [Scope] = 1", token);
                var expiredAt = DateTimeOffset.UtcNow.AddDays(-2);
                var expired = new AgentBatch(1, Guid.CreateVersion7(), expiredAt,
                    [new AgentRuntimeMessage(Guid.CreateVersion7(), AgentBatchCodec.RuntimeKind, DateTimeOffset.UtcNow, "test", "X64", ".NET 10")]);
                var expiredPayload = AgentBatchCodec.Serialize(expired);
                Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueAsync(expired.BatchId, expiredAt, 1, expiredPayload, token));
                using (var capture = new CaptureBatchStatus(new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = AcceptServer }))
                using (var replayClient = new HttpClient(capture))
                {
                    Assert.AreEqual(BatchSendResult.Rejected, (await new AgentBatchClient(replayClient, TimeProvider.System).SendNextAsync(vault, site.GatewayAddress, token)).Status);
                    Assert.AreEqual(HttpStatusCode.Gone, capture.Status);
                }
                Assert.AreEqual(1L, (await queue.GetStatusAsync(token)).QuarantinedBatches);
                await using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(statePath, "transport.db"), Pooling = false }.ToString()))
                {
                    await sqlite.OpenAsync(token);
                    await using var command = sqlite.CreateCommand();
                    command.CommandText = "SELECT payload, rejection FROM batches WHERE batch_id = $id";
                    command.Parameters.AddWithValue("$id", expired.BatchId.ToString("D"));
                    await using var row = await command.ExecuteReaderAsync(token);
                    Assert.IsTrue(await row.ReadAsync(token));
                    CollectionAssert.AreEqual(expiredPayload, (byte[])row[0]);
                    Assert.AreEqual((int)QueueRejection.Expired, row.GetInt32(1));
                }
                using var settings = await client.GetAsync("/api/v1/agent/settings", token);
                Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode);
                using var logs = await client.GetAsync("/api/v1/agent/log-settings", token);
                Assert.AreEqual(HttpStatusCode.OK, logs.StatusCode);
                Assert.IsEmpty((await logs.Content.ReadFromJsonAsync<AgentLogSettingsSnapshot>(cancellationToken: token))!.Sources);
                using var host = site.Host.CreateClient();
                var createSource = new HostLogSourceCreateCommand(new(AgentLogSourceKind.TextFile, "test", "/var/log/test", true, AgentTextLogMode.SingleLine), Guid.CreateVersion7());
                using var created = await host.PostAsJsonAsync($"/internal/v1/devices/{device.Id:D}/log-sources", createSource, token);
                Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
                var source = (await created.Content.ReadFromJsonAsync<HostLogConfigurationResult>(cancellationToken: token))!.Source!;
                using var changedLogs = await client.GetAsync("/api/v1/agent/log-settings", token);
                Assert.AreEqual(source.Settings.SourceId, Assert.ContainsSingle((await changedLogs.Content.ReadFromJsonAsync<AgentLogSettingsSnapshot>(cancellationToken: token))!.Sources).SourceId);
                var now = DateTimeOffset.UtcNow;
                var batch = new AgentLogBatch(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
                    source.Settings.SourceId, AgentLogSourceKind.TextFile, "test", 1,
                    [new AgentLogRecord(Guid.CreateVersion7(), now, "test record", null, null, null, null, null)]);
                using var content = new ByteArrayContent(AgentLogBatchCodec.Serialize(batch));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var received = await client.PostAsync("/api/v1/agent/batches", content, token);
                Assert.AreEqual(HttpStatusCode.NoContent, received.StatusCode);
                await using var logDb = await site.Operations.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token);
                Assert.IsTrue(await logDb.HostLogs.AnyAsync(x => x.AgentId == agentId && x.BatchId == batch.BatchId && x.Content == "test record", token));
            }
            finally
            {
                var prefix = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!Path.GetFullPath(statePath).StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("Test cleanup path escaped its designated root.");
                if (Directory.Exists(statePath)) Directory.Delete(statePath, recursive: true);
            }
        }, middleToken), outerToken), context.CancellationToken);

    private sealed class DropFirstSessionResponse(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public bool Dropped { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!Dropped && request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/v1/agent/queue-session" && response.IsSuccessStatusCode)
            {
                Dropped = true;
                response.Dispose();
                throw new HttpRequestException("Simulated connection loss after the queue session committed.");
            }
            return response;
        }
    }

    private sealed class CaptureBatchStatus(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public HttpStatusCode? Status { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (request.RequestUri?.AbsolutePath == "/api/v1/agent/batches") Status = response.StatusCode;
            return response;
        }
    }
}
