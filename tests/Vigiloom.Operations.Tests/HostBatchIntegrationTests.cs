extern alias HostMonitoring;
extern alias GatewayHost;
extern alias SecurityHost;


using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IO.Compression;
using System.Text.Json;
using System.Security.Claims;
using System.Collections.Immutable;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Operations.Tests.Fixtures;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.BuildingBlocks.Operations;
using HostMonitoring::Vigiloom.HostMonitoring.Application;
using HostMonitoring::Vigiloom.HostMonitoring.Domain;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Operations.Persistence;
using SecurityHost::Vigiloom.Security.Persistence;
using SecurityHost::Vigiloom.Security.Application.Baseline;
using SecurityHost::Vigiloom.Security.Domain.Integrity;
using SecurityHost::Vigiloom.Security.Domain.Intelligence;
using SecurityHost::Vigiloom.Security.Domain.Detection;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostBatchIntegrationTests(TestContext context)
{
    [TestMethod]
    public void AgentHostEnablesStrictCompressedStreamValidation()
    {
        using JsonDocument runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Vigiloom.HostMonitoring.runtimeconfig.json")));
        Assert.IsTrue(runtime.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties")
            .GetProperty("System.IO.Compression.UseStrictValidation").GetBoolean());
    }

    [TestMethod]
    public Task GatewayHostAndSecurityShareInventoryProgress() => RunInventoryPipelineAsync(null);

    [TestMethod]
    public Task RabbitMqDeliversAgentInventoryFromHostToSecurity()
    {
        string? port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        return RunInventoryPipelineAsync(port);
    }

    private Task RunInventoryPipelineAsync(string? rabbitPort) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (securityDb, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> hostOptions = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(hostDb.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            await using (HostMonitoringDbContext db = new(hostOptions))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
                AgentReplayPolicy policy = new(); policy.InitializeFresh(now); policy.BeginCleanupCutover(now);
                db.ReplayPolicies.Add(policy);
                await db.SaveChangesAsync(token);
            }
            DbContextOptions<SchedulingDbContext> hostScheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(hostDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(hostScheduling)) await db.Database.MigrateAsync(token);
            DbContextOptions<SecurityAnalysisDbContext> securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(securityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using (SecurityAnalysisDbContext db = new(securityOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(securityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
            string queue = "vigiloom-security-test-" + Guid.CreateVersion7().ToString("N");
            await using TestBroker? rabbit = rabbitPort is null ? null : new TestBroker(rabbitPort, queue);
            HttpClient? hostClientForWorker = null;
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            AuditHandler? auditHandler = new();
            AdminSessionHandler? sessionHandler = new();
            using WebApplicationFactory<SecurityHost::Program> security = new WebApplicationFactory<SecurityHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("RabbitMQ:Enabled", rabbitPort is null ? "false" : "true");

                if (rabbit is not null)
                    foreach ((string key, string? value) in rabbit.Settings) web.UseSetting(key, value);
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Security"] = securityDb.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    if (rabbitPort is null)
                    {
                        services.AddScoped<IOperationAuditWriter<OperationAudit>, EventAuditWriter>();
                        services.AddScoped(_ => new OutboxWriter([new TestEventOutboxHandler()]));
                        services.AddScoped<BaselineExceptions>();
                    }
                    services.AddHttpClient("ResourceDevices").ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(identity));
                    services.AddHttpClient("observability").ConfigurePrimaryHttpMessageHandler(() => new RetentionHandler(21));
                    services.AddHttpClient("operations").ConfigurePrimaryHttpMessageHandler(() => auditHandler);
                    services.AddHttpClient<IdentityCookieValidator>().ConfigurePrimaryHttpMessageHandler(() => sessionHandler);
                    services.RemoveAll<IApiCredentialValidation>();
                    services.AddSingleton<IApiCredentialValidation, CredentialValidation>();
                });
                web.ConfigureTestServices(services => services.AddHttpClient("host")
                    .ConfigurePrimaryHttpMessageHandler(() => new DeferredHostHandler(() => hostClientForWorker!)));
            });
            using HttpClient securityClient = security.CreateClient();
            using (JsonDocument? apiDocument = await securityClient.GetFromJsonAsync<JsonDocument>("/openapi/v1.json", token))
            {
                JsonElement paths = apiDocument!.RootElement.GetProperty("paths");
                Assert.DoesNotContain(path => path.Name.StartsWith("/internal/", StringComparison.Ordinal), paths.EnumerateObject());
                JsonElement read = paths.GetProperty("/api/v1/devices/{deviceId}/baseline").GetProperty("get").GetProperty("security");
                Assert.AreEqual(2, read.GetArrayLength());
                JsonElement inventoryResponse = paths.GetProperty("/api/v1/devices/{deviceId}/inventory").GetProperty("get").GetProperty("responses").GetProperty("200");
                Assert.IsTrue(inventoryResponse.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
                JsonElement inventorySecurity = paths.GetProperty("/api/v1/devices/{deviceId}/inventory").GetProperty("get").GetProperty("security");
                Assert.Contains(x => x.TryGetProperty("BrowserSession", out _), inventorySecurity.EnumerateArray());
                Assert.Contains(x => x.TryGetProperty("ApiBearer", out _), inventorySecurity.EnumerateArray());
                Assert.DoesNotContain(x => x.TryGetProperty("AgentBearer", out _), inventorySecurity.EnumerateArray());
                JsonElement write = paths.GetProperty("/api/v1/agent-management/inventory-settings/platform").GetProperty("put").GetProperty("security");
                Assert.AreEqual(1, write.GetArrayLength());
                Assert.IsTrue(write[0].TryGetProperty("BrowserSession", out _));
                Assert.IsTrue(write[0].TryGetProperty("Antiforgery", out _));
                JsonElement sigmaRead = paths.GetProperty("/api/v1/admin/sigma/rules").GetProperty("get").GetProperty("security");
                Assert.IsTrue(sigmaRead[0].TryGetProperty("BrowserSession", out _));
                Assert.IsFalse(sigmaRead[0].TryGetProperty("ApiBearer", out _));
                foreach ((string, string) sigmaPath in new[] { ("/api/v1/admin/sigma/tests", "post"), ("/api/v1/admin/sigma/state", "put") })
                {
                    JsonElement requirement = paths.GetProperty(sigmaPath.Item1).GetProperty(sigmaPath.Item2).GetProperty("security")[0];
                    Assert.IsTrue(requirement.TryGetProperty("BrowserSession", out _));
                    Assert.IsTrue(requirement.TryGetProperty("Antiforgery", out _));
                    Assert.IsFalse(requirement.TryGetProperty("ApiBearer", out _));
                }
            }
            SecurityWriter writer = new();
            using WebApplicationFactory<HostMonitoring::Program> host = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
            {
                web.UseUrls("http://127.0.0.1:0");
                web.UseSetting("Hangfire:Enabled", "false"); web.UseSetting("RabbitMQ:Enabled", rabbitPort is null ? "false" : "true");

                if (rabbit is not null)
                    foreach ((string key, string? value) in rabbit.Settings) web.UseSetting(key, value);
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:HostMonitoring"] = hostDb.ConnectionString, ["Services:Security:Url"] = securityClient.BaseAddress!.ToString() }));
                web.ConfigureTestServices(services =>
                {
                    services.AddHttpClient("resources").ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(identity));
                    services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => security.Server.CreateHandler());
                    if (rabbitPort is null) services.AddSingleton<IHostSecurityWorkWriter>(writer);
                });
            });
            host.UseKestrel(0);
            using HttpClient hostClient = host.CreateClient();
            hostClientForWorker = hostClient;
            WebApplicationBuilder identityBuilder = WebApplication.CreateBuilder(); identityBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            await using WebApplication identityService = identityBuilder.Build();
            identityService.MapGet("/api/v1/agent/identity", () => Results.Json(identity));
            await identityService.StartAsync(token);
            using WebApplicationFactory<GatewayHost::Program> gateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(web => web.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Vigiloom:Gateway:AgentIdentityAddress"] = identityService.Urls.Single(),
                    ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = hostClient.BaseAddress!.ToString()
                })));
            using HttpClient client = gateway.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
            InventoryEntry[] items = [new("pkg", "pkg", "1", "x64")];
            (int Bytes, byte[] Digest) measured = InventoryDigest.MeasureChunk(items); DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            InventoryChunk chunk = new(4, Guid.CreateVersion7(), nowUtc, Guid.CreateVersion7(), 1, InventorySource.LinuxDpkg,
                nowUtc, InventoryOutcome.Complete, 0, 1, 1, measured.Bytes, InventoryDigest.Combine([measured.Digest]), items);
            InventoryChunk first = chunk;
            InventoryChunk? second = null;
            if (rabbit is not null)
            {
                InventoryEntry[] later = [new("z-package", "Second package", "1", "x64")];
                (int Bytes, byte[] Digest) other = InventoryDigest.MeasureChunk(later);
                first = chunk with { ChunkCount = 2, TotalItems = 2, TotalBytes = measured.Bytes + other.Bytes,
                    Digest = InventoryDigest.Combine([measured.Digest, other.Digest]) };
                second = first with { BatchId = Guid.CreateVersion7(), ChunkIndex = 1, Items = later };
            }
            byte[] payload = InventoryChunkCodec.Serialize(first);
            if (second is not null)
            {
                using HttpResponseMessage outOfOrder = await SendAsync(client, InventoryChunkCodec.Serialize(second), "valid", token);
                Assert.AreEqual(HttpStatusCode.NoContent, outOfOrder.StatusCode);
            }
            using (HttpResponseMessage accepted = await SendAsync(client, payload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, accepted.StatusCode);
            using (HttpResponseMessage duplicate = await SendAsync(client, payload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, duplicate.StatusCode);
            if (rabbitPort is null)
            {
                HostSecurityBatchReady reference = Assert.ContainsSingle(writer.Batches);
                IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = securityDb.ConnectionString }).Build();
                SecurityHost::Vigiloom.Security.SecurityWorkHandler worker = new(config, new SingleHttpClientFactory(hostClient));
                ServiceWork work = new(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(reference), Guid.CreateVersion7().ToString());
                await worker.ExecuteAsync(work, token);
                await worker.ExecuteAsync(work, token);

                // Missing payloads retry until the owning Host confirms this specific device was deleted.
                HostSecurityBatchReady missing = reference with { AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7(), BatchId = Guid.CreateVersion7() };
                ServiceWork queued = new(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(missing), Guid.CreateVersion7().ToString());
                HttpRequestException missingPayload = await Assert.ThrowsAsync<HttpRequestException>(() => worker.ExecuteAsync(queued, token));
                Assert.AreEqual(HttpStatusCode.NotFound, missingPayload.StatusCode);
                await using HostMonitoringDbContext owner = new(hostOptions);
                await HostDeviceDeletion.ExecuteAsync(owner, new(missing.DeviceId, [missing.AgentId]), token);
                await worker.ExecuteAsync(queued, token);
                await worker.ExecuteAsync(queued, token);
            }
            else
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                while (true)
                {
                    await using SecurityAnalysisDbContext db = new(securityOptions);
                    await using HostMonitoringDbContext hostState = new(hostOptions);
                    if (await db.InventorySnapshots.AnyAsync(token) && !await hostState.HostSecurityBatches.AnyAsync(token)) break;
                    if (DateTime.UtcNow >= deadline)
                    {
                        await using SqlConnection connection = new(hostDb.ConnectionString);
                        await connection.OpenAsync(token);
                        await using SqlCommand command = new("SELECT CONCAT(State, ':', Attempts, ':', COALESCE(LastFailureCode, '')) FROM scheduling.Outbox", connection);
                        Assert.Fail($"RabbitMQ did not deliver the inventory batch. Host outbox: {await command.ExecuteScalarAsync(token) ?? "empty"}");
                    }
                    await Task.Delay(250, token);
                }
                await using HostMonitoringDbContext source = new(hostOptions);
                Assert.AreEqual(1, await source.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            }
            InventorySourceStatus[]? progress = await client.GetFromJsonAsync<InventorySourceStatus[]>("/api/v1/agent/inventory/status?contract=5", token);
            Assert.AreEqual(1L, progress!.Single(x => x.Source == InventorySource.LinuxDpkg).HighWaterGeneration);
            await using (SecurityAnalysisDbContext db = new(securityOptions)) Assert.AreEqual(1, await db.InventorySnapshots.CountAsync(token));
            await using (HostMonitoringDbContext db = new(hostOptions)) Assert.AreEqual(0, await db.HostSecurityBatches.CountAsync(token));
            InventoryEntry[] nextItems = [new("private-package", "Private software", "1.0", "x64", SourcePackageName: "package-source", SourcePackageVersion: "1.0")];
            (int Bytes, byte[] Digest) nextMeasured = InventoryDigest.MeasureChunk(nextItems);
            InventoryChunk next = chunk with { SchemaVersion = InventoryChunkCodec.DpkgSourceSchemaVersion, BatchId = Guid.CreateVersion7(), SnapshotId = Guid.CreateVersion7(),
                Generation = 2, TotalItems = 1, TotalBytes = nextMeasured.Bytes, Digest = InventoryDigest.Combine([nextMeasured.Digest]), Items = nextItems };
            async Task PublishInventoryAsync(InventoryChunk batch)
            {
                using (HttpResponseMessage accepted = await SendAsync(client, InventoryChunkCodec.Serialize(batch), "valid", token))
                    Assert.AreEqual(HttpStatusCode.NoContent, accepted.StatusCode);
                if (rabbitPort is null)
                {
                    IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = securityDb.ConnectionString }).Build();
                    SecurityHost::Vigiloom.Security.SecurityWorkHandler worker = new(config, new SingleHttpClientFactory(hostClient));
                    await worker.ExecuteAsync(new ServiceWork(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(writer.Batches[^1]), Guid.CreateVersion7().ToString()), token);
                }
                else
                {
                    DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                    while (true)
                    {
                        await using SecurityAnalysisDbContext db = new(securityOptions);
                        if (await db.InventorySources.AnyAsync(x => x.AgentId == identity.AgentId && x.Source == batch.Source && x.CurrentGeneration == batch.Generation, token)) break;
                        if (DateTime.UtcNow >= deadline) Assert.Fail("RabbitMQ did not deliver the inventory snapshot.");
                        await Task.Delay(250, token);
                    }
                }
            }
            await PublishInventoryAsync(next);
            InventoryEntry[] processItems = [new("linux:boot:42:1", "worker", NumericId: 42, ProcessStartedAt: nowUtc.AddMinutes(-1),
                ExecutablePath: "/opt/worker", Usage: new(nowUtc, 1024, 30, 20, 50))];
            (int Bytes, byte[] Digest) processMeasured = InventoryDigest.MeasureChunk(processItems);
            InventoryChunk process = new(InventoryChunkCodec.ProcessUsageSchemaVersion, Guid.CreateVersion7(), nowUtc, Guid.CreateVersion7(), 1, InventorySource.HostProcesses,
                nowUtc, InventoryOutcome.Complete, 0, 1, 1, processMeasured.Bytes, InventoryDigest.Combine([processMeasured.Digest]), processItems);
            await PublishInventoryAsync(process);
            string agentStatePath = Path.Combine(AppContext.BaseDirectory, "inventory-cycle-" + Guid.CreateVersion7().ToString("N"));
            try
            {
                string machineSecret = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                Uri server = new("https://localhost/");
                IdentityVault vault = new(agentStatePath);
                await using (IdentityVault.Session session = vault.Acquire())
                    await session.WriteAsync(new IdentityState { AgentId = identity.AgentId, Server = server.AbsoluteUri, MachineSecret = machineSecret }, token);
                InventoryStatusClient statusClient = new(client, TimeProvider.System);
                Assert.IsTrue((await statusClient.ReadAsync(vault, server, token)).SupportsProcessUsage);
                InventoryCycle cycle = new(statusClient, TimeProvider.System);
                Task<InventoryReadResult<InventoryEntry>> Collect(InventorySource source, CancellationToken cancellation) =>
                    Task.FromResult(new InventoryReadResult<InventoryEntry>(InventoryReadStatus.Complete, [
                        new("interface:eth0", "Adapter", ResourceType: "interface", MacAddress: "00:11:22:33:44:55"),
                        new("address:eth0|192.0.2.4", "192.0.2.4", ResourceType: "address", ParentKey: "interface:eth0", Address: "192.0.2.4")
                    ]));
                Assert.AreEqual(InventoryCycleKind.Queued, (await cycle.RunAsync(vault, server, InventorySource.HostNetwork, Collect, token)).Kind);
                DurableBatchQueue pending = new(vault, identity.AgentId);
                Assert.AreEqual(BatchSendResult.Delivered, (await new AgentBatchClient(client, TimeProvider.System).SendNextAsync(vault, server, token)).Status);
                if (rabbitPort is null)
                {
                    VirtualMachine guest = new(Guid.CreateVersion7(), "worker", VmPower.Running, CpuPercent: 42);
                    VmBatch vmReport = new(VmBatch.Version, Guid.CreateVersion7(), DateTimeOffset.UtcNow, Hypervisor.Kvm, VmCollection.Complete, [guest]);
                    AgentBatchClient sender = new(client, TimeProvider.System);
                    Vigiloom.Agent.Core.Configuration.AgentSettingsOwner owner = new(identity.AgentId, server.AbsoluteUri, vault.StateDirectory);
                    Assert.AreEqual(BatchSendResult.Delivered, await sender.SendMachinesAsync(vault, owner, vmReport, token));
                    VmOverview? view = await hostClient.GetFromJsonAsync<VmOverview>($"internal/v1/devices/{identity.DeviceId:D}/virtual-machines", token);
                    Assert.IsNotNull(view);
                    Assert.AreEqual(guest, view.Snapshot.Items.Single());
                    Assert.IsFalse(view.Stale);
                    Assert.AreEqual(BatchSendResult.NotRegistered, await sender.SendMachinesAsync(vault, owner with { AgentId = Guid.CreateVersion7() }, vmReport, token));
                    IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = securityDb.ConnectionString }).Build();
                    SecurityHost::Vigiloom.Security.SecurityWorkHandler worker = new(config, new SingleHttpClientFactory(hostClient));
                    await worker.ExecuteAsync(new ServiceWork(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(writer.Batches[^1]), Guid.CreateVersion7().ToString()), token);
                }
                else
                {
                    DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                    while (true)
                    {
                        await using SecurityAnalysisDbContext db = new(securityOptions);
                        if (await db.InventorySources.AnyAsync(x => x.AgentId == identity.AgentId && x.Source == InventorySource.HostNetwork && x.CurrentGeneration == 1, token)) break;
                        if (DateTime.UtcNow >= deadline) Assert.Fail("RabbitMQ did not deliver the Agent inventory cycle.");
                        await Task.Delay(250, token);
                    }
                }
                Assert.AreEqual(InventoryCycleKind.Complete, (await cycle.RunAsync(vault, server, InventorySource.HostNetwork, Collect, token)).Kind);
                Assert.IsNull(await pending.PeekAsync(token));
            }
            finally { if (Directory.Exists(agentStatePath)) Directory.Delete(agentStatePath, recursive: true); }
            const string baselineCommit = "033b1b8672802ffa6bd555c373e2c73c32d25f5d";
            const string baselinePath = "linux_os/guide/system/permissions/files/permissions_important_account_files/file_permissions_etc_shadow/rule.yml";
            BaselineCheck baselineCheck = new(BaselineSources.LinuxShadowCheck, "/etc/shadow permissions", "linux",
                ["ubuntu:22.04", "ubuntu:24.04", "debian:12"], BaselineSources.LinuxShadowOperation,
                BaselineSources.LinuxShadowTarget, "0640-or-stricter", $"https://github.com/ComplianceAsCode/content/blob/{baselineCommit}/{baselinePath}", "BSD-3-Clause");
            byte[] baselineArtifact = JsonSerializer.SerializeToUtf8Bytes(baselineCheck);
            IntelligenceSource baselineSource = new() { Key = BaselineSources.LinuxShadow, Enabled = true, LastSuccessfulCheckAt = nowUtc };
            IntelligenceRevision baselineRevision = new()
            { SourceId = baselineSource.Id, UpstreamVersion = baselineCommit, RetrievedAt = nowUtc,
                Artifact = baselineArtifact, Digest = System.Security.Cryptography.SHA256.HashData(baselineArtifact),
                SchemaVersion = "baseline-check-v1", MappingVersion = "baseline-reviewed-v1",
                LicenseEvidence = $"ComplianceAsCode BSD-3-Clause; ComplianceAsCode/content@{baselineCommit}", RecordCount = 1, Normalized = true };
            await using (SecurityAnalysisDbContext db = new(securityOptions))
            {
                IntelligenceSource feed = new() { Key = "private-detection-source", Enabled = true };
                IntelligenceRevision revision = new()
                { SourceId = feed.Id, UpstreamVersion = "test", RetrievedAt = nowUtc,
                    Digest = new byte[32], Artifact = [], SchemaVersion = "test", MappingVersion = "test", LicenseEvidence = "test" };
                SigmaRuleTest rule = new()
                { Id = Guid.CreateVersion7(), SourceId = feed.Id, RevisionId = revision.Id,
                    Path = "rules/private-detection.yml", Digest = new string('a', 64), ActivationVersion = "v1", MatcherVersion = "1",
                    SamplesJson = "[]", Passed = true, ActorId = Guid.CreateVersion7(), TestedAt = nowUtc };
                SigmaRuleActivation activation = new()
                { Id = Guid.CreateVersion7(), SourceId = feed.Id, Path = rule.Path,
                    TestId = rule.Id, Enabled = true, UpdatedBy = Guid.CreateVersion7(), UpdatedAt = nowUtc };
                db.IntelligenceSources.Add(feed); db.IntelligenceRevisions.Add(revision); db.SigmaRuleTests.Add(rule); db.SigmaRuleActivations.Add(activation);
                db.SigmaDetectionResults.Add(new SigmaDetectionResult { AgentId = identity.AgentId, DeviceId = identity.DeviceId,
                    DeviceGeneration = identity.DeviceGeneration, MessageId = Guid.CreateVersion7(), ActivationId = activation.Id,
                    TestId = rule.Id, ActivationVersion = new byte[8], Result = (int)SigmaExpectedOutcome.Match,
                    OccurredAt = nowUtc, ReceivedAt = nowUtc, EvaluatedAt = nowUtc });
                db.IntelligenceSources.Add(baselineSource);
                db.IntelligenceRevisions.Add(baselineRevision);
                await db.SaveChangesAsync(token);
                db.IntelligenceActivations.Add(new IntelligenceActivation { SourceId = baselineSource.Id, RevisionId = baselineRevision.Id, ActivatedAt = nowUtc });
                db.IntelligenceActivationEvents.Add(new IntelligenceActivationEvent { SourceId = baselineSource.Id, RevisionId = baselineRevision.Id, OccurredAt = nowUtc, Scheduled = true });
                await db.SaveChangesAsync(token);
            }
            BaselineSettingsSnapshot? baselinePolicy = await client.GetFromJsonAsync<BaselineSettingsSnapshot>("/api/v1/agent/baseline-settings", token);
            Assert.IsNotNull(baselinePolicy);
            Assert.Contains(x => x.RevisionId == baselineRevision.Id, baselinePolicy.Checks);
            BaselineCheck customCheck = new("draft", "SSH permissions", "linux", ["ubuntu:24.04"], BaselineSources.LinuxShadowOperation,
                "/etc/ssh/sshd_config", "0600", "https://example.test/policy", "local");
            using (HttpResponseMessage staged = await securityClient.PostAsJsonAsync("/internal/v1/intelligence/custom-baselines/stage",
                new { SourceId = (Guid?)null, ExpectedVersion = (string?)null, Check = customCheck, ActorId = Guid.CreateVersion7() }, token))
            {
                staged.EnsureSuccessStatusCode();
                CustomBaselineStageResult? draft = await staged.Content.ReadFromJsonAsync<CustomBaselineStageResult>(cancellationToken: token);
                Assert.AreEqual(CustomBaselineStageStatus.Staged, draft!.Status);
                BaselineSettingsSnapshot? before = await client.GetFromJsonAsync<BaselineSettingsSnapshot>("/api/v1/agent/baseline-settings", token);
                Assert.DoesNotContain(x => x.SourceId == draft.SourceId, before!.Checks);
                if (rabbitPort is not null)
                {
                    using HttpResponseMessage activate = await securityClient.PostAsJsonAsync($"/internal/v1/intelligence/sources/{draft.SourceId:D}/activation",
                        new { Input = new IntelligenceActivationRequest(draft.RevisionId!.Value, null, "", false), ActorId = Guid.CreateVersion7() }, token);
                    activate.EnsureSuccessStatusCode();
                    Assert.AreEqual(IntelligencePublicationResult.Published, await activate.Content.ReadFromJsonAsync<IntelligencePublicationResult>(cancellationToken: token));
                    BaselineSettingsSnapshot? after = await client.GetFromJsonAsync<BaselineSettingsSnapshot>("/api/v1/agent/baseline-settings", token);
                    BaselineSelection selected = after!.Checks.Single(x => x.SourceId == draft.SourceId);
                    Assert.AreEqual(draft.RevisionId, selected.RevisionId); Assert.AreEqual("0600", selected.Check.Expected);
                    baselinePolicy = after;
                }
            }
            Guid baselineEpoch = Guid.CreateVersion7();
            using (HttpResponseMessage session = await client.PostAsJsonAsync("/api/v1/agent/queue-session", new AgentQueueSessionRequest(null, baselineEpoch), token))
                Assert.AreEqual(HttpStatusCode.NoContent, session.StatusCode);
            BaselineSettingsReport baselineReport = new(baselinePolicy.Revision, nowUtc, nowUtc, null);
            using (HttpResponseMessage heartbeat = await client.PostAsJsonAsync("/api/v1/agent/heartbeat", new AgentHeartbeatReport(1, baselineEpoch, 1, null, BaselineConfiguration: baselineReport), token))
                Assert.AreEqual(HttpStatusCode.NoContent, heartbeat.StatusCode);
            using (HttpClient securityApi = security.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
            {
                using (HttpResponseMessage denied = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/inventory", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/integrity", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/baseline", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/vulnerabilities", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/sigma-detections?from={Uri.EscapeDataString(nowUtc.AddMinutes(-1).ToString("O"))}&until={Uri.EscapeDataString(nowUtc.AddMinutes(1).ToString("O"))}", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/inventory/{(int)process.Source}/snapshots/{process.SnapshotId:D}/chunks/0", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                securityApi.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
                DeviceBaselineView? baselineView = await securityApi.GetFromJsonAsync<DeviceBaselineView>($"/api/v1/devices/{identity.DeviceId:D}/baseline", token);
                Assert.AreEqual(BaselineSyncState.Applied, baselineView?.Sync?.State);
                Assert.AreEqual(baselinePolicy.Revision, baselineView?.Sync?.AppliedRevision);
                string exceptionPath = $"/api/v1/admin/devices/{identity.DeviceId:D}/baseline-exceptions";
                BaselineExceptionInput exceptionInput = new(BaselineSources.LinuxShadow, baselineRevision.Id, "reason");
                using (HttpResponseMessage denied = await securityApi.PostAsJsonAsync(exceptionPath, exceptionInput, token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync($"/api/v1/agent-management/devices/{identity.DeviceId:D}/integrity-scopes", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync("/api/v1/admin/intelligence/sources", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                DeviceInventoryView? inventory = await securityApi.GetFromJsonAsync<DeviceInventoryView>($"/api/v1/devices/{identity.DeviceId:D}/inventory", token);
                Assert.AreEqual(identity.AgentId, inventory!.AgentId);
                Assert.Contains(source => source.Source == InventorySource.LinuxDpkg, inventory.Sources);
                InventorySourceView source = inventory.Sources.Single(source => source.Source == InventorySource.LinuxDpkg);
                Assert.AreEqual(next.SnapshotId, source.CurrentSnapshotId);
                Assert.AreEqual(1, source.CurrentItemCount);
                InventorySnapshotChunkView? currentChunk = await securityApi.GetFromJsonAsync<InventorySnapshotChunkView>($"/api/v1/devices/{identity.DeviceId:D}/inventory/{(int)next.Source}/snapshots/{next.SnapshotId:D}/chunks/0", token);
                Assert.AreEqual("Private software", currentChunk!.Items[0].Name);
                Assert.AreEqual("package-source", currentChunk.Items[0].SourcePackageName);
                Assert.AreEqual("1.0", currentChunk.Items[0].SourcePackageVersion);
                InventorySnapshotChunkView? processChunk = await securityApi.GetFromJsonAsync<InventorySnapshotChunkView>($"/api/v1/devices/{identity.DeviceId:D}/inventory/{(int)process.Source}/snapshots/{process.SnapshotId:D}/chunks/0", token);
                Assert.AreEqual(42U, processChunk!.Items.Single().NumericId);
                Assert.AreEqual(processItems[0].Usage, processChunk.Items.Single().Usage);
                Assert.AreEqual("/opt/worker", processChunk.Items.Single().ExecutablePath);
                using (HttpResponseMessage stale = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/inventory/{(int)chunk.Source}/snapshots/{chunk.SnapshotId:D}/chunks/0", token))
                    Assert.AreEqual(HttpStatusCode.NotFound, stale.StatusCode);
                using (HttpResponseMessage vulnerability = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/vulnerabilities", token))
                    Assert.AreEqual(HttpStatusCode.OK, vulnerability.StatusCode);
                string start = Uri.EscapeDataString(nowUtc.AddMinutes(-1).ToString("O"));
                string end = Uri.EscapeDataString(nowUtc.AddMinutes(1).ToString("O"));
                InventoryChangePage? changes = await securityApi.GetFromJsonAsync<InventoryChangePage>($"/api/v1/devices/{identity.DeviceId:D}/inventory/changes?from={start}&until={end}", token);
                InventoryChangeView? added = Assert.ContainsSingle(changes!.Items.Where(item => item.After?.Name == "Private software"));
                Assert.AreEqual(InventoryChangeType.Added, added.Kind);
                Assert.AreEqual("package-source", added.After!.SourcePackageName);
                Assert.AreEqual("1.0", added.After.SourcePackageVersion);
                using (HttpResponseMessage integrityResponse = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/integrity", token))
                    Assert.AreEqual(HttpStatusCode.OK, integrityResponse.StatusCode);
                using (HttpResponseMessage baselineResponse = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/baseline", token))
                    Assert.AreEqual(HttpStatusCode.OK, baselineResponse.StatusCode);
                using (HttpResponseMessage integrityChanges = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/integrity/changes?from={start}&until={end}", token))
                    Assert.AreEqual(HttpStatusCode.OK, integrityChanges.StatusCode);
                foreach (string? path in new[] { "sigma-detections", "sigma-gaps", "ioc-detections" })
                {
                    using HttpResponseMessage detection = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/{path}?from={start}&until={end}", token);
                    Assert.AreEqual(HttpStatusCode.OK, detection.StatusCode);
                    if (path == "ioc-detections")
                        Assert.AreEqual(21, (await detection.Content.ReadFromJsonAsync<Vigiloom.Contracts.Intelligence.IocDetectionPage>(cancellationToken: token))!.RetentionDays);
                }
                using (HttpResponseMessage yara = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/yara-scans", token))
                    Assert.AreEqual(HttpStatusCode.OK, yara.StatusCode);
                Assert.AreEqual(1, auditHandler.Calls);
                Assert.AreEqual(((CredentialValidation)security.Services.GetRequiredService<IApiCredentialValidation>()).Id, auditHandler.LastEvent!.ActorId);
                Assert.IsTrue(auditHandler.LastEvent.Details is EventEvidenceAccessed { Kind: "yara-list" });
                securityApi.DefaultRequestHeaders.Authorization = null;
                CookieAuthenticationOptions cookieOptions = security.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
                ClaimsIdentity claims = new([new Claim(ClaimTypes.NameIdentifier, Guid.CreateVersion7().ToString("D")),
                    new Claim("AspNet.Identity.SecurityStamp", "stamp")], IdentityConstants.ApplicationScheme);
                string cookie = cookieOptions.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(claims), IdentityConstants.ApplicationScheme));
                securityApi.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={cookie}");
                foreach (string? path in new[] { "/api/v1/admin/intelligence/sources", "/api/v1/agent-management/inventory-settings/platform",
                    $"/api/v1/agent-management/devices/{identity.DeviceId:D}/integrity-scopes" })
                {
                    using HttpResponseMessage adminResponse = await securityApi.GetAsync(path, token);
                    Assert.AreEqual(HttpStatusCode.OK, adminResponse.StatusCode, path);
                }
                if (rabbitPort is null)
                {
                    using HttpResponseMessage offlineSigma = await securityApi.GetAsync("/api/v1/admin/sigma/rules", token);
                    Assert.AreEqual(HttpStatusCode.ServiceUnavailable, offlineSigma.StatusCode);
                }
                const string inventorySettingsPath = "/api/v1/agent-management/inventory-settings/platform";
                InventorySettingsView? inventorySettings = await securityApi.GetFromJsonAsync<InventorySettingsView>(inventorySettingsPath, token);
                InventorySettingsUpdate inventoryUpdate = new(new InventorySettingsOverrides(1800), inventorySettings!.Version);
                using (HttpResponseMessage missingCsrf = await securityApi.PutAsJsonAsync(inventorySettingsPath, inventoryUpdate, token))
                    Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
                string policyPath = $"/api/v1/agent-management/devices/{identity.DeviceId:D}/integrity-scopes/";
                IntegrityScopeInput policy = new(IntegrityScopeKind.Directory, "/srv/api-test", true,
                    [], 3600, 1000, 1048576, 10485760, 16);
                using (HttpResponseMessage missingCsrf = await securityApi.PostAsJsonAsync(policyPath, policy, token))
                    Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
                using (HttpResponseMessage missingCsrf = await securityApi.PostAsJsonAsync(exceptionPath, exceptionInput, token))
                    Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
                string yaraPath = $"/api/v1/devices/{identity.DeviceId:D}/yara-scans";
                YaraScanRequest yaraInput = new("/tmp/test", "rule test { condition: true }", 1024, 30);
                using (HttpResponseMessage missingCsrf = await securityApi.PostAsJsonAsync(yaraPath, yaraInput, token))
                    Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
                ClaimsPrincipal adminPrincipal = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, sessionHandler.AccountId.ToString("D")),
                    new Claim(ClaimTypes.Role, "Administrator")], IdentityConstants.ApplicationScheme));
                DefaultHttpContext? antiContext = new() { RequestServices = security.Services, User = adminPrincipal };
                antiContext.Request.Scheme = "https";
                AntiforgeryTokenSet anti = security.Services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(antiContext);
                string antiCookie = antiContext.Response.Headers.SetCookie.Single()!.Split(';')[0];
                securityApi.DefaultRequestHeaders.Remove("Cookie");
                securityApi.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={cookie}; {antiCookie}");
                securityApi.DefaultRequestHeaders.Add("RequestVerificationToken", anti.RequestToken);
                using (HttpResponseMessage updated = await securityApi.PutAsJsonAsync(inventorySettingsPath, inventoryUpdate, token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode);
                    Assert.AreEqual(1800, (await updated.Content.ReadFromJsonAsync<InventorySettingsView>(cancellationToken: token))!.Effective.Settings.ScanIntervalSeconds);
                }
                using (HttpResponseMessage created = await securityApi.PostAsJsonAsync(policyPath, policy, token))
                {
                    Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
                    Assert.IsNotNull(await created.Content.ReadFromJsonAsync<IntegrityScopeView>(cancellationToken: token));
                }
                using (HttpResponseMessage created = await securityApi.PostAsJsonAsync(yaraPath, yaraInput, token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
                    YaraScanJob? scan = await created.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token);
                    Assert.AreEqual(identity.AgentId, scan!.AgentId);
                    using HttpResponseMessage cancelled = await securityApi.PostAsync($"{yaraPath}/{scan.Id:D}/cancel", null, token);
                    Assert.AreEqual(HttpStatusCode.NoContent, cancelled.StatusCode);
                }
                using (HttpResponseMessage recorded = await securityApi.PostAsJsonAsync(exceptionPath, exceptionInput, token))
                    Assert.AreEqual(HttpStatusCode.NoContent, recorded.StatusCode);
                using (HttpResponseMessage stale = await securityApi.PostAsJsonAsync(exceptionPath, exceptionInput with { RevisionId = Guid.CreateVersion7() }, token))
                    Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
                if (rabbitPort is null)
                {
                    await using SqlConnection connection = new(securityDb.ConnectionString);
                    await connection.OpenAsync(token);
                    await using SqlCommand command = new("SELECT Payload FROM scheduling.Outbox WHERE Payload LIKE '%reason%'", connection);
                    string? auditPayload = (string?)await command.ExecuteScalarAsync(token);
                    Assert.IsNotNull(auditPayload);
                    Assert.Contains(sessionHandler.AccountId.ToString("D"), auditPayload);
                }
                securityApi.DefaultRequestHeaders.Remove("RequestVerificationToken");
                sessionHandler.Role = "Read only";
                using (HttpResponseMessage denied = await securityApi.PostAsJsonAsync(exceptionPath, exceptionInput, token))
                    Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
                using (HttpResponseMessage denied = await securityApi.GetAsync(policyPath, token))
                    Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
                using (HttpResponseMessage readerInventory = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/inventory", token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, readerInventory.StatusCode);
                    Assert.IsTrue(readerInventory.Headers.CacheControl!.NoStore);
                }
                using (HttpResponseMessage readerVulnerabilities = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/vulnerabilities", token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, readerVulnerabilities.StatusCode);
                    Assert.IsTrue(readerVulnerabilities.Headers.CacheControl!.NoStore);
                }
                InventoryChangePage? readerChanges = await securityApi.GetFromJsonAsync<InventoryChangePage>($"/api/v1/devices/{identity.DeviceId:D}/inventory/changes?from={start}&until={end}", token);
                Assert.Contains(item => item.After?.Name == "Private software", readerChanges!.Items);
                string sigmaContent = await securityApi.GetStringAsync($"/api/v1/devices/{identity.DeviceId:D}/sigma-detections?from={start}&until={end}", token);
                Assert.Contains("private-detection.yml", sigmaContent);
                InventorySnapshotChunkView? readerProcess = await securityApi.GetFromJsonAsync<InventorySnapshotChunkView>($"/api/v1/devices/{identity.DeviceId:D}/inventory/{(int)process.Source}/snapshots/{process.SnapshotId:D}/chunks/0", token);
                Assert.AreEqual(42U, readerProcess!.Items.Single().NumericId);
                using (HttpResponseMessage unknown = await securityApi.GetAsync($"/api/v1/devices/{Guid.CreateVersion7():D}/vulnerabilities", token))
                    Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
                using (HttpResponseMessage deniedAdmin = await securityApi.GetAsync("/api/v1/admin/intelligence/sources", token))
                    Assert.AreEqual(HttpStatusCode.Forbidden, deniedAdmin.StatusCode);
                foreach (string? invalidQuery in new[] { "page=0", "state=9" })
                {
                    using HttpResponseMessage invalid = await securityApi.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/vulnerabilities?{invalidQuery}", token);
                    Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
                }
                securityApi.DefaultRequestHeaders.Remove("Cookie");
                securityApi.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
                using HttpResponseMessage missing = await securityApi.GetAsync($"/api/v1/devices/{Guid.CreateVersion7():D}/inventory", token);
                Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            }

            Guid scopeId = Guid.CreateVersion7();
            IntegrityScope scope = new IntegrityScopeInput(IntegrityScopeKind.Directory, "/srv/app", true,
                [], 3600, 1000, 1048576, 10485760, 16).WithIdentity(scopeId, 1);
            await using (SecurityAnalysisDbContext db = new(securityOptions))
            {
                db.IntegrityScopes.Add(new IntegrityScopeSetting { Id = scopeId, DeviceId = identity.DeviceId, Revision = 1,
                    DefinitionJson = JsonSerializer.Serialize(scope), UpdatedBy = Guid.CreateVersion7(), UpdatedAt = nowUtc });
                await db.SaveChangesAsync(token);
            }
            IntegrityItem item = new(IntegrityKey.Create(IntegrityItemKind.File, ["test"]), IntegrityItemKind.File, new string('a', 64));
            (int Bytes, byte[] Digest) measuredIntegrity = IntegrityDigest.MeasureChunk([item]);
            IntegrityChunk? integrity = new(IntegrityChunkCodec.SchemaVersion, Guid.CreateVersion7(), nowUtc, scopeId, 1,
                Guid.CreateVersion7(), 1, nowUtc, IntegrityScanOutcome.Complete, false, null, 0, 1, 1,
                measuredIntegrity.Bytes, IntegrityDigest.Combine([measuredIntegrity.Digest]), [item]);
            byte[] integrityPayload = IntegrityChunkCodec.Serialize(integrity);
            using (HttpResponseMessage accepted = await SendAsync(client, integrityPayload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, accepted.StatusCode);
            using (HttpResponseMessage duplicate = await SendAsync(client, integrityPayload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, duplicate.StatusCode);
            if (rabbitPort is null)
            {
                HostSecurityBatchReady reference = writer.Batches.Single(x => x.BatchId == integrity.BatchId);
                IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = securityDb.ConnectionString }).Build();
                SecurityHost::Vigiloom.Security.SecurityWorkHandler worker = new(config, new SingleHttpClientFactory(hostClient));
                ServiceWork work = new(nameof(HostSecurityBatchReady), JsonSerializer.Serialize(reference), Guid.CreateVersion7().ToString());
                await worker.ExecuteAsync(work, token);
                await worker.ExecuteAsync(work, token);
            }
            else
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                while (true)
                {
                    await using SecurityAnalysisDbContext db = new(securityOptions);
                    await using HostMonitoringDbContext hostState = new(hostOptions);
                    if (await db.IntegrityScans.AnyAsync(x => x.ScopeId == scopeId && x.Status == IntegrityScanStatus.Complete, token) &&
                        !await hostState.HostSecurityBatches.AnyAsync(x => x.BatchId == integrity.BatchId, token)) break;
                    if (DateTime.UtcNow >= deadline) Assert.Fail("RabbitMQ did not deliver the integrity batch.");
                    await Task.Delay(250, token);
                }
            }
            await using (SecurityAnalysisDbContext db = new(securityOptions))
            {
                Assert.AreEqual(1, await db.IntegrityScans.CountAsync(x => x.ScopeId == scopeId && x.Status == IntegrityScanStatus.Complete, token));
                Assert.AreEqual(1L, (await db.IntegrityScopeStates.SingleAsync(x => x.ScopeId == scopeId, token)).CurrentGeneration);
            }
            await using (HostMonitoringDbContext db = new(hostOptions)) Assert.IsFalse(await db.HostSecurityBatches.AnyAsync(x => x.BatchId == integrity.BatchId, token));

            using (HttpClient securityApi = security.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
            {
                securityApi.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
                string path = $"/api/v1/devices/{identity.DeviceId:D}/integrity";
                DeviceIntegrityView? view = await securityApi.GetFromJsonAsync<DeviceIntegrityView>(path, token);
                Assert.AreEqual(integrity.SnapshotId, view!.Scopes.Single(x => x.ScopeId == scopeId).SnapshotId);
                string chunkPath = $"{path}/scopes/{scopeId:D}/snapshots/{integrity.SnapshotId:D}/chunks/0";
                IntegritySnapshotChunkView? savedChunk = await securityApi.GetFromJsonAsync<IntegritySnapshotChunkView>(chunkPath, token);
                Assert.AreEqual(item.Key, savedChunk!.Items.Single().Key);
                using HttpResponseMessage wrongDevice = await securityApi.GetAsync(chunkPath.Replace(identity.DeviceId.ToString("D"), Guid.CreateVersion7().ToString("D")), token);
                Assert.AreEqual(HttpStatusCode.NotFound, wrongDevice.StatusCode);
                securityApi.DefaultRequestHeaders.Authorization = null;
                sessionHandler.Role = "Read only";
                CookieAuthenticationOptions cookieOptions = security.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
                ClaimsIdentity claims = new([new Claim(ClaimTypes.NameIdentifier, sessionHandler.AccountId.ToString("D")),
                    new Claim("AspNet.Identity.SecurityStamp", "stamp")], IdentityConstants.ApplicationScheme);
                string cookie = cookieOptions.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(claims), IdentityConstants.ApplicationScheme));
                securityApi.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={cookie}");
                DeviceIntegrityView? readerView = await securityApi.GetFromJsonAsync<DeviceIntegrityView>(path, token);
                Assert.AreEqual(integrity.SnapshotId, readerView!.Scopes.Single(x => x.ScopeId == scopeId).SnapshotId);
                IntegritySnapshotChunkView? readerChunk = await securityApi.GetFromJsonAsync<IntegritySnapshotChunkView>(chunkPath, token);
                Assert.AreEqual(item.Key, readerChunk!.Items.Single().Key);
            }

            Guid scanId = Guid.CreateVersion7();
            await using (SecurityAnalysisDbContext db = new(securityOptions))
            {
                db.YaraScans.Add(new SecurityHost::Vigiloom.Security.Domain.YaraScan
                {
                    Id = scanId, AgentId = identity.AgentId, DeviceId = identity.DeviceId, RequestedBy = Guid.CreateVersion7(),
                    FilePath = "/tmp/test", Rules = "rule test { condition: true }", MaximumBytes = 1024,
                    TimeoutSeconds = 30, RequestedAt = nowUtc
                });
                await db.SaveChangesAsync(token);
            }
            YaraStartBatch started = new(YaraStartBatchCodec.SchemaVersion, Guid.CreateVersion7(), nowUtc, scanId);
            byte[] startPayload = YaraStartBatchCodec.Serialize(started);
            using (HttpResponseMessage accepted = await SendAsync(client, startPayload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, accepted.StatusCode);
            using (HttpResponseMessage duplicate = await SendAsync(client, startPayload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, duplicate.StatusCode);
            if (rabbitPort is null)
            {
                YaraScanStarted start = Assert.ContainsSingle(writer.Starts);
                IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Security"] = securityDb.ConnectionString }).Build();
                SecurityHost::Vigiloom.Security.SecurityWorkHandler worker = new(config, new SingleHttpClientFactory(hostClient));
                ServiceWork work = new(nameof(YaraScanStarted), JsonSerializer.Serialize(start), Guid.CreateVersion7().ToString());
                await worker.ExecuteAsync(work, token);
            }
            else
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                while (true)
                {
                    await using SecurityAnalysisDbContext db = new(securityOptions);
                    if (await db.YaraScans.AnyAsync(x => x.Id == scanId && x.StartedAt != null, token)) break;
                    if (DateTime.UtcNow >= deadline) Assert.Fail("RabbitMQ did not deliver the YARA start.");
                    await Task.Delay(250, token);
                }
            }
            await using (SecurityAnalysisDbContext db = new(securityOptions))
                Assert.AreEqual(nowUtc, (await db.YaraScans.SingleAsync(x => x.Id == scanId, token)).StartedAt);
        }, outerToken), context.CancellationToken);

    private sealed class SingleHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class DeferredHostHandler(Func<HttpClient> client) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpClient? target = client();
            using HttpRequestMessage forwarded = new(request.Method, new Uri(target.BaseAddress!, request.RequestUri!.PathAndQuery));
            return await target.SendAsync(forwarded, cancellationToken);
        }
    }
    [TestMethod]
    public Task AuthenticatesAndRetriesAfterOperationsCommitted() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> hostOptions = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(hostDb.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            await using (HostMonitoringDbContext db = new(hostOptions))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
                AgentReplayPolicy policy = new();
                policy.InitializeFresh(now);
                policy.BeginCleanupCutover(now);
                db.ReplayPolicies.Add(policy);
                db.Set<AgentSetting>().Add(new AgentSetting { HeartbeatSeconds = 120, UpdatedBy = Guid.CreateVersion7(), UpdatedAt = now });
                await db.SaveChangesAsync(token);
            }
            DbContextOptions<SchedulingDbContext> hostScheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(hostDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(hostScheduling)) await db.Database.MigrateAsync(token);
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(operationsDb.ConnectionString, "operations");
            services.AddModuleSqlServer<CentralLogsDbContext>(operationsDb.ConnectionString, "logs", migrationHistory: "__EFMigrationsHistory_CentralLogs");
            services.AddModuleSqlServer<SchedulingDbContext>(operationsDb.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            await MigrateAsync(provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>(), token);
            await MigrateAsync(provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>(), token);
            await MigrateAsync(provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>(), token);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            AdminSessionHandler operationSession = new() { Role = "Read only" };
            RetentionHandler? operationRetention = new();
            using WebApplicationFactory<Program> operations = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
                web.ConfigureTestServices(configured =>
                {
                    HostWorkers.RemoveBackgroundWork(configured);
                    configured.AddHttpClient("Resources").ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(identity));
                    configured.AddHttpClient("Observability").ConfigurePrimaryHttpMessageHandler(() => operationRetention);
                    configured.AddHttpClient<IdentityCookieValidator>().ConfigurePrimaryHttpMessageHandler(() => operationSession);
                    configured.RemoveAll<IApiCredentialValidation>();
                    configured.AddSingleton<IApiCredentialValidation, CredentialValidation>();
                });
            });
            using HttpClient operationsClient = operations.CreateClient();
            RecordedAgentUpdateTarget targetUpdate = new(Guid.CreateVersion7(), identity.AgentId, Guid.CreateVersion7(), "1.2.3", "win-x64", new string('a', 64), DateTimeOffset.UtcNow);
            CommitThenLoseResponse sink = new(operationsClient);
            SecurityWriter securityWriter = new();
            using WebApplicationFactory<HostMonitoring::Program> host = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("RabbitMQ:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:HostMonitoring"] = hostDb.ConnectionString }));
                web.ConfigureTestServices(configured =>
                {
                    configured.AddHttpClient("resources").ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(identity));
                    configured.AddHttpClient("operations").ConfigurePrimaryHttpMessageHandler(() => operations.Server.CreateHandler());
                    configured.RemoveAll<IRecordedAgentTargetReader>();
                    configured.AddSingleton<IRecordedAgentTargetReader>(new TargetReader(targetUpdate));
                    configured.RemoveAll<IHostLogSink>();
                    configured.AddSingleton<IHostLogSink>(sink);
                    configured.AddSingleton<IHostSecurityWorkWriter>(securityWriter);
                });
            });
            using HttpClient client = host.CreateClient();
            AgentInboxSettingsSnapshot? inboxSettings = await client.GetFromJsonAsync<AgentInboxSettingsSnapshot>("/internal/v1/agent-inbox", token);
            Assert.IsTrue(inboxSettings!.CleanupReady);
            using (HttpResponseMessage preview = await client.PostAsJsonAsync("/internal/v1/agent-inbox/preview",
                new InboxPreviewCommand(new(43200, inboxSettings.RetentionDays, inboxSettings.Version), Guid.CreateVersion7()), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
                Assert.AreEqual(43200, (await preview.Content.ReadFromJsonAsync<AgentInboxSettingsPreview>(cancellationToken: token))!.ReplaySeconds);
            }
            using (HttpResponseMessage retired = await client.GetAsync("/internal/v1/host-metrics/retention", token))
                Assert.AreEqual(HttpStatusCode.NotFound, retired.StatusCode);
            using (HttpResponseMessage unauthorizedSettings = await client.GetAsync("/api/v1/agent-management/settings/platform", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorizedSettings.StatusCode);
            using (HttpResponseMessage unauthorizedHeartbeat = await client.PostAsync("/api/v1/agent/heartbeat", null, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorizedHeartbeat.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
            using (HttpResponseMessage settings = await client.GetAsync("/api/v1/agent/settings", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode);
                AgentSettingsSnapshot? snapshot = await settings.Content.ReadFromJsonAsync<AgentSettingsSnapshot>(cancellationToken: token);
                Assert.AreEqual(120, snapshot!.Settings.HeartbeatSeconds);
                using HttpRequestMessage unchangedRequest = new(HttpMethod.Get, "/api/v1/agent/settings");
                unchangedRequest.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(settings.Headers.ETag!.Tag, isWeak: true));
                using HttpResponseMessage unchanged = await client.SendAsync(unchangedRequest, token);
                Assert.AreEqual(HttpStatusCode.NotModified, unchanged.StatusCode);
            }
            Guid epoch = Guid.CreateVersion7();
            AgentQueueSessionRequest firstSession = new(null, epoch);
            using (HttpResponseMessage session = await client.PostAsJsonAsync("/api/v1/agent/queue-session", firstSession, token))
                Assert.AreEqual(HttpStatusCode.NoContent, session.StatusCode);
            using (HttpResponseMessage retry = await client.PostAsJsonAsync("/api/v1/agent/queue-session", firstSession, token))
                Assert.AreEqual(HttpStatusCode.NoContent, retry.StatusCode);
            using (HttpResponseMessage conflict = await client.PostAsJsonAsync("/api/v1/agent/queue-session", new AgentQueueSessionRequest(null, Guid.CreateVersion7()), token))
                Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
            using (HttpResponseMessage current = await client.GetAsync("/api/v1/agent/queue-session", token))
            {
                Assert.IsTrue(current.Headers.CacheControl?.NoStore);
                Assert.AreEqual(epoch, (await current.Content.ReadFromJsonAsync<AgentQueueSession>(cancellationToken: token))!.Epoch);
            }
            using (StringContent duplicate = new("{\"version\":1,\"version\":1,\"queue\":null}", System.Text.Encoding.UTF8, "application/json"))
            using (HttpResponseMessage rejected = await client.PostAsync("/api/v1/agent/heartbeat", duplicate, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
            using (ByteArrayContent oversized = new(new byte[AgentHeartbeatReport.MaximumBytes + 1]))
            using (HttpResponseMessage rejected = await client.PostAsync("/api/v1/agent/heartbeat", oversized, token))
                Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
            using (UnknownLengthContent oversized = new(AgentHeartbeatReport.MaximumBytes + 1))
            using (HttpResponseMessage rejected = await client.PostAsync("/api/v1/agent/heartbeat", oversized, token))
                Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
            using (HttpResponseMessage heartbeat = await client.PostAsJsonAsync("/api/v1/agent/heartbeat", new AgentHeartbeatReport(1, epoch, 1, null), token))
                Assert.AreEqual(HttpStatusCode.NoContent, heartbeat.StatusCode);
            AgentUpdateResult update = new(Guid.CreateVersion7(), targetUpdate.UpdateId, targetUpdate.PackageId, targetUpdate.ManifestSha256, 1,
                AgentUpdateResultKind.Succeeded, DateTimeOffset.UtcNow, false, null);
            using (HttpResponseMessage result = await client.PostAsJsonAsync("/api/v1/agent/update-results", update, token))
                Assert.AreEqual(HttpStatusCode.NoContent, result.StatusCode);
            AgentVersionObservation? updateStatus = await client.GetFromJsonAsync<AgentVersionObservation>($"/internal/v1/agents/{identity.AgentId:D}/update-status", token);
            Assert.AreEqual("1.2.3", updateStatus!.LatestResult!.PackageVersion);
            Assert.AreEqual(epoch, (await client.GetFromJsonAsync<AgentQueueSession>("/api/v1/agent/queue-session", token))!.Epoch);
            AgentQueueCapacityCommand capacityCommand = new(new AgentQueueCapacityUpdate(new AgentQueueCapacityOverrides(128L * 1024 * 1024, null), ""), Guid.CreateVersion7());
            using (HttpResponseMessage updated = await client.PostAsJsonAsync($"/internal/v1/agent-queue-capacity/devices/{identity.DeviceId:D}", capacityCommand, token))
                Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode);
            AgentQueueCapacitySnapshot? capacity = await client.GetFromJsonAsync<AgentQueueCapacitySnapshot>("/api/v1/agent/queue-capacity", token);
            Assert.AreEqual(128L * 1024 * 1024, capacity!.Capacity.PayloadBytes);
            AgentMetricSettingsCommand metricCommand = new(new AgentMetricSettingsUpdate(new AgentMetricSettingsOverrides(45, null), ""), Guid.CreateVersion7());
            using (HttpResponseMessage updated = await client.PostAsJsonAsync($"/internal/v1/agent-metric-settings/devices/{identity.DeviceId:D}", metricCommand, token))
                Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode);
            using (HttpResponseMessage metricResponse = await client.GetAsync("/api/v1/agent/metric-settings", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, metricResponse.StatusCode);
                AgentMetricSettingsSnapshot? snapshot = await metricResponse.Content.ReadFromJsonAsync<AgentMetricSettingsSnapshot>(cancellationToken: token);
                Assert.AreEqual(45, snapshot!.Settings.HostIntervalSeconds);
                using HttpRequestMessage unchangedRequest = new(HttpMethod.Get, "/api/v1/agent/metric-settings");
                unchangedRequest.Headers.IfNoneMatch.Add(metricResponse.Headers.ETag!);
                using HttpResponseMessage unchanged = await client.SendAsync(unchangedRequest, token);
                Assert.AreEqual(HttpStatusCode.NotModified, unchanged.StatusCode);
            }
            HostLogSourceCreateCommand logSourceCommand = new(new(AgentLogSourceKind.Journal, "system", "local", true, null), Guid.CreateVersion7());
            HostLogSourceView savedLogSource;
            using (HttpResponseMessage created = await client.PostAsJsonAsync($"/internal/v1/devices/{identity.DeviceId:D}/log-sources", logSourceCommand, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
                savedLogSource = (await created.Content.ReadFromJsonAsync<HostLogConfigurationResult>(cancellationToken: token))!.Source!;
            }
            string logRevision;
            using (HttpResponseMessage settings = await client.GetAsync("/api/v1/agent/log-settings", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode);
                AgentLogSettingsSnapshot? snapshot = await settings.Content.ReadFromJsonAsync<AgentLogSettingsSnapshot>(cancellationToken: token);
                Assert.AreEqual(savedLogSource.Settings.SourceId, Assert.ContainsSingle(snapshot!.Sources).SourceId);
                logRevision = snapshot.Revision;
                using HttpRequestMessage unchangedRequest = new(HttpMethod.Get, "/api/v1/agent/log-settings");
                unchangedRequest.Headers.IfNoneMatch.Add(settings.Headers.ETag!);
                using HttpResponseMessage unchanged = await client.SendAsync(unchangedRequest, token);
                Assert.AreEqual(HttpStatusCode.NotModified, unchanged.StatusCode);
            }
            AgentQueueSnapshot queue = new(0, 0, 0, capacity.Capacity.PayloadBytes, capacity.Capacity.BatchCount);
            AgentQueueCapacityReport capacityReport = new(capacity, DateTimeOffset.UtcNow, null);
            AgentLogSourceObservation[] observations = Enumerable.Range(0, 256).Select(_ =>
                new AgentLogSourceObservation(Guid.CreateVersion7(), Guid.CreateVersion7(), AgentLogSourceState.End, DateTimeOffset.UtcNow, 0)).ToArray();
            using (HttpResponseMessage heartbeat = await client.PostAsJsonAsync("/api/v1/agent/heartbeat", new AgentHeartbeatReport(1, epoch, 2, queue, CapacityConfiguration: capacityReport, LogStatus: new(logRevision, false, observations), InventoryConfiguration: new(null, null, null), IntegrityConfiguration: new(null, null, null, null), BaselineConfiguration: new(null, null, DateTimeOffset.UtcNow, null), Runtime: new("1.2.3", "win-x64")), token))
                Assert.AreEqual(HttpStatusCode.NoContent, heartbeat.StatusCode);
            HostLogStatusView? logStatus = await client.GetFromJsonAsync<HostLogStatusView>($"/internal/v1/devices/{identity.DeviceId:D}/agent-log-status", token);
            Assert.AreEqual(logRevision, logStatus!.Report.Revision);
            Assert.AreSequenceEqual(observations, logStatus.Report.Sources);
            SecurityObservation? securityStatus = await client.GetFromJsonAsync<SecurityObservation>($"/internal/v1/devices/{identity.DeviceId:D}/agent-security-observation", token);
            Assert.AreEqual(identity.AgentId, securityStatus!.Agent!.Id);
            Assert.AreEqual(epoch, securityStatus.Agent.InventoryConfigurationEpoch);
            Assert.AreEqual(epoch, securityStatus.Agent.IntegrityConfigurationEpoch);
            Assert.IsNotNull(securityStatus.Agent.BaselineConfigurationJson);
            using (HttpResponseMessage usage = await client.PostAsJsonAsync("/internal/v1/agent-package-usage", new AgentPackageUsageRequest("1.2.3", "win-x64"), token))
                Assert.IsTrue((await usage.Content.ReadFromJsonAsync<AgentPackageUsageResponse>(cancellationToken: token))!.InUse);
            using (HttpResponseMessage usage = await client.PostAsJsonAsync("/internal/v1/agent-package-usage", new AgentPackageUsageRequest("9.9.9", "win-x64"), token))
                Assert.IsFalse((await usage.Content.ReadFromJsonAsync<AgentPackageUsageResponse>(cancellationToken: token))!.InUse);
            AgentSettingsCommand command = new(new AgentSettingsUpdate(new AgentSettingsOverrides(90, null, null), ""), Guid.CreateVersion7());
            using (HttpResponseMessage updated = await client.PostAsJsonAsync($"/internal/v1/agent-settings/devices/{identity.DeviceId:D}", command, token))
                Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode);
            using (HttpResponseMessage effective = await client.GetAsync("/api/v1/agent/settings", token))
                Assert.AreEqual(90, (await effective.Content.ReadFromJsonAsync<AgentSettingsSnapshot>(cancellationToken: token))!.Settings.HeartbeatSeconds);
            client.DefaultRequestHeaders.Authorization = null;
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            AgentMetricPoint metric = new(Guid.CreateVersion7(), nowUtc, AgentMetricKind.CpuTotalPercent, "cpu", null, 25);
            AgentMetricBatch metricBatch = new(AgentMetricBatchCodec.SchemaVersion, Guid.CreateVersion7(), nowUtc, [metric]);
            byte[] metricPayload = AgentMetricBatchCodec.Serialize(metricBatch);
            foreach (int extra in new[] { 0, 1 })
            {
                // Invalid JSON at the exact limit reaches validation. One byte over must be rejected while decoding.
                using MemoryStream wire = new();
                using (GZipStream gzip = new(wire, CompressionLevel.Fastest, leaveOpen: true))
                    await gzip.WriteAsync(new byte[AgentBatchCodec.MaximumBytes + extra], token);
                using HttpRequestMessage boundary = new(HttpMethod.Post, "/api/v1/agent/batches") { Content = new ByteArrayContent(wire.ToArray()) };
                boundary.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                boundary.Content.Headers.ContentEncoding.Add("gzip");
                boundary.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
                using HttpResponseMessage response = await client.SendAsync(boundary, token);
                Assert.AreEqual(extra == 0 ? HttpStatusCode.BadRequest : HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            }
            using (MemoryStream compressed = new())
            {
                using (GZipStream gzip = new(compressed, CompressionMode.Compress, leaveOpen: true)) await gzip.WriteAsync(metricPayload, token);
                using HttpRequestMessage request = new(HttpMethod.Post, "/api/v1/agent/batches") { Content = new ByteArrayContent(compressed.ToArray()) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Content.Headers.ContentEncoding.Add("gzip");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
                using HttpResponseMessage response = await client.SendAsync(request, token);
                Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            }
            string from = Uri.EscapeDataString(nowUtc.AddMinutes(-1).ToString("O"));
            string until = Uri.EscapeDataString(nowUtc.AddMinutes(1).ToString("O"));
            HostMetricPage? metrics = await client.GetFromJsonAsync<HostMetricPage>($"/internal/v1/devices/{identity.DeviceId:D}/host-metrics?from={from}&until={until}", token);
            Assert.AreEqual(25d, Assert.ContainsSingle(metrics!.Items).Value);
            Guid yaraId = Guid.CreateVersion7();
            byte[] yara = YaraResultBatchCodec.Serialize(new(YaraResultBatchCodec.SchemaVersion, yaraId, nowUtc,
                new(YaraScanOutcome.Completed, "match", "", false, nowUtc)));
            using (HttpResponseMessage yaraResponse = await SendAsync(client, yara, "valid", token))
                Assert.AreEqual(HttpStatusCode.NoContent, yaraResponse.StatusCode);
            using (HttpResponseMessage duplicateYara = await SendAsync(client, yara, "valid", token))
                Assert.AreEqual(HttpStatusCode.NoContent, duplicateYara.StatusCode);
            Assert.AreEqual("yara", Assert.ContainsSingle(securityWriter.Batches).Kind);
            await using (HostMonitoringDbContext verify = new(hostOptions))
                Assert.AreSequenceEqual(yara, (await verify.HostSecurityBatches.SingleAsync(x => x.BatchId == yaraId, token)).Payload);
            HostMetricThresholdQuery series = new(identity.DeviceId, identity.AgentId, AgentMetricKind.CpuTotalPercent, "cpu", null);
            HostMetricThresholdCommand thresholdCommand = new(series, new(true, HostMetricComparison.AtLeast, 20, 120, ""), Guid.CreateVersion7());
            using (HttpResponseMessage savedThreshold = await client.PostAsJsonAsync("/internal/v1/host-threshold/update", thresholdCommand, token))
                Assert.AreEqual(HttpStatusCode.OK, savedThreshold.StatusCode);
            using (HttpResponseMessage evaluated = await client.PostAsJsonAsync("/internal/v1/host-threshold/query", series, token))
                Assert.AreEqual(HostMetricThresholdState.Exceeded, (await evaluated.Content.ReadFromJsonAsync<HostMetricThresholdStatus>(cancellationToken: token))!.State);
            OperationAuditQuery auditQuery = new(nowUtc.AddMinutes(-5), nowUtc.AddMinutes(5));
            foreach ((AuditFeedSource source, AuditFeedAction action) in new[]
            {
                (AuditFeedSource.AgentSettings, AuditFeedAction.AgentSettingsChanged),
                (AuditFeedSource.AgentQueueCapacity, AuditFeedAction.AgentQueueCapacityChanged),
                (AuditFeedSource.AgentMetricSettings, AuditFeedAction.AgentMetricSettingsChanged),
                (AuditFeedSource.HostMetricThresholds, AuditFeedAction.HostMetricThresholdChanged),
                (AuditFeedSource.HostLogSources, AuditFeedAction.HostLogSourceCreated)
            })
            {
                using HttpResponseMessage auditResponse = await client.PostAsJsonAsync("/internal/v1/audit/query", new AuditFeedRequest(source, auditQuery), token);
                Assert.AreEqual(HttpStatusCode.OK, auditResponse.StatusCode);
                AuditFeedPage? audit = await auditResponse.Content.ReadFromJsonAsync<AuditFeedPage>(cancellationToken: token);
                Assert.Contains(x => x.Action == action && x.SubjectId == identity.DeviceId, audit!.Items);
            }
            AgentLogRecord item = new(Guid.CreateVersion7(), nowUtc, "host event", null, null, null, null, null);
            AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), nowUtc,
                Guid.CreateVersion7(), AgentLogSourceKind.Journal, "System", 1, [item]);
            byte[] payload = AgentLogBatchCodec.Serialize(batch);
            AgentReceiverSnapshot? beforePending = await client.GetFromJsonAsync<AgentReceiverSnapshot>("/internal/v1/agent-receiver/status", token);
            Assert.IsNotNull(beforePending!.LastCommittedBatchAt);
            using (HttpResponseMessage unauthorized = await SendAsync(client, payload, null, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            using (HttpResponseMessage trailingSlash = await client.PostAsync("/api/v1/agent/batches/", new ByteArrayContent(payload), token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, trailingSlash.StatusCode);
            using (HttpResponseMessage lost = await SendAsync(client, payload, "valid", token)) Assert.AreEqual(HttpStatusCode.ServiceUnavailable, lost.StatusCode);
            AgentReceiverSnapshot? whilePending = await client.GetFromJsonAsync<AgentReceiverSnapshot>("/internal/v1/agent-receiver/status", token);
            Assert.AreEqual(beforePending.LastCommittedBatchAt, whilePending!.LastCommittedBatchAt);
            using (HttpResponseMessage repeated = await SendAsync(client, payload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, repeated.StatusCode);
            AgentReceiverSnapshot? afterDelivery = await client.GetFromJsonAsync<AgentReceiverSnapshot>("/internal/v1/agent-receiver/status", token);
            Assert.IsTrue(afterDelivery!.LastCommittedBatchAt >= beforePending.LastCommittedBatchAt);
            using (HttpResponseMessage already = await SendAsync(client, payload, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, already.StatusCode);
            await using CentralLogsDbContext logs = await provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await logs.HostLogs.CountAsync(token));
            await using OperationsDbContext auditDb = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token);
            int auditCount = await auditDb.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.AuditEvents").SingleAsync(token);
            using (HttpClient publicClient = operations.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
            {
                using (HttpResponseMessage denied = await publicClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/host-logs?from={from}&until={until}", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                publicClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
                using (HttpResponseMessage deniedAgent = await publicClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/host-logs?from={from}&until={until}", token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, deniedAgent.StatusCode);
                publicClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
                HostLogPage? page = await publicClient.GetFromJsonAsync<HostLogPage>($"/api/v1/devices/{identity.DeviceId:D}/host-logs?from={from}&until={until}", token);
                Assert.IsNotNull(page);
                Assert.HasCount(1, page.Items);
                Assert.AreEqual(item.Content, page.Items[0].Content);
                Assert.AreEqual(14, page.RetentionDays);
                publicClient.DefaultRequestHeaders.Authorization = null;
                CookieAuthenticationOptions operationsCookieOptions = operations.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
                ClaimsIdentity claims = new([new Claim(ClaimTypes.NameIdentifier, operationSession.AccountId.ToString("D")),
                    new Claim("AspNet.Identity.SecurityStamp", "stamp")], IdentityConstants.ApplicationScheme);
                string cookie = operationsCookieOptions.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(claims), IdentityConstants.ApplicationScheme));
                publicClient.DefaultRequestHeaders.Add("Cookie", $"{operationsCookieOptions.Cookie.Name}={cookie}");
                operationRetention.Days = 10;
                using (HttpResponseMessage reader = await publicClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/host-logs?from={from}&until={until}", token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, reader.StatusCode);
                    Assert.IsTrue(reader.Headers.CacheControl!.NoStore);
                    HostLogPage? history = await reader.Content.ReadFromJsonAsync<HostLogPage>(cancellationToken: token);
                    Assert.AreEqual(10, history!.RetentionDays);
                    Assert.AreEqual(item.Content, Assert.ContainsSingle(history.Items).Content);
                }
                using HttpResponseMessage invalid = await publicClient.GetAsync($"/api/v1/devices/{Guid.CreateVersion7():D}/host-logs?from={until}&until={from}", token);
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            }
            Assert.AreEqual(auditCount + 2, await auditDb.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM operations.AuditEvents").SingleAsync(token));
            await using HostMonitoringDbContext check = new(hostOptions);
            Assert.AreEqual(120, (await check.AgentStatuses.SingleAsync(token)).HeartbeatSafetyIntervalSeconds);
            Assert.IsFalse(await check.ReceivedBatches.AnyAsync(x => EF.Property<bool>(x, "PendingDelivery"), token));
            Assert.AreEqual(1, await check.HostMetrics.CountAsync(token));
            Assert.AreEqual(2, sink.Calls);

            const string xml = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Channel>Security</Channel></System><EventData><Data Name='User'>帳號</Data></EventData></Event>";
            AgentLogBatch events = batch with { BatchId = Guid.CreateVersion7(), SourceId = Guid.CreateVersion7(),
                SourceKind = AgentLogSourceKind.WindowsEvent, Items = Enumerable.Range(0, 8)
                    .Select(_ => item with { MessageId = Guid.CreateVersion7(), Content = xml }).ToArray() };
            byte[] original = AgentLogBatchCodec.Serialize(events);
            byte[]? packed = WindowsEventBatch.Pack(events, original);
            Assert.IsNotNull(packed);
            using (MemoryStream stream = new())
            {
                using (GZipStream gzip = new(stream, CompressionMode.Compress, leaveOpen: true)) await gzip.WriteAsync(packed, token);
                using HttpRequestMessage request = new(HttpMethod.Post, "/api/v1/agent/batches") { Content = new ByteArrayContent(stream.ToArray()) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Content.Headers.ContentEncoding.Add(WindowsEventBatch.Coding);
                request.Content.Headers.ContentEncoding.Add("gzip");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
                using HttpResponseMessage response = await client.SendAsync(request, token);
                Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            }
            using (HttpResponseMessage retry = await SendAsync(client, original, "valid", token))
                Assert.AreEqual(HttpStatusCode.NoContent, retry.StatusCode);
            Assert.AreEqual(3, sink.Calls);
            Assert.AreEqual(8, await logs.HostLogs.CountAsync(x => x.LayoutId != null, token));

            AdminSessionHandler? thresholdSession = new();
            using WebApplicationFactory<HostMonitoring::Program> proxiedHost = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
            {
                web.UseUrls("http://127.0.0.1:0");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("RabbitMQ:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:HostMonitoring"] = hostDb.ConnectionString,
                    ["Vigiloom:Gateway:TrustedProxies:0"] = "127.0.0.1"
                }));
                web.ConfigureTestServices(configured =>
                {
                    configured.AddHttpClient("resources").ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(identity));
                    configured.AddHttpClient<IdentityCookieValidator>().ConfigurePrimaryHttpMessageHandler(() => thresholdSession);
                    configured.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new IntegritySettingsHandler());
                    configured.AddSingleton<IOutboxHandler>(new TestEventOutboxHandler());
                    configured.RemoveAll<IApiCredentialValidation>();
                    configured.AddSingleton<IApiCredentialValidation, CredentialValidation>();
                });
            });
            proxiedHost.UseKestrel(0);
            using HttpClient proxyClient = proxiedHost.CreateClient();
            proxyClient.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
            using (JsonDocument? apiDocument = await proxyClient.GetFromJsonAsync<JsonDocument>("/openapi/v1.json", token))
            {
                JsonElement paths = apiDocument!.RootElement.GetProperty("paths");
                JsonElement agentSettings = paths.GetProperty("/api/v1/agent/log-settings").GetProperty("get");
                Assert.IsTrue(agentSettings.GetProperty("security")[0].TryGetProperty("AgentBearer", out _));
                Assert.IsTrue(agentSettings.GetProperty("responses").TryGetProperty("304", out _));
                JsonElement create = paths.GetProperty("/api/v1/agent-management/devices/{deviceId}/log-sources").GetProperty("post");
                Assert.IsTrue(create.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
                Assert.IsTrue(create.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
                Assert.IsTrue(create.GetProperty("responses").TryGetProperty("201", out _));
                JsonElement settingsOperation = paths.GetProperty("/api/v1/agent-management/settings/devices/{deviceId}").GetProperty("put");
                Assert.IsTrue(settingsOperation.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
                Assert.IsTrue(settingsOperation.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
                Assert.IsTrue(settingsOperation.GetProperty("responses").TryGetProperty("409", out _));
            }
            string logSourcesPath = $"/api/v1/agent-management/devices/{identity.DeviceId:D}/log-sources/";
            using (HttpResponseMessage anonymous = await proxyClient.GetAsync(logSourcesPath, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (HttpResponseMessage anonymous = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/agent-status", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            proxyClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
            using (HttpResponseMessage agentCredential = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/agent-status", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, agentCredential.StatusCode);
            using (HttpResponseMessage anonymous = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/agent-queue-capacity-status", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (HttpResponseMessage anonymous = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/host-metrics?from={from}&until={until}", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (HttpResponseMessage anonymous = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/host-metrics/series?from={from}&until={until}&kind=CpuTotalPercent", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (HttpResponseMessage anonymous = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/host-metrics/aggregate?agentId={identity.AgentId:D}&from={from}&until={until}&kind=CpuTotalPercent&source=cpu&bucketSeconds=60", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            proxyClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
            using (HttpResponseMessage denied = await proxyClient.GetAsync("/api/v1/agent/queue-capacity", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (HttpResponseMessage capacityRead = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/agent-queue-capacity", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, capacityRead.StatusCode);
                Assert.IsTrue(capacityRead.Headers.CacheControl?.NoStore);
            }
            using (HttpResponseMessage response = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/agent-settings", token))
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            using (HttpResponseMessage agentStatus = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/agent-status", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, agentStatus.StatusCode);
                Assert.IsTrue(agentStatus.Headers.CacheControl?.NoStore);
                Assert.AreEqual(AgentConnectionState.Online, (await agentStatus.Content.ReadFromJsonAsync<AgentConnectionStatus>(cancellationToken: token))!.State);
            }
            using (HttpResponseMessage missing = await proxyClient.GetAsync($"/api/v1/devices/{Guid.CreateVersion7():D}/agent-status", token))
                Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            AgentSettingsStatus? settingsStatus = await proxyClient.GetFromJsonAsync<AgentSettingsStatus>($"/api/v1/devices/{identity.DeviceId:D}/agent-settings-status", token);
            Assert.AreEqual(AgentSettingsApplyState.WaitingForReport, settingsStatus!.State);
            AgentQueueCapacityStatus? capacityStatus = await proxyClient.GetFromJsonAsync<AgentQueueCapacityStatus>($"/api/v1/devices/{identity.DeviceId:D}/agent-queue-capacity-status", token);
            Assert.AreEqual(AgentSettingsApplyState.Applied, capacityStatus!.State);
            using (HttpResponseMessage integrityResponse = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/integrity/settings-status", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, integrityResponse.StatusCode);
                Assert.IsTrue(integrityResponse.Headers.CacheControl?.NoStore);
                IntegritySettingsStatus? integrity = await integrityResponse.Content.ReadFromJsonAsync<IntegritySettingsStatus>(cancellationToken: token);
                Assert.IsNotNull(integrity);
                Assert.AreEqual(identity.DeviceId, integrity.DeviceId);
                Assert.AreEqual(IntegritySettingsSnapshot.Create([], 0).Revision, integrity.DesiredRevision);
            }
            using (HttpResponseMessage inventoryResponse = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/inventory-settings-status", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, inventoryResponse.StatusCode);
                Assert.IsTrue(inventoryResponse.Headers.CacheControl?.NoStore);
                InventorySettingsStatus? inventory = await inventoryResponse.Content.ReadFromJsonAsync<InventorySettingsStatus>(cancellationToken: token);
                Assert.IsNotNull(inventory);
                Assert.AreEqual(identity.DeviceId, inventory.DeviceId);
                Assert.AreEqual(InventorySettings.Default, inventory.Desired.Settings);
            }
            HostMetricPage? publicMetrics = await proxyClient.GetFromJsonAsync<HostMetricPage>($"/api/v1/devices/{identity.DeviceId:D}/host-metrics?from={from}&until={until}", token);
            Assert.IsNotNull(publicMetrics);
            Assert.AreEqual(25d, Assert.ContainsSingle(publicMetrics.Items).Value);
            string metricsPath = $"/api/v1/devices/{identity.DeviceId:D}/host-metrics";
            using (HttpResponseMessage response = await proxyClient.GetAsync($"{metricsPath}/series?from={from}&until={until}&kind=CpuTotalPercent", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore);
                HostMetricSeriesPage? metricSeries = await response.Content.ReadFromJsonAsync<HostMetricSeriesPage>(cancellationToken: token);
                Assert.AreEqual(new HostMetricSeries(identity.AgentId, "cpu", null), Assert.ContainsSingle(metricSeries!.Items));
            }
            using (HttpResponseMessage response = await proxyClient.GetAsync($"{metricsPath}/aggregate?agentId={identity.AgentId:D}&from={from}&until={until}&kind=CpuTotalPercent&source=cpu&bucketSeconds=60", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            }
            string emptyFrom = Uri.EscapeDataString(nowUtc.AddMinutes(-10).ToString("O"));
            string emptyUntil = Uri.EscapeDataString(nowUtc.AddMinutes(-9).ToString("O"));
            HostMetricAggregate? emptyAggregate = await proxyClient.GetFromJsonAsync<HostMetricAggregate>($"{metricsPath}/aggregate?agentId={identity.AgentId:D}&from={emptyFrom}&until={emptyUntil}&kind=CpuTotalPercent&source=cpu&bucketSeconds=60", token);
            Assert.IsEmpty(emptyAggregate!.Buckets);
            using (HttpResponseMessage invalid = await proxyClient.GetAsync($"{metricsPath}/series?from={from}&until={until}&kind=CpuTotalPercent&page=-1", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (HttpResponseMessage invalid = await proxyClient.GetAsync($"{metricsPath}?from={from}&until={until}&cursor=bad", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (HttpResponseMessage invalid = await proxyClient.GetAsync($"{metricsPath}/aggregate?agentId={identity.AgentId:D}&from={from}&until={until}&kind=CpuTotalPercent&source=cpu&bucketSeconds=0", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (HttpResponseMessage missing = await proxyClient.GetAsync($"{metricsPath}/aggregate?agentId={Guid.CreateVersion7():D}&from={from}&until={until}&kind=CpuTotalPercent&source=cpu&bucketSeconds=60", token))
                Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            HostMetricThresholdStatus? publicThreshold = await proxyClient.GetFromJsonAsync<HostMetricThresholdStatus>($"/api/v1/devices/{identity.DeviceId:D}/host-metric-threshold?agentId={identity.AgentId:D}&kind=CpuTotalPercent&source=cpu", token);
            Assert.AreEqual(HostMetricThresholdState.Exceeded, publicThreshold!.State);
            string? thresholdUrl = $"/api/v1/devices/{identity.DeviceId:D}/host-metric-threshold?agentId={identity.AgentId:D}&kind=CpuTotalPercent&source=cpu";
            HostMetricThresholdInput thresholdInput = new(true, HostMetricComparison.AtLeast, 30, 120, publicThreshold.Threshold!.Version);
            proxyClient.DefaultRequestHeaders.Authorization = null;
            CookieAuthenticationOptions cookieOptions = proxiedHost.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
            ClaimsIdentity adminIdentity = new([new Claim(ClaimTypes.NameIdentifier, thresholdSession.AccountId.ToString("D")),
                new Claim("AspNet.Identity.SecurityStamp", "stamp")], IdentityConstants.ApplicationScheme);
            string adminCookie = cookieOptions.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(adminIdentity), IdentityConstants.ApplicationScheme));
            proxyClient.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={adminCookie}");
            HostLogSourceCreate logSourceInput = new(AgentLogSourceKind.Journal, "audit-test", "local", true, null);
            using (HttpResponseMessage missingCsrf = await proxyClient.PostAsJsonAsync(logSourcesPath, logSourceInput, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            const string inboxPath = "/api/v1/settings/agent-inbox";
            AgentInboxSettingsSnapshot? inboxBefore = await proxyClient.GetFromJsonAsync<AgentInboxSettingsSnapshot>(inboxPath, token);
            Assert.IsTrue(inboxBefore!.CleanupReady);
            AgentInboxPreviewRequest inboxInput = new(3600, 2, inboxBefore.Version);
            string capacityAdminPath = $"/api/v1/agent-management/queue-capacity/devices/{identity.DeviceId:D}";
            AgentQueueCapacityView? capacityView = await proxyClient.GetFromJsonAsync<AgentQueueCapacityView>(capacityAdminPath, token);
            AgentQueueCapacityUpdate capacityUpdate = new(new(1048576, 100), capacityView!.Version);
            string settingsAdminPath = $"/api/v1/agent-management/settings/devices/{identity.DeviceId:D}";
            AgentSettingsView? settingsBefore = await proxyClient.GetFromJsonAsync<AgentSettingsView>(settingsAdminPath, token);
            Assert.IsNotNull(settingsBefore);
            AgentSettingsUpdate settingsUpdate = new(new(60, null, null), settingsBefore.Version);
            using (HttpResponseMessage missingCsrf = await proxyClient.PutAsJsonAsync(settingsAdminPath, settingsUpdate, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            using (HttpResponseMessage missingCsrf = await proxyClient.PutAsJsonAsync(capacityAdminPath, capacityUpdate, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            using (HttpResponseMessage missingCsrf = await proxyClient.PostAsJsonAsync(inboxPath + "/preview", inboxInput, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            using (HttpResponseMessage missingCsrf = await proxyClient.PutAsJsonAsync(thresholdUrl, thresholdInput, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            DefaultHttpContext? antiContext = new() { RequestServices = proxiedHost.Services, User = new ClaimsPrincipal(adminIdentity) };
            antiContext.Request.Scheme = "https";
            AntiforgeryTokenSet anti = proxiedHost.Services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(antiContext);
            string antiCookie = antiContext.Response.Headers.SetCookie.Single()!.Split(';')[0];
            proxyClient.DefaultRequestHeaders.Remove("Cookie");
            proxyClient.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={adminCookie}; {antiCookie}");
            proxyClient.DefaultRequestHeaders.Add("RequestVerificationToken", anti.RequestToken);
            using (HttpResponseMessage changedSettings = await proxyClient.PutAsJsonAsync(settingsAdminPath, settingsUpdate, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, changedSettings.StatusCode);
                AgentSettingsView? savedSettings = await changedSettings.Content.ReadFromJsonAsync<AgentSettingsView>(cancellationToken: token);
                Assert.AreEqual(60, savedSettings!.Effective.Settings.HeartbeatSeconds);
                Assert.AreNotEqual(settingsBefore.Version, savedSettings.Version);
            }
            using (HttpResponseMessage staleSettings = await proxyClient.PutAsJsonAsync(settingsAdminPath, settingsUpdate, token))
                Assert.AreEqual(HttpStatusCode.Conflict, staleSettings.StatusCode);
            using (HttpResponseMessage invalidSettings = await proxyClient.PutAsJsonAsync(settingsAdminPath, new AgentSettingsUpdate(new(1, null, null), settingsBefore.Version), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidSettings.StatusCode);
            using (HttpResponseMessage missingDevice = await proxyClient.GetAsync($"/api/v1/agent-management/settings/devices/{Guid.CreateVersion7():D}", token))
                Assert.AreEqual(HttpStatusCode.NotFound, missingDevice.StatusCode);
            await using (HostMonitoringDbContext audit = new(hostOptions))
                Assert.IsTrue(await audit.Set<AgentSettingAudit>().AnyAsync(x => x.ActorId == thresholdSession.AccountId &&
                    x.DeviceId == identity.DeviceId && x.EffectiveHeartbeatSeconds == 60, token));
            HostLogSourceView createdLogSource;
            using (HttpResponseMessage invalidLogSource = await proxyClient.PostAsJsonAsync(logSourcesPath, new { }, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidLogSource.StatusCode);
            using (HttpResponseMessage created = await proxyClient.PostAsJsonAsync(logSourcesPath, logSourceInput, token))
            {
                Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
                createdLogSource = (await created.Content.ReadFromJsonAsync<HostLogSourceView>(cancellationToken: token))!;
                Assert.IsNotNull(createdLogSource);
                Assert.IsTrue(created.Headers.Location!.OriginalString.EndsWith(createdLogSource.Settings.SourceId.ToString("D"), StringComparison.OrdinalIgnoreCase));
            }
            string logSourcePath = logSourcesPath + createdLogSource.Settings.SourceId.ToString("D");
            HostLogSourceUpdate updateLogSource = new("renamed", false, null, createdLogSource.Version);
            HostLogSourceView updatedLogSource;
            using (HttpResponseMessage updated = await proxyClient.PutAsJsonAsync(logSourcePath, updateLogSource, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode);
                updatedLogSource = (await updated.Content.ReadFromJsonAsync<HostLogSourceView>(cancellationToken: token))!;
            }
            using (HttpResponseMessage stale = await proxyClient.PutAsJsonAsync(logSourcePath, updateLogSource, token))
                Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            using (HttpResponseMessage retired = await proxyClient.PostAsJsonAsync(logSourcePath + "/retire", new HostLogSourceRetire(updatedLogSource.Version), token))
                Assert.AreEqual(HttpStatusCode.OK, retired.StatusCode);
            using (HttpResponseMessage savedCapacity = await proxyClient.PutAsJsonAsync(capacityAdminPath, capacityUpdate, token))
                Assert.AreEqual(HttpStatusCode.OK, savedCapacity.StatusCode);
            using (HttpResponseMessage staleCapacity = await proxyClient.PutAsJsonAsync(capacityAdminPath, capacityUpdate, token))
                Assert.AreEqual(HttpStatusCode.Conflict, staleCapacity.StatusCode);
            using (HttpResponseMessage invalidCapacity = await proxyClient.PutAsJsonAsync(capacityAdminPath, new AgentQueueCapacityUpdate(new(1, 100), capacityView.Version), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidCapacity.StatusCode);
            using (HttpResponseMessage missingPreview = await proxyClient.PutAsJsonAsync(inboxPath, new AgentInboxSettingsUpdate(3600, 2, inboxBefore.Version, null), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingPreview.StatusCode);
            using (HttpResponseMessage inboxPreviewResponse = await proxyClient.PostAsJsonAsync(inboxPath + "/preview", inboxInput, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, inboxPreviewResponse.StatusCode);
                AgentInboxSettingsPreview? inboxPreview = await inboxPreviewResponse.Content.ReadFromJsonAsync<AgentInboxSettingsPreview>(cancellationToken: token);
                AgentInboxSettingsUpdate inboxUpdate = new(3600, 2, inboxBefore.Version, inboxPreview!.ConfirmationToken);
                using HttpResponseMessage savedInbox = await proxyClient.PutAsJsonAsync(inboxPath, inboxUpdate, token);
                Assert.AreEqual(HttpStatusCode.NoContent, savedInbox.StatusCode);
                using HttpResponseMessage staleInbox = await proxyClient.PutAsJsonAsync(inboxPath, inboxUpdate, token);
                Assert.AreEqual(HttpStatusCode.Conflict, staleInbox.StatusCode);
            }
            using (HttpResponseMessage saved = await proxyClient.PutAsJsonAsync(thresholdUrl, thresholdInput, token))
                Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
            using (HttpResponseMessage stale = await proxyClient.PutAsJsonAsync(thresholdUrl, thresholdInput, token))
                Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            HostMetricThresholdStatus? normal = await proxyClient.GetFromJsonAsync<HostMetricThresholdStatus>(thresholdUrl, token);
            Assert.AreEqual(HostMetricThresholdState.Normal, normal!.State);
            Assert.AreEqual(HostMetricThresholdState.NotConfigured,
                (await proxyClient.GetFromJsonAsync<HostMetricThresholdStatus>(thresholdUrl + "&dimension=other", token))!.State);
            Assert.AreEqual(HostMetricThresholdState.NotConfigured,
                (await proxyClient.GetFromJsonAsync<HostMetricThresholdStatus>(thresholdUrl.Replace("source=cpu", "source=cpu%20"), token))!.State);
            await using (HostMonitoringDbContext audit = new(hostOptions))
                Assert.AreEqual(2, await audit.Set<HostMetricThresholdAudit>().CountAsync(token));
            thresholdSession.Role = "Read only";
            using (HttpResponseMessage deniedSettings = await proxyClient.GetAsync(settingsAdminPath, token))
                Assert.AreEqual(HttpStatusCode.Forbidden, deniedSettings.StatusCode);
            using (HttpResponseMessage deniedLogs = await proxyClient.GetAsync(logSourcesPath, token))
                Assert.AreEqual(HttpStatusCode.Forbidden, deniedLogs.StatusCode);
            using (HttpResponseMessage readerCapacity = await proxyClient.GetAsync($"/api/v1/devices/{identity.DeviceId:D}/agent-queue-capacity", token))
                Assert.AreEqual(HttpStatusCode.OK, readerCapacity.StatusCode);
            using (HttpResponseMessage readerMetrics = await proxyClient.GetAsync($"{metricsPath}?from={from}&until={until}", token))
                Assert.AreEqual(HttpStatusCode.OK, readerMetrics.StatusCode);
            using (HttpResponseMessage deniedInbox = await proxyClient.GetAsync(inboxPath, token))
                Assert.AreEqual(HttpStatusCode.Forbidden, deniedInbox.StatusCode);
            using (HttpResponseMessage readerUpdate = await proxyClient.PutAsJsonAsync(thresholdUrl, thresholdInput, token))
                Assert.AreEqual(HttpStatusCode.Forbidden, readerUpdate.StatusCode);
            Assert.AreEqual(HostMetricThresholdState.Normal, (await proxyClient.GetFromJsonAsync<HostMetricThresholdStatus>(thresholdUrl, token))!.State);
            thresholdSession.Role = "Administrator";
            await using (HostMonitoringDbContext db = new(hostOptions))
            {
                foreach ((string dimension, DateTimeOffset observed) in new[] { ("stale", nowUtc.AddMinutes(-10)), ("future", nowUtc.AddMinutes(10)) })
                    db.HostMetrics.Add(new HostMetric(identity.AgentId, Guid.CreateVersion7(), 0,
                        new AgentMetricPoint(Guid.CreateVersion7(), observed, AgentMetricKind.CpuTotalPercent, "cpu", dimension, 95), nowUtc));
                await db.SaveChangesAsync(token);
            }
            foreach ((string dimension, HostMetricUnknownReason reason) in new[] { ("stale", HostMetricUnknownReason.Stale), ("future", HostMetricUnknownReason.FutureTimestamp), ("missing", HostMetricUnknownReason.NoSample) })
            {
                string otherUrl = thresholdUrl + "&dimension=" + dimension;
                using HttpResponseMessage created = await proxyClient.PutAsJsonAsync(otherUrl, new HostMetricThresholdInput(true, HostMetricComparison.AtLeast, 80, 120, ""), token);
                Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
                HostMetricThresholdStatus? unknown = await proxyClient.GetFromJsonAsync<HostMetricThresholdStatus>(otherUrl, token);
                Assert.AreEqual(HostMetricThresholdState.Unknown, unknown!.State);
                Assert.AreEqual(reason, unknown.UnknownReason);
            }
            HostMetricThresholdInput concurrentInput = thresholdInput with { Version = normal.Threshold!.Version };
            HttpResponseMessage[] concurrent = await Task.WhenAll(proxyClient.PutAsJsonAsync(thresholdUrl, concurrentInput with { Value = 31 }, token),
                proxyClient.PutAsJsonAsync(thresholdUrl, concurrentInput with { Value = 32 }, token));
            try { Assert.AreSequenceEqual(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, concurrent.Select(x => x.StatusCode).ToArray(), SequenceOrder.InAnyOrder); }
            finally { foreach (HttpResponseMessage? response in concurrent) response.Dispose(); }
            using (HttpResponseMessage auditResponse = await client.PostAsJsonAsync("/internal/v1/audit/query", new AuditFeedRequest(AuditFeedSource.HostMetricThresholds, auditQuery), token))
            {
                AuditFeedPage? feed = await auditResponse.Content.ReadFromJsonAsync<AuditFeedPage>(cancellationToken: token);
                HostMetricThresholdAuditDetails detail = feed!.Items.First(x => x.MetricThreshold?.ThresholdId == normal.Threshold.Id).MetricThreshold!;
                Assert.AreEqual(identity.AgentId, detail.AgentId);
                Assert.AreEqual((int)AgentMetricKind.CpuTotalPercent, detail.Kind);
                Assert.AreEqual("cpu", detail.Source);
                Assert.IsNull(detail.Dimension);
            }
            proxyClient.DefaultRequestHeaders.Remove("Cookie");
            proxyClient.DefaultRequestHeaders.Remove("RequestVerificationToken");
            proxyClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
            using (HttpResponseMessage missing = await proxyClient.GetAsync($"/api/v1/devices/{Guid.CreateVersion7():D}/host-metrics?from={from}&until={until}", token))
            {
                Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
                Assert.AreEqual("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
            }
            using (HttpResponseMessage response = await proxyClient.PostAsJsonAsync("/internal/v1/agent-connections", new[] { identity.DeviceId }, token))
            {
                response.EnsureSuccessStatusCode();
                Dictionary<Guid, AgentConnectionStatus>? connections = await response.Content.ReadFromJsonAsync<Dictionary<Guid, AgentConnectionStatus>>(cancellationToken: token);
                Assert.AreEqual(AgentConnectionState.Online, connections![identity.DeviceId].State);
            }
            using (HttpResponseMessage response = await proxyClient.GetAsync("/api/v1/agent-management/settings/platform", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);

            await using (HubConnection channel = new HubConnectionBuilder().WithUrl(new Uri(proxyClient.BaseAddress!, "/api/v1/agent/channel"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.AccessTokenProvider = () => Task.FromResult<string?>("valid");
            }).Build())
            {
                await channel.StartAsync(token);
                AgentHeartbeatReport channelReport = new(1, epoch, 3, queue,
                    LogStatus: new(logRevision, false, observations), Runtime: new("2.0.0", "win-x64"));
                Assert.AreEqual(204, await channel.InvokeAsync<int>("Heartbeat", "valid", channelReport, token));
                await using HostMonitoringDbContext channelDb = new(hostOptions);
                Assert.AreEqual(3L, (await channelDb.AgentStatuses.SingleAsync(token)).QueueReportSequence);
                Assert.AreEqual(401, await channel.InvokeAsync<int>("Heartbeat", "revoked", null, token));
            }

            WebApplicationBuilder identityBuilder = WebApplication.CreateBuilder();
            identityBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            await using WebApplication identityService = identityBuilder.Build();
            identityService.MapGet("/api/v1/agent/identity", (HttpContext ctx) => ctx.Request.Headers.Authorization == "Bearer valid"
                ? Results.Ok(new { identity.AgentId, identity.DeviceId }) : Results.Unauthorized());
            await identityService.StartAsync(token);
            string identityAddress = identityService.Urls.Single();
            using WebApplicationFactory<GatewayHost::Program> gateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(web =>
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = proxyClient.BaseAddress!.ToString(),
                    ["ReverseProxy:Routes:agent-batches:ClusterId"] = "host-monitoring",
                    ["Vigiloom:Gateway:AgentIdentityAddress"] = identityAddress
                })));
            using HttpClient gatewayClient = gateway.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            AgentMetricPoint forwardedPoint = new(Guid.CreateVersion7(), nowUtc, AgentMetricKind.CpuTotalPercent, "gateway", null, 33);
            byte[] forwardedBatch = AgentMetricBatchCodec.Serialize(new(AgentMetricBatchCodec.SchemaVersion, Guid.CreateVersion7(), nowUtc, [forwardedPoint]));
            using (HttpResponseMessage forwarded = await SendAsync(gatewayClient, forwardedBatch, "valid", token)) Assert.AreEqual(HttpStatusCode.NoContent, forwarded.StatusCode);
            await using HostMonitoringDbContext verifyForwarded = new(hostOptions);
            Assert.IsTrue(await verifyForwarded.HostMetrics.AnyAsync(x => x.MessageId == forwardedPoint.MessageId && x.Value == 33, token));
        }, outerToken), context.CancellationToken);

    private static async Task MigrateAsync<T>(IDbContextFactory<T> factory, CancellationToken token) where T : DbContext
    {
        await using T db = await factory.CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, byte[] payload, string? credential, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/v1/agent/batches") { Content = new ByteArrayContent(payload) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (credential is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return await client.SendAsync(request, token);
    }

    private sealed class IdentityHandler(RegisteredAgentIdentity identity) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/agents/active", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { identity.AgentId }) };
            if (request.RequestUri!.AbsolutePath.EndsWith("/agent-overview", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new DeviceAgentOverview(
                    new DeviceAgentState(identity.DeviceId, identity.DeviceGeneration, true),
                    new AgentRegistrationSummary(identity.AgentId, identity.DeviceGeneration, DateTimeOffset.UtcNow, null)) }) };
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri.AbsolutePath.StartsWith("/internal/v1/devices/", StringComparison.Ordinal) &&
                    !request.RequestUri.AbsolutePath.StartsWith($"/internal/v1/devices/{identity.DeviceId:D}/", StringComparison.OrdinalIgnoreCase))
                    return new(HttpStatusCode.NotFound);
                if (request.RequestUri.AbsolutePath.EndsWith("/agent-ownership", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceAgentOwnership(
                        new DeviceAgentState(identity.DeviceId, identity.DeviceGeneration, true),
                        new AgentRegistrationSummary(identity.AgentId, identity.DeviceGeneration, DateTimeOffset.UtcNow, null))) };
                JsonContent payload = request.RequestUri!.AbsolutePath.EndsWith("/agents", StringComparison.Ordinal)
                    ? JsonContent.Create(new DeviceAgentRegistrations([new(identity.AgentId, identity.DeviceGeneration, DateTimeOffset.UtcNow, null)], [], identity.DeviceGeneration))
                    : JsonContent.Create(new DeviceAgentState(identity.DeviceId, identity.DeviceGeneration, true));
                return new(HttpStatusCode.OK) { Content = payload };
            }
            AgentCredentialCommand? command = await request.Content!.ReadFromJsonAsync<AgentCredentialCommand>(cancellationToken: token);
            string machineSecret = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return command?.Credential == "valid" || command?.Credential == $"vla_{identity.AgentId:D}.{machineSecret}"
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(identity) } : new(HttpStatusCode.Unauthorized);
        }
    }

    private sealed class IntegritySettingsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = request.RequestUri!.AbsolutePath.EndsWith("/inventory", StringComparison.Ordinal)
                ? JsonContent.Create(InventorySettingsSnapshot.Create(InventorySettings.Default))
                : JsonContent.Create(IntegritySettingsSnapshot.Create([], 0)) });
    }

    private sealed class RetentionHandler(int days = 14) : HttpMessageHandler
    {
        public int Days { get; set; } = days;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new Vigiloom.Contracts.Services.TelemetryRetentionSnapshot(Days, 30, "test")) });
    }

    private sealed class AuditHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public OperationAudit? LastEvent { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<Vigiloom.Contracts.Agent.Baseline.BaselineExceptionNote>()) };
            if (request.RequestUri!.AbsolutePath.StartsWith("/internal/v1/host-logs/security-work/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            Calls++;
            LastEvent = await request.Content!.ReadFromJsonAsync<OperationAudit>(cancellationToken: token);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed class AdminSessionHandler : HttpMessageHandler
    {
        public string Role { get; set; } = "Administrator";
        public Guid AccountId { get; } = Guid.CreateVersion7();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ValidatedCookieResponse([
                new(ClaimTypes.NameIdentifier, AccountId.ToString("D"), ClaimValueTypes.String, "LOCAL AUTHORITY", "LOCAL AUTHORITY"),
                new(ClaimTypes.Role, Role, ClaimValueTypes.String, "LOCAL AUTHORITY", "LOCAL AUTHORITY")
            ])) });
    }

    private sealed class CredentialValidation : IApiCredentialValidation
    {
        public Guid Id { get; } = Guid.CreateVersion7();
        public Task<VerifiedApiCredentialResponse?> VerifyAsync(string value, CancellationToken token) =>
            Task.FromResult<VerifiedApiCredentialResponse?>(value == "valid" ? new(Id, "test", false) : null);
    }

    private sealed class TargetReader(RecordedAgentUpdateTarget target) : IRecordedAgentTargetReader
    {
        public Task<RecordedAgentUpdateTarget?> GetAsync(Guid agentId, Guid updateId, CancellationToken token) =>
            Task.FromResult<RecordedAgentUpdateTarget?>(target.AgentId == agentId && target.UpdateId == updateId ? target : null);
    }

    private sealed class SecurityWriter : IHostSecurityWorkWriter
    {
        public List<HostSecurityBatchReady> Batches { get; } = [];
        public List<YaraScanStarted> Starts { get; } = [];
        public Task WriteInventoryAsync(HostMonitoringDbContext db, HostSecurityBatch batch,
            InventoryChunk chunk, CancellationToken token) =>
            WriteAsync(db, new(batch.AgentId, batch.BatchId, batch.DeviceId, batch.DeviceGeneration, batch.Kind), token);
        public Task WriteStartAsync(HostMonitoringDbContext db, YaraScanStarted started, CancellationToken token) { Starts.Add(started); return Task.CompletedTask; }
        public Task WriteAsync(HostMonitoringDbContext db, HostSecurityBatchReady batch, CancellationToken token)
        {
            Batches.Add(batch);
            return Task.CompletedTask;
        }
    }

    private sealed class CommitThenLoseResponse(HttpClient client) : IHostLogSink
    {
        public int Calls { get; private set; }
        public async Task<LogReceipt> ReceiveAsync(RegisteredAgentIdentity identity, AgentLogBatch batch, CancellationToken token)
        {
            Calls++;
            using HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/host-logs",
                new HostLogSubmission(identity.AgentId, identity.DeviceId, identity.DeviceGeneration, batch), token);
            response.EnsureSuccessStatusCode();
            LogReceipt? receipt = await response.Content.ReadFromJsonAsync<LogReceipt>(cancellationToken: token);
            return Calls == 1 ? new(LogReceiptStatus.Busy) : receipt!;
        }
    }

    private sealed class UnknownLengthContent(int length) : HttpContent
    {
        protected override bool TryComputeLength(out long value) { value = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(new byte[length]).AsTask();
    }

    private sealed class TestEventOutboxHandler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
