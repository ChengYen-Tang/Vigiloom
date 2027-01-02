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
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Infrastructure.Authentication;
using HostMonitoring::Vigiloom.HostMonitoring.Application;
using OperationsHost::Vigiloom.Operations.HostLogs;
using OperationsHost::Vigiloom.Operations.Persistence;
using ResourcesHost::Vigiloom.Resources.Application.AgentIdentity;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using HostAgentStatus = HostMonitoring::Vigiloom.HostMonitoring.Domain.HostAgentStatus;
using Vigiloom.Testing.SqlServer;
using ResourcesHost::Vigiloom.Resources.AgentPackages;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DistributedAgentSiteTests(TestContext context)
{
    private static async Task VerifyWatchdogAsync(HttpClient client, Guid device, Guid agent, CancellationToken token)
    {
        const string endpoint = "/api/v1/agent/diagnostics";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ServiceSample sample = new(now, AgentCondition.Unknown, 0, null, false, 0, false, false, null);
        WatchdogReport report = new(device, "1.0.0", sample, []);
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(report, System.Text.Json.JsonSerializerOptions.Web))
            {
                Headers = { ContentType = new("application/json") }
            }
        };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        WatchdogResponse? receipt = await response.Content.ReadFromJsonAsync<WatchdogResponse>(token);
        Assert.IsNotNull(receipt);
        Assert.IsNull(receipt.Command);
        Assert.IsFalse(receipt.Unresponsive);
        using HttpResponseMessage denied = await client.PostAsync(
            $"/api/v1/agent-management/diagnostics/{device:D}/{agent:D}/restart", null, token);
        Assert.IsTrue(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, denied.StatusCode.ToString());
    }

    [TestMethod]
    public Task AdministratorInstallsAndRetriesWithoutDuplicatingTheDevice() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDatabase, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDatabase, middleToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDatabase, token) =>
        {
            using RSA key = RSA.Create(2048);
            CertificateRequest certificateRequest = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            SubjectAlternativeNameBuilder names = new(); names.AddIpAddress(IPAddress.Loopback);
            certificateRequest.CertificateExtensions.Add(names.Build());
            certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using X509Certificate2 generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            using HttpClient releases = new();
            using DistributedAgentSite site = await DistributedAgentSite.StartAsync(resourcesDatabase.ConnectionString, hostDatabase.ConnectionString,
                operationsDatabase.ConnectionString, certificate, new AgentTransportGate(), new PackageLibraryTransport(Path.Combine(Path.GetTempPath(), "unused-test-cache")),
                new GitHubAgentReleases(releases), token);
            using HttpClient client = new(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, peer, chain, errors) =>
                Vigiloom.BuildingBlocks.Networking.ServerConnection.AcceptCertificate(this, peer, chain, errors) }) { BaseAddress = site.GatewayAddress };
            AgentInstallationRequest input = new("test-admin", "test-password", null, "install test", "127.0.0.1", Guid.CreateVersion7(), RandomNumberGenerator.GetBytes(32));
            using HttpResponseMessage denied = await client.PostAsJsonAsync("/api/v1/agent/install", input with { UserName = "test-reader" }, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using HttpResponseMessage first = await client.PostAsJsonAsync("/api/v1/agent/install", input, token);
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            AgentInstallationResponse? created = await first.Content.ReadFromJsonAsync<AgentInstallationResponse>(cancellationToken: token);
            Assert.IsNotNull(created);
            using HttpResponseMessage retry = await client.PostAsJsonAsync("/api/v1/agent/install", input, token);
            Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
            AgentInstallationResponse? repeated = await retry.Content.ReadFromJsonAsync<AgentInstallationResponse>(cancellationToken: token);
            Assert.AreEqual(created, repeated);
            await using ResourcesDbContext db = await site.Resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await db.Devices.CountAsync(token));
            Assert.AreEqual(created.DeviceId, (await db.Devices.SingleAsync(token)).Id);
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Vigiloom.slnx"))) root = root.Parent;
            Assert.IsNotNull(root);
            DirectoryInfo outputDirectory = new(AppContext.BaseDirectory);
            string configuration = outputDirectory.Parent!.Name;
            string agentDll = Path.Combine(root.FullName, "src", "Agent", "Vigiloom.Agent", "bin", configuration, outputDirectory.Name, "Vigiloom.Agent.dll");
            ProcessStartInfo start = new("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(agentDll); start.ArgumentList.Add("install-prepare"); start.ArgumentList.Add(site.GatewayAddress.ToString());
            using Process? process = Process.Start(start);
            Assert.IsNotNull(process);
            await process.StandardInput.WriteLineAsync("test-admin");
            await process.StandardInput.WriteLineAsync("test-password");
            process.StandardInput.Close();
            Task<string> outputTask = process.StandardOutput.ReadToEndAsync(token);
            Task<string> errorTask = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            string output = await outputTask;
            string error = await errorTask;
            Assert.AreEqual(0, process.ExitCode, error);
            string ticket = output.Trim();
            using HttpResponseMessage anonymous = await client.GetAsync("/api/v1/agent/dependencies/sysmon.zip", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using HttpRequestMessage invalid = new(HttpMethod.Get, "/api/v1/agent/dependencies/unknown.zip");
            invalid.Headers.Authorization = new("Bearer", ticket);
            using HttpResponseMessage unknown = await client.SendAsync(invalid, token);
            Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
            using HttpRequestMessage forged = new(HttpMethod.Post, "/api/v1/agent/install/complete");
            forged.Headers.Authorization = new("Bearer", "invalid");
            using HttpResponseMessage refused = await client.SendAsync(forged, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.AreEqual(1, await db.Devices.CountAsync(token), "Preparation or a failed download must not register a device.");

            string directory = site.PackageCache.CreateSubdirectory("dependencies").FullName;
            string cached = Path.Combine(directory, "Sysmon.zip");
            using (System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.Open(cached, System.IO.Compression.ZipArchiveMode.Create))
            {
                archive.CreateEntry("Sysmon.exe");
                archive.CreateEntry("sysmon64.exe");
            }
            string destination = Path.Combine(directory, "download.zip");
            await Vigiloom.Updater.Core.Packages.DependencyDownload.FetchAsync(site.GatewayAddress.ToString(), "sysmon.zip", destination, ticket, token);
            Assert.AreSequenceEqual(await File.ReadAllBytesAsync(cached, token), await File.ReadAllBytesAsync(destination, token));
            start.ArgumentList[1] = "install-complete";
            using Process? completion = Process.Start(start);
            Assert.IsNotNull(completion);
            await completion.StandardInput.WriteLineAsync(ticket);
            completion.StandardInput.Close();
            Task<string> completedOutput = completion.StandardOutput.ReadToEndAsync(token);
            Task<string> completedError = completion.StandardError.ReadToEndAsync(token);
            await completion.WaitForExitAsync(token);
            Assert.AreEqual(0, completion.ExitCode, await completedError);
            string[] parts = (await completedOutput).Trim().Split(' ', 2);
            Assert.HasCount(2, parts);
            Assert.IsTrue(Guid.TryParse(parts[0], out Guid installedDevice));
            Assert.IsTrue(parts[1].StartsWith("vle_", StringComparison.Ordinal));
            Assert.IsTrue(await db.Devices.AnyAsync(device => device.Id == installedDevice, token));
            using HttpRequestMessage replay = new(HttpMethod.Post, "/api/v1/agent/install/complete");
            replay.Headers.Authorization = new("Bearer", ticket);
            using HttpResponseMessage confirmation = await client.SendAsync(replay, token);
            Assert.AreEqual(HttpStatusCode.OK, confirmation.StatusCode);
            Assert.AreEqual(2, await db.Devices.CountAsync(token));
            string stateDirectory = Path.Combine(Path.GetTempPath(), "vigiloom-install-identity-" + Guid.CreateVersion7().ToString("N"));
            try
            {
                IdentityVault vault = new(stateDirectory);
                Guid agentId = await new IdentityClient(client).EnrollAsync(vault, site.GatewayAddress, parts[1], token);
                Assert.AreEqual(7, agentId.Version);
                await using IdentityVault.Session session = vault.Acquire();
                IdentityState? identity = await session.ReadAsync(token);
                Assert.IsNotNull(identity);
                string credential = $"vla_{agentId:D}.{identity.MachineSecret}";
                string maintenance = Path.Combine(directory, "maintenance.zip");
                await Vigiloom.Updater.Core.Packages.DependencyDownload.FetchAsync(site.GatewayAddress.ToString(), "sysmon.zip", maintenance, credential, token);
                Assert.AreSequenceEqual(await File.ReadAllBytesAsync(cached, token), await File.ReadAllBytesAsync(maintenance, token));
                using HttpRequestMessage misuse = new(HttpMethod.Post, "/api/v1/agent/install/complete");
                misuse.Headers.Authorization = new("Bearer", credential);
                using HttpResponseMessage rejected = await client.SendAsync(misuse, token);
                Assert.AreEqual(HttpStatusCode.Unauthorized, rejected.StatusCode);
            }
            finally { if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, recursive: true); }
        }, middleToken), outerToken), context.CancellationToken);

    [TestMethod]
    public Task AgentEnrollmentAndSettingsCrossRealServices() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDatabase, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDatabase, middleToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDatabase, token) =>
        {
            using RSA key = RSA.Create(2048);
            CertificateRequest request = new("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            SubjectAlternativeNameBuilder names = new();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
            using X509Certificate2 generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            using HttpClient releases = new();
            AgentTransportGate gate = new();
            gate.Allow();
            using DistributedAgentSite site = await DistributedAgentSite.StartAsync(resourcesDatabase.ConnectionString, hostDatabase.ConnectionString,
                operationsDatabase.ConnectionString, certificate, gate,
                new PackageLibraryTransport(Path.Combine(AppContext.BaseDirectory, "unused-test-cache")), new GitHubAgentReleases(releases), token);
            Device device = new("test", "127.0.0.1", true, DateTimeOffset.UtcNow);
            await using (ResourcesDbContext db = await site.Resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
            {
                db.Devices.Add(device);
                await db.SaveChangesAsync(token);
            }
            await using AsyncServiceScope scope = site.Resources.Services.CreateAsyncScope();
            AgentEnrollmentIssue? issued = await scope.ServiceProvider.GetRequiredService<AgentRegistration>().IssueAsync(device.Id, Guid.CreateVersion7(), token);
            Assert.AreEqual(AgentRegistrationStatus.Success, issued.Status);
            bool sawNameMismatch = false;
            bool AcceptServer(HttpRequestMessage _, X509Certificate2? peer, X509Chain? chain, SslPolicyErrors errors)
            {
                if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) sawNameMismatch = true;
                if (peer is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
                using X509Chain custom = new();
                custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                custom.ChainPolicy.CustomTrustStore.Add(certificate);
                custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                return custom.Build(peer);
            }
            using (HttpClient untrusted = new(new HttpClientHandler { UseProxy = false }))
                await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.GetAsync(new Uri(site.GatewayAddress, "/health/live"), token));
            using HttpClient client = new(new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = AcceptServer })
            { BaseAddress = site.GatewayAddress };
            Uri wrongName = new UriBuilder(site.GatewayAddress) { Host = "localhost" }.Uri;
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri(wrongName, "/health/live"), token));
            Assert.IsTrue(sawNameMismatch);
            string? statePath = Path.Combine(AppContext.BaseDirectory, $"agent-session-{Guid.CreateVersion7():N}");
            try
            {
                IdentityVault vault = new(statePath);
                Guid agentId = await new IdentityClient(client).EnrollAsync(vault, site.GatewayAddress, issued.Secret!, token);
                await using (IdentityVault.Session session = vault.Acquire())
                {
                    IdentityState? identity = await session.ReadAsync(token);
                    Assert.IsNotNull(identity);
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"vla_{agentId:D}.{identity.MachineSecret}");
                }
                await VerifyWatchdogAsync(client, device.Id, agentId, token);
                using (DropFirstSessionResponse transport = new(new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = AcceptServer }))
                using (HttpClient heartbeatHttp = new(transport))
                {
                    AgentHeartbeatClient heartbeat = new(heartbeatHttp);
                    Assert.AreEqual(HeartbeatResult.Accepted, await heartbeat.SendAsync(vault, site.GatewayAddress, token));
                    Assert.IsTrue(transport.Dropped);
                    AgentQueueSession? firstSession = await client.GetFromJsonAsync<AgentQueueSession>("/api/v1/agent/queue-session", token);
                    Assert.IsNotNull(firstSession?.Epoch);
                    Assert.AreEqual(HeartbeatResult.Accepted, await heartbeat.SendAsync(vault, site.GatewayAddress, token));
                    AgentQueueSession? retried = await client.GetFromJsonAsync<AgentQueueSession>("/api/v1/agent/queue-session", token);
                    Assert.AreEqual(firstSession.Epoch, retried!.Epoch);
                    AgentSettingsOwner owner = new(agentId, site.GatewayAddress.AbsoluteUri, vault.StateDirectory);
                    await using MetricLossLedger ledger = await MetricLossLedger.StartAsync(vault, owner, token);
                    await ledger.RecordAsync(1, 2, 7, token);
                    MetricLossSnapshot loss = await ledger.ReadAsync(token);
                    Assert.AreEqual(HeartbeatResult.Accepted, await heartbeat.SendAsync(vault, site.GatewayAddress, null, null, ledger.WriterId, token));
                    await using HostMonitoringDbContext hostDb = await site.Host.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>().CreateDbContextAsync(token);
                    HostAgentStatus status = await hostDb.AgentStatuses.SingleAsync(x => x.Id == agentId, token);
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
                DateTimeOffset metricTime = DateTimeOffset.UtcNow;
                AgentMetricPoint metric = new(Guid.CreateVersion7(), metricTime, AgentMetricKind.MemoryTotalBytes, "test.host.memory", null, total);
                AgentMetricBatch metricBatch = new(2, Guid.CreateVersion7(), metricTime, [metric]);
                DurableBatchQueue queue = new(vault, agentId);
                Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueAsync(metricBatch.BatchId, metricTime, 1, AgentMetricBatchCodec.Serialize(metricBatch), token));
                Assert.AreEqual(BatchSendResult.Delivered, (await new AgentBatchClient(client, TimeProvider.System).SendNextAsync(vault, site.GatewayAddress, token)).Status);
                Assert.IsNull(await queue.PeekAsync(token));
                using (HttpClient metricClient = site.Host.CreateClient())
                {
                    string from = Uri.EscapeDataString(metricTime.AddMinutes(-1).ToString("O"));
                    string until = Uri.EscapeDataString(metricTime.AddMinutes(1).ToString("O"));
                    HostMetricPage? history = await metricClient.GetFromJsonAsync<HostMetricPage>($"/internal/v1/devices/{device.Id:D}/host-metrics?from={from}&until={until}", token);
                    Assert.IsNotNull(history);
                    Assert.AreEqual((double)total, history.Items.Single(x => x.Kind == AgentMetricKind.MemoryTotalBytes).Value);
                }
                await using (HostMonitoringDbContext db = await site.Host.Services.GetRequiredService<IDbContextFactory<HostMonitoringDbContext>>().CreateDbContextAsync(token))
                    await db.Database.ExecuteSqlRawAsync("DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'); UPDATE [agent].[ReplayPolicies] SET [Phase] = 2, [FreshInstallation] = 1, [ActivatedAt] = DATEADD(hour, -1, @now), [EnforcedAt] = DATEADD(hour, -1, @now) WHERE [Scope] = 1", token);
                DateTimeOffset expiredAt = DateTimeOffset.UtcNow.AddDays(-2);
                AgentBatch expired = new(1, Guid.CreateVersion7(), expiredAt,
                    [new AgentRuntimeMessage(Guid.CreateVersion7(), AgentBatchCodec.RuntimeKind, DateTimeOffset.UtcNow, "test", "X64", ".NET 10")]);
                byte[] expiredPayload = AgentBatchCodec.Serialize(expired);
                Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueAsync(expired.BatchId, expiredAt, 1, expiredPayload, token));
                using (CaptureBatchStatus capture = new(new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = AcceptServer }))
                using (HttpClient replayClient = new(capture))
                {
                    Assert.AreEqual(BatchSendResult.Rejected, (await new AgentBatchClient(replayClient, TimeProvider.System).SendNextAsync(vault, site.GatewayAddress, token)).Status);
                    Assert.AreEqual(HttpStatusCode.Gone, capture.Status);
                }
                Assert.AreEqual(1L, (await queue.GetStatusAsync(token)).QuarantinedBatches);
                await using (SqliteConnection sqlite = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(statePath, "transport.db"), Pooling = false }.ToString()))
                {
                    await sqlite.OpenAsync(token);
                    await using SqliteCommand command = sqlite.CreateCommand();
                    command.CommandText = "SELECT payload, rejection FROM batches WHERE batch_id = $id";
                    command.Parameters.AddWithValue("$id", expired.BatchId.ToString("D"));
                    await using SqliteDataReader row = await command.ExecuteReaderAsync(token);
                    Assert.IsTrue(await row.ReadAsync(token));
                    Assert.AreSequenceEqual(expiredPayload, (byte[])row[0]);
                    Assert.AreEqual((int)QueueRejection.Expired, row.GetInt32(1));
                }
                using HttpResponseMessage settings = await client.GetAsync("/api/v1/agent/settings", token);
                Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode);
                using HttpResponseMessage logs = await client.GetAsync("/api/v1/agent/log-settings", token);
                Assert.AreEqual(HttpStatusCode.OK, logs.StatusCode);
                Assert.IsEmpty((await logs.Content.ReadFromJsonAsync<AgentLogSettingsSnapshot>(cancellationToken: token))!.Sources);
                using HttpClient host = site.Host.CreateClient();
                HostLogSourceCreateCommand createSource = new(new(AgentLogSourceKind.TextFile, "test", "/var/log/test", true, AgentTextLogMode.SingleLine), Guid.CreateVersion7());
                using HttpResponseMessage created = await host.PostAsJsonAsync($"/internal/v1/devices/{device.Id:D}/log-sources", createSource, token);
                Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
                HostLogSourceView source = (await created.Content.ReadFromJsonAsync<HostLogConfigurationResult>(cancellationToken: token))!.Source!;
                using HttpResponseMessage changedLogs = await client.GetAsync("/api/v1/agent/log-settings", token);
                Assert.AreEqual(source.Settings.SourceId, Assert.ContainsSingle((await changedLogs.Content.ReadFromJsonAsync<AgentLogSettingsSnapshot>(cancellationToken: token))!.Sources).SourceId);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
                    source.Settings.SourceId, AgentLogSourceKind.TextFile, "test", 1,
                    [new AgentLogRecord(Guid.CreateVersion7(), now, "test record", null, null, null, null, null)]);
                using ByteArrayContent content = new(AgentLogBatchCodec.Serialize(batch));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using HttpResponseMessage received = await client.PostAsync("/api/v1/agent/batches", content, token);
                Assert.AreEqual(HttpStatusCode.NoContent, received.StatusCode);
                IDbContextFactory<CentralLogsDbContext> logsFactory = site.Operations.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>();
                Guid messageId;
                await using (CentralLogsDbContext logDb = await logsFactory.CreateDbContextAsync(token))
                    messageId = await logDb.HostLogs.Where(x => x.AgentId == agentId && x.BatchId == batch.BatchId)
                        .Select(x => x.MessageId).SingleAsync(token);
                Assert.AreEqual(batch.Items[0].MessageId, messageId);
                HostLogEntry entry = Assert.ContainsSingle(await new HostLogReader(logsFactory).ReadAsync(agentId, [messageId], token));
                Assert.AreEqual("test record", entry.Content);
            }
            finally
            {
                string? prefix = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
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
            HttpResponseMessage response = await base.SendAsync(request, token);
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
            HttpResponseMessage response = await base.SendAsync(request, token);
            if (request.RequestUri?.AbsolutePath == "/api/v1/agent/batches") Status = response.StatusCode;
            return response;
        }
    }
}
