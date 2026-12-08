extern alias HostMonitoring;
extern alias SecurityHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Data.Common;
using System.Collections.Immutable;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;
using SecurityHost::Vigiloom.Security;
using Vigiloom.Contracts.Vulnerabilities;
using SecurityHost::Vigiloom.Security.Application.Integrity;
using SecurityHost::Vigiloom.Security.Application.Intelligence.Baselines;
using SecurityHost::Vigiloom.Security.Persistence;
using SecurityHost::Vigiloom.Security.Domain.Inventory;
using SecurityHost::Vigiloom.Security.Application.Detection;
using SecurityHost::Vigiloom.Security.Domain.Intelligence;
using SecurityHost::Vigiloom.Security.Domain.Detection;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class YaraRoutingTests(TestContext context)
{
    [TestMethod]
    public Task HostAuthenticatesAgentBeforeReadingSecurityWork() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using (SecurityAnalysisDbContext db = new(options)) await db.Database.MigrateAsync(token);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid anotherDevice = Guid.CreateVersion7();
            Guid sigmaTestId = Guid.CreateVersion7();
            await using (SecurityAnalysisDbContext db = new(options))
            {
                db.InventorySources.Add(new InventorySourceState(new(identity.AgentId, identity.DeviceId, 1), InventorySource.HostSystem));
                db.InventorySources.Add(new InventorySourceState(new(Guid.CreateVersion7(), anotherDevice, 1), InventorySource.LinuxDpkg));
                DateTimeOffset now = DateTimeOffset.UtcNow;
                IntelligenceSource source = new() { Key = "sigma-evidence-test" };
                IntelligenceRevision revision = new() { SourceId = source.Id, UpstreamVersion = "1", RetrievedAt = now, Digest = new byte[32], Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", RecordCount = 1 };
                byte[] content = System.Text.Encoding.UTF8.GetBytes("detection: test-condition");
                byte[] baseContent = System.Text.Encoding.UTF8.GetBytes("selection: base-condition");
                byte[] digest = System.Security.Cryptography.SHA256.HashData(content);
                byte[] baseDigest = System.Security.Cryptography.SHA256.HashData(baseContent);
                db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision);
                db.SigmaRules.Add(new SigmaRule { RevisionId = revision.Id, Path = "rules/test.yml", Title = "test", Digest = digest, Content = content });
                db.SigmaRules.Add(new SigmaRule { RevisionId = revision.Id, Path = "rules/base.yml", Title = "base", Digest = baseDigest, Content = baseContent });
                db.SigmaRuleTests.Add(new SigmaRuleTest { Id = sigmaTestId, SourceId = source.Id, RevisionId = revision.Id, Path = "rules/test.yml", Digest = Convert.ToHexStringLower(digest), ActivationVersion = "1", MatcherVersion = "1", SamplesJson = $$"""{"BasePath":"rules/base.yml","BaseSha256":"{{Convert.ToHexStringLower(baseDigest)}}","Exceptions":[{"Field":"User","Value":"ignored-user"}]}""", Passed = true, ActorId = Guid.CreateVersion7(), TestedAt = now });
                await db.SaveChangesAsync(token);
            }
            using WebApplicationFactory<SecurityHost::Program> security = new WebApplicationFactory<SecurityHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseUrls("http://127.0.0.1:0");
                web.UseSetting("Temporal:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Security"] = database.ConnectionString }));
                web.ConfigureTestServices(services => services.AddSingleton<IDeviceAgentSource>(new DeviceSource(identity.DeviceId)));
                web.ConfigureTestServices(services => services.AddSingleton<IAgentOwnerResolver>(new NoAgentOwner()));
                web.ConfigureTestServices(services =>
                {
                    services.AddHttpClient("host").ConfigurePrimaryHttpMessageHandler(() => new BaselineSourceHandler());
                    services.AddHttpClient("operations").ConfigurePrimaryHttpMessageHandler(() => new BaselineSourceHandler());
                });
            });
            security.UseKestrel(0);
            using HttpClient securityClient = security.CreateClient();
            SigmaEvidence? evidence = await securityClient.GetFromJsonAsync<SigmaEvidence>($"/internal/v1/sigma/evidence/{sigmaTestId:D}", token);
            Assert.IsNotNull(evidence);
            Assert.AreEqual("detection: test-condition", evidence.Content);
            Assert.AreEqual("selection: base-condition", evidence.BaseRule);
            Assert.AreEqual("ignored-user", Assert.ContainsSingle(evidence.Exceptions!).Value);
            using (HttpResponseMessage missing = await securityClient.GetAsync($"/internal/v1/sigma/evidence/{Guid.CreateVersion7():D}", token))
                Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            using (HttpResponseMessage sigmaOffline = await securityClient.GetAsync("/internal/v1/sigma/rules", token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, sigmaOffline.StatusCode);
            Assert.IsNotNull(await securityClient.GetFromJsonAsync<IntelligenceSourcePage>("/internal/v1/intelligence/sources/?page=1", token));
            BaselineCheck custom = new("", "Test", "linux", ["debian:12"], BaselineSources.LinuxShadowOperation, "/etc/shadow", "0640", "", "local");
            using (HttpResponseMessage staged = await securityClient.PostAsJsonAsync("/internal/v1/intelligence/custom-baselines/stage",
                new { SourceId = (Guid?)null, ExpectedVersion = (string?)null, Check = custom, ActorId = Guid.CreateVersion7() }, token))
            {
                staged.EnsureSuccessStatusCode();
                CustomBaselineStageResult? result = await staged.Content.ReadFromJsonAsync<CustomBaselineStageResult>(cancellationToken: token);
                Assert.AreEqual(CustomBaselineStageStatus.Staged, result!.Status);
                CustomBaselineDraft? saved = await securityClient.GetFromJsonAsync<CustomBaselineDraft>($"/internal/v1/intelligence/custom-baselines/{result.SourceId:D}/revisions/{result.RevisionId:D}/draft", token);
                Assert.AreEqual(custom.Title, saved!.Check.Title);
                BaselineSourceSnapshot? active = await securityClient.GetFromJsonAsync<BaselineSourceSnapshot>($"/internal/v1/intelligence/custom-baselines/{result.SourceId:D}/active", token);
                Assert.AreEqual(BaselineSourceAvailability.NoActiveRevision, active!.Availability);
            }
            using (HttpResponseMessage invalidPage = await securityClient.GetAsync("/internal/v1/intelligence/sources/?page=0", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidPage.StatusCode);
            using (HttpResponseMessage noAudit = await securityClient.PostAsJsonAsync($"/internal/v1/intelligence/sources/{Guid.CreateVersion7():D}/activation",
                new { Input = new IntelligenceActivationRequest(Guid.CreateVersion7(), null, "", false), ActorId = Guid.CreateVersion7() }, token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, noAudit.StatusCode);
            string sourcePath = $"/internal/v1/intelligence/sources/{Guid.CreateVersion7():D}/";
            using (HttpResponseMessage noPolicyAudit = await securityClient.PutAsJsonAsync(sourcePath + "policy",
                new { Input = new IntelligencePolicyUpdate(true, 3600, 7200, 1024, 100, ""), ActorId = Guid.CreateVersion7() }, token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, noPolicyAudit.StatusCode);
            using (HttpResponseMessage noCredentialAudit = await securityClient.PutAsJsonAsync(sourcePath + "advisory-credential",
                new { Input = new AdvisoryCredentialUpdate("", true, null), ActorId = Guid.CreateVersion7() }, token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, noCredentialAudit.StatusCode);
            using (HttpResponseMessage noImportAudit = await securityClient.PostAsync(sourcePath + $"offline-import?actorId={Guid.CreateVersion7():D}", new StringContent("{}"), token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, noImportAudit.StatusCode);
            DeviceBaselineView? baselineView = await securityClient.GetFromJsonAsync<DeviceBaselineView>($"/internal/v1/devices/{identity.DeviceId:D}/baseline", token);
            Assert.IsNotNull(baselineView);
            Assert.AreEqual(identity.DeviceId, baselineView.DeviceId);
            using (HttpResponseMessage noAudit = await securityClient.PostAsJsonAsync($"/internal/v1/devices/{identity.DeviceId:D}/baseline-exceptions",
                new { Input = new BaselineExceptionInput("test", Guid.CreateVersion7(), "reason"), ActorId = Guid.CreateVersion7() }, token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, noAudit.StatusCode);
            using (HttpResponseMessage count = await securityClient.PostAsJsonAsync("/internal/v1/retention/detections/count", new SecurityDetectionRetentionRequest(DateTimeOffset.UtcNow, 30), token))
            {
                count.EnsureSuccessStatusCode();
                Assert.AreEqual(0L, await count.Content.ReadFromJsonAsync<long>(cancellationToken: token));
            }
            using (HttpResponseMessage invalidRetention = await securityClient.PostAsJsonAsync("/internal/v1/retention/detections/delete", new SecurityDetectionRetentionRequest(DateTimeOffset.UtcNow, 0, 500), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidRetention.StatusCode);
            string inventoryPath = $"/internal/v1/devices/{identity.DeviceId:D}/inventory/";
            DeviceInventoryView? inventoryView = await securityClient.GetFromJsonAsync<DeviceInventoryView>(inventoryPath + $"?agentId={identity.AgentId:D}", token);
            Assert.AreEqual(identity.AgentId, inventoryView!.AgentId);
            Assert.HasCount(1, inventoryView.Sources);
            Assert.AreEqual(InventorySource.HostSystem, inventoryView.Sources[0].Source);
            DeviceInventoryView? otherInventory = await securityClient.GetFromJsonAsync<DeviceInventoryView>(
                $"/internal/v1/devices/{anotherDevice:D}/inventory/?agentId={identity.AgentId:D}", token);
            Assert.IsEmpty(otherInventory!.Sources);
            DateTimeOffset until = DateTimeOffset.UtcNow;
            string query = $"from={Uri.EscapeDataString(until.AddDays(-1).ToString("O"))}&until={Uri.EscapeDataString(until.ToString("O"))}";
            string detectionPath = $"/internal/v1/devices/{identity.DeviceId:D}/detections/";
            string vulnerabilityPath = $"/internal/v1/devices/{identity.DeviceId:D}/vulnerabilities/";
            CurrentVulnerabilityPage? vulnerabilities = await securityClient.GetFromJsonAsync<CurrentVulnerabilityPage>(vulnerabilityPath + "?page=1&gapPage=1", token);
            Assert.AreEqual(VulnerabilityCoverageStatus.Missing, vulnerabilities!.Status);
            using (HttpResponseMessage invalidVulnerabilities = await securityClient.GetAsync(vulnerabilityPath + "?page=0&gapPage=1", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidVulnerabilities.StatusCode);
            Assert.IsNotNull(await securityClient.GetFromJsonAsync<SigmaDetectionEventPage>(detectionPath + "sigma?" + query, token));
            Assert.IsNotNull(await securityClient.GetFromJsonAsync<SigmaDetectionGapPage>(detectionPath + "sigma-gaps?" + query, token));
            Assert.IsNotNull(await securityClient.GetFromJsonAsync<IocDetectionPage>(detectionPath + "ioc?" + query + "&page=1", token));
            using (HttpResponseMessage invalidDetection = await securityClient.GetAsync(detectionPath + "ioc?" + query + "&page=0", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidDetection.StatusCode);
            Assert.IsNotNull(await securityClient.GetFromJsonAsync<InventoryChangePage>(inventoryPath + "changes?" + query, token));
            using (HttpResponseMessage invalidChanges = await securityClient.GetAsync(inventoryPath + "changes?" + query + "&cursor=invalid", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidChanges.StatusCode);
            InventorySettingsView? before = await securityClient.GetFromJsonAsync<InventorySettingsView>("/internal/v1/inventory-settings", token);
            Assert.IsNotNull(before);
            Guid actor = Guid.CreateVersion7();
            using (HttpResponseMessage updated = await securityClient.PutAsJsonAsync("/internal/v1/inventory-settings",
                new { Update = new InventorySettingsUpdate(new(1800, true), before.Version), ActorId = actor }, token))
                Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode);
            await using (SecurityAnalysisDbContext db = new(options))
                Assert.AreEqual(actor, (await db.InventorySettingAudits.SingleAsync(token)).ActorId);
            using (HttpResponseMessage audit = await securityClient.PostAsJsonAsync("/internal/v1/inventory-settings/audit",
                new OperationAuditQuery(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)), token))
            {
                audit.EnsureSuccessStatusCode();
                AuditFeedPage? page = await audit.Content.ReadFromJsonAsync<AuditFeedPage>(cancellationToken: token);
                Assert.AreEqual(actor, Assert.ContainsSingle(page!.Items).ActorId);
            }
            await using (SecurityAnalysisDbContext db = new(options))
                await db.InventorySettingAudits.ExecuteUpdateAsync(update => update.SetProperty(x => x.OccurredAt, DateTimeOffset.UtcNow.AddDays(-40)), token);
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            using (HttpResponseMessage countAudit = await securityClient.PostAsJsonAsync("/internal/v1/retention/audit/count", new AuditRetentionRequest(cutoff), token))
            {
                countAudit.EnsureSuccessStatusCode();
                Assert.AreEqual(1L, await countAudit.Content.ReadFromJsonAsync<long>(cancellationToken: token));
            }
            using (HttpResponseMessage deleteAudit = await securityClient.PostAsJsonAsync("/internal/v1/retention/audit/delete", new AuditRetentionRequest(cutoff, 500), token))
            {
                deleteAudit.EnsureSuccessStatusCode();
                Assert.AreEqual(1, await deleteAudit.Content.ReadFromJsonAsync<int>(cancellationToken: token));
            }
            await using (SecurityAnalysisDbContext db = new(options))
            {
                SecurityHost::Vigiloom.Security.Domain.YaraScan old = new() { Id = Guid.CreateVersion7(), AgentId = identity.AgentId, DeviceId = identity.DeviceId,
                    RequestedBy = actor, FilePath = "/tmp/old", Rules = "rule test { condition: true }", MaximumBytes = 1024, TimeoutSeconds = 30,
                    RequestedAt = cutoff.AddDays(-1), CompletedAt = cutoff.AddDays(-1) };
                SecurityHost::Vigiloom.Security.Domain.YaraScan pending = new() { Id = Guid.CreateVersion7(), AgentId = identity.AgentId, DeviceId = identity.DeviceId,
                    RequestedBy = actor, FilePath = "/tmp/pending", Rules = "rule test { condition: true }", MaximumBytes = 1024, TimeoutSeconds = 30,
                    RequestedAt = cutoff.AddDays(-1) };
                db.YaraScans.AddRange(old, pending);
                await db.SaveChangesAsync(token);
            }
            using (HttpResponseMessage countYara = await securityClient.PostAsJsonAsync("/internal/v1/retention/audit/count", new AuditRetentionRequest(cutoff), token))
                Assert.AreEqual(1L, await countYara.Content.ReadFromJsonAsync<long>(cancellationToken: token));
            using (HttpResponseMessage deleteYara = await securityClient.PostAsJsonAsync("/internal/v1/retention/audit/delete", new AuditRetentionRequest(cutoff, 500), token))
                Assert.AreEqual(1, await deleteYara.Content.ReadFromJsonAsync<int>(cancellationToken: token));
            await using (SecurityAnalysisDbContext db = new(options))
            {
                Assert.AreEqual("/tmp/pending", (await db.YaraScans.SingleAsync(token)).FilePath);
                await db.YaraScans.ExecuteDeleteAsync(token);
            }
            using (HttpResponseMessage stale = await securityClient.PutAsJsonAsync("/internal/v1/inventory-settings",
                new { Update = new InventorySettingsUpdate(new(3600), before.Version), ActorId = Guid.CreateVersion7() }, token))
                Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            IntegrityScopeInput scopeInput = new(IntegrityScopeKind.Directory, "/var/log", true, [], 3600, 100, 1024, 2048, 4);
            string scopePath = $"/internal/v1/devices/{identity.DeviceId:D}/integrity-scopes/";
            using HttpResponseMessage scopeResponse = await securityClient.PostAsJsonAsync(scopePath, new { Policy = scopeInput, ActorId = actor }, token);
            scopeResponse.EnsureSuccessStatusCode();
            IntegrityConfigurationResult? scopeResult = await scopeResponse.Content.ReadFromJsonAsync<IntegrityConfigurationResult>(cancellationToken: token);
            Assert.AreEqual(IntegrityConfigurationStatus.Success, scopeResult!.Status);
            Assert.IsNotNull(scopeResult.Scope);
            using HttpResponseMessage created = await securityClient.PostAsJsonAsync("/internal/v1/yara-scans/create",
                new YaraCreateCommand(identity, new("/tmp/test", "rule test { condition: true }", 1024, 30), Guid.CreateVersion7()), token);
            created.EnsureSuccessStatusCode();
            YaraScanJob? job = await created.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token);
            Assert.IsNotNull(job);
            using WebApplicationFactory<HostMonitoring::Program> host = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Temporal:Enabled", "false");
                web.UseSetting("Hangfire:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["Services:Security:Url"] = securityClient.BaseAddress!.ToString() }));
                web.ConfigureTestServices(services => services.AddHttpClient("resources")
                    .ConfigurePrimaryHttpMessageHandler(() => new IdentityHandler(identity)));
            });
            using HttpClient agent = host.CreateClient();
            using (System.Text.Json.JsonDocument? api = await agent.GetFromJsonAsync<System.Text.Json.JsonDocument>("/openapi/v1.json", token))
            {
                System.Text.Json.JsonElement statusOperation = api!.RootElement.GetProperty("paths").GetProperty("/api/v1/agent/inventory/status").GetProperty("get");
                Assert.IsTrue(statusOperation.GetProperty("security")[0].TryGetProperty("AgentBearer", out _));
                Assert.IsTrue(statusOperation.GetProperty("responses").TryGetProperty("503", out _));
            }
            using (HttpResponseMessage noCredential = await agent.GetAsync("/api/v1/agent/yara-scans/next", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, noCredential.StatusCode);
            agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "valid");
            using (HttpResponseMessage inventoryStatus = await agent.GetAsync("/api/v1/agent/inventory/status?contract=5", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, inventoryStatus.StatusCode);
                Assert.AreEqual("5", inventoryStatus.Headers.GetValues("Vigiloom-Inventory-Contract").Single());
                InventorySourceStatus[]? sources = await inventoryStatus.Content.ReadFromJsonAsync<InventorySourceStatus[]>(cancellationToken: token);
                Assert.AreEqual(InventorySource.HostSystem, sources!.Single().Source);
            }
            using (HttpResponseMessage unsupportedInventory = await agent.GetAsync("/api/v1/agent/inventory/status?contract=4", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, unsupportedInventory.StatusCode);
            await using (SecurityAnalysisDbContext db = new(options))
            {
                foreach (InventorySource source in new[] { InventorySource.HostProcesses, InventorySource.WindowsUpdate })
                {
                    InventorySourceState? state = new(new(identity.AgentId, identity.DeviceId, 1), source);
                    db.InventorySources.Add(state);
                    db.Entry(state).Property(nameof(InventorySourceState.ActiveGeneration)).CurrentValue = 1L;
                }
                await db.SaveChangesAsync(token);
            }
            using (HttpResponseMessage legacyBusy = await agent.GetAsync("/api/v1/agent/inventory/status", token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, legacyBusy.StatusCode);
            using (HttpResponseMessage updateBusy = await agent.GetAsync("/api/v1/agent/inventory/status?contract=5", token))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, updateBusy.StatusCode);
            using (HttpRequestMessage supported = new(HttpMethod.Get, "/api/v1/agent/inventory/status?contract=5"))
            {
                supported.Headers.Add("Vigiloom-Windows-Update-Contract", "9");
                using HttpResponseMessage response = await agent.SendAsync(supported, token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("9", response.Headers.GetValues("Vigiloom-Windows-Update-Contract").Single());
                InventorySourceStatus[]? sources = await response.Content.ReadFromJsonAsync<InventorySourceStatus[]>(cancellationToken: token);
                Assert.IsTrue(sources!.Any(x => x.Source == InventorySource.WindowsUpdate && x.ActiveGeneration == 1));
            }
            await using (SecurityAnalysisDbContext db = new(options))
            {
                List<InventorySourceState> states = await db.InventorySources.Where(x => x.AgentId == identity.AgentId && x.Source > InventorySource.HostVolumes).ToListAsync(token);
                foreach (InventorySourceState? state in states) db.Entry(state).Property(nameof(InventorySourceState.ActiveGeneration)).CurrentValue = null;
                await db.SaveChangesAsync(token);
            }
            using (HttpResponseMessage legacy = await agent.GetAsync("/api/v1/agent/inventory/status", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, legacy.StatusCode);
                InventorySourceStatus[]? sources = await legacy.Content.ReadFromJsonAsync<InventorySourceStatus[]>(cancellationToken: token);
                Assert.IsTrue(sources!.All(x => x.Source <= InventorySource.HostVolumes));
            }
            using (HttpResponseMessage compatible = await agent.GetAsync("/api/v1/agent/inventory/status?contract=5", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, compatible.StatusCode);
                InventorySourceStatus[]? sources = await compatible.Content.ReadFromJsonAsync<InventorySourceStatus[]>(cancellationToken: token);
                Assert.IsTrue(sources!.Any(x => x.Source == InventorySource.HostProcesses));
                Assert.IsFalse(sources!.Any(x => x.Source == InventorySource.WindowsUpdate));
            }
            using (HttpResponseMessage inventory = await agent.GetAsync("/api/v1/agent/inventory-settings?contract=2", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, inventory.StatusCode);
                InventorySettingsSnapshot? snapshot = await inventory.Content.ReadFromJsonAsync<InventorySettingsSnapshot>(cancellationToken: token);
                Assert.IsNotNull(snapshot);
                Assert.AreEqual(1800, snapshot.Settings.ScanIntervalSeconds);
                Assert.IsTrue(snapshot.Settings.CollectCommandLine);
                using HttpRequestMessage cached = new(HttpMethod.Get, "/api/v1/agent/inventory-settings?contract=2");
                cached.Headers.IfNoneMatch.Add(inventory.Headers.ETag!);
                using HttpResponseMessage unchanged = await agent.SendAsync(cached, token);
                Assert.AreEqual(HttpStatusCode.NotModified, unchanged.StatusCode);
            }
            InventorySettingsSnapshot? legacyInventory = await agent.GetFromJsonAsync<InventorySettingsSnapshot>("/api/v1/agent/inventory-settings", token);
            Assert.IsNotNull(legacyInventory);
            Assert.AreEqual(1800, legacyInventory.Settings.ScanIntervalSeconds);
            Assert.IsFalse(legacyInventory.Settings.CollectCommandLine);
            using (HttpResponseMessage unsupported = await agent.GetAsync("/api/v1/agent/inventory-settings?contract=3", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, unsupported.StatusCode);
            using (HttpResponseMessage integrity = await agent.GetAsync("/api/v1/agent/integrity-settings", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, integrity.StatusCode);
                IntegritySettingsSnapshot? settings = await integrity.Content.ReadFromJsonAsync<IntegritySettingsSnapshot>(cancellationToken: token);
                Assert.IsNotNull(settings);
                Assert.IsTrue(settings.Scopes.Any(scope => scope.Id == scopeResult.Scope.Scope.Id));
                Assert.IsNotNull(integrity.Headers.ETag);
            }
            Guid scopeId = scopeResult.Scope.Scope.Id;
            string integrityPath = $"/internal/v1/devices/{identity.DeviceId:D}/integrity/";
            DeviceIntegrityView? monitored = await securityClient.GetFromJsonAsync<DeviceIntegrityView>(integrityPath + $"?agentId={identity.AgentId:D}", token);
            Assert.IsTrue(monitored!.Scopes.Any(scope => scope.ScopeId == scopeId));
            Assert.IsNotNull(await securityClient.GetFromJsonAsync<IntegrityChangePage>(integrityPath + "changes?" + query, token));
            using (HttpResponseMessage invalidIntegrity = await securityClient.GetAsync(integrityPath + "changes?" + query + "&cursor=invalid", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidIntegrity.StatusCode);
            IntegrityScopeStatus? status = await agent.GetFromJsonAsync<IntegrityScopeStatus>($"/api/v1/agent/integrity-status/{scopeId:D}", token);
            Assert.IsNotNull(status);
            Assert.IsTrue(status.ScopePresent);
            Assert.AreEqual(scopeResult.Scope.Scope.Revision, status.CurrentRevision);
            using (HttpResponseMessage changed = await securityClient.PutAsJsonAsync(scopePath + scopeId.ToString("D"),
                new { Policy = scopeInput with { ScanIntervalSeconds = 7200 }, scopeResult.Scope.Version, ActorId = actor }, token))
            {
                IntegrityConfigurationResult? result = await changed.Content.ReadFromJsonAsync<IntegrityConfigurationResult>(cancellationToken: token);
                Assert.AreEqual(IntegrityConfigurationStatus.Success, result!.Status);
                scopeResult = result;
            }
            IntegritySettingsSnapshot? updatedIntegrity = await agent.GetFromJsonAsync<IntegritySettingsSnapshot>("/api/v1/agent/integrity-settings", token);
            Assert.AreEqual(7200, updatedIntegrity!.Scopes.Single(scope => scope.Id == scopeId).ScanIntervalSeconds);
            using (HttpResponseMessage retired = await securityClient.PostAsJsonAsync(scopePath + $"{scopeId:D}/retire",
                new { scopeResult.Scope!.Version, ActorId = actor }, token))
                Assert.AreEqual(IntegrityConfigurationStatus.Success,
                    (await retired.Content.ReadFromJsonAsync<IntegrityConfigurationResult>(cancellationToken: token))!.Status);
            IntegritySettingsSnapshot? retiredIntegrity = await agent.GetFromJsonAsync<IntegritySettingsSnapshot>("/api/v1/agent/integrity-settings", token);
            Assert.IsFalse(retiredIntegrity!.Scopes.Any(scope => scope.Id == scopeId));
            IntegrityScopeStatus? retiredStatus = await agent.GetFromJsonAsync<IntegrityScopeStatus>($"/api/v1/agent/integrity-status/{scopeId:D}", token);
            Assert.IsFalse(retiredStatus!.ScopePresent);
            using (HttpResponseMessage baseline = await agent.GetAsync("/api/v1/agent/baseline-settings", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, baseline.StatusCode);
                BaselineSettingsSnapshot? baselineSettings = await baseline.Content.ReadFromJsonAsync<BaselineSettingsSnapshot>(cancellationToken: token);
                Assert.IsNotNull(baselineSettings);
                Assert.AreEqual(1800, baselineSettings.ScanIntervalSeconds);
                Assert.IsTrue(baseline.Headers.CacheControl!.NoStore);
            }
            Assert.AreEqual(job.Id, (await agent.GetFromJsonAsync<YaraScanJob>("/api/v1/agent/yara-scans/next", token))!.Id);
            using (HttpResponseMessage cancel = await securityClient.PostAsync($"/internal/v1/yara-scans/devices/{identity.DeviceId:D}/{job.Id:D}/cancel", null, token))
                Assert.AreEqual(HttpStatusCode.NoContent, cancel.StatusCode);
            using (HttpResponseMessage next = await agent.GetAsync("/api/v1/agent/yara-scans/next", token)) Assert.AreEqual(HttpStatusCode.NoContent, next.StatusCode);
            agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "revoked");
            using HttpResponseMessage denied = await agent.GetAsync("/api/v1/agent/yara-scans/next", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using HttpResponseMessage deniedSettings = await agent.GetAsync("/api/v1/agent/integrity-settings", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, deniedSettings.StatusCode);
            using HttpResponseMessage deniedBaseline = await agent.GetAsync("/api/v1/agent/baseline-settings", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, deniedBaseline.StatusCode);
            using HttpResponseMessage deniedStatus = await agent.GetAsync($"/api/v1/agent/integrity-status/{scopeId:D}", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, deniedStatus.StatusCode);
            using HttpResponseMessage deniedInventory = await agent.GetAsync("/api/v1/agent/inventory/status?contract=5", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, deniedInventory.StatusCode);
        }, context.CancellationToken);

    private sealed class IdentityHandler(RegisteredAgentIdentity identity) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            AgentCredentialCommand? credential = await request.Content!.ReadFromJsonAsync<AgentCredentialCommand>(cancellationToken: token);
            return credential?.Credential == "valid" ? new(HttpStatusCode.OK) { Content = JsonContent.Create(identity) } : new(HttpStatusCode.Unauthorized);
        }
    }

    private sealed class DeviceSource(Guid deviceId) : IDeviceAgentSource
    {
        public Task<DeviceAgentState?> GetAsync(Guid id, CancellationToken token) =>
            Task.FromResult<DeviceAgentState?>(id == deviceId ? new(id, 1, true) : null);
    }
    private sealed class NoAgentOwner : IAgentOwnerResolver
    {
        public Task<InventoryOwner?> ResolveAsync(Guid deviceId, CancellationToken token) => Task.FromResult<InventoryOwner?>(null);
    }
    private sealed class BaselineSourceHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.Contains("agent-security-observation", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<BaselineExceptionNote>()) });
    }
}
