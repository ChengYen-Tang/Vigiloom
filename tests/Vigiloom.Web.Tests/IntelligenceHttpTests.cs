extern alias IdentityHost;
extern alias SecurityHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Work;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;
using SecurityHost::Vigiloom.Security.Domain.Intelligence;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IntelligenceHttpTests(TestContext context)
{
    [TestMethod]
    public Task UbuntuVersion_CanBeActivatedAndReportedOutdated() =>
        IntelligenceTestSite.ExecuteAsync(async (factory, security, identity, token) =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource? source = new() { Key = "ubuntu-osv", Enabled = true, LastSuccessfulCheckAt = now };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = "ubuntu-test", RetrievedAt = now,
                Digest = new byte[32], Artifact = [], SchemaVersion = "osv-1", MappingVersion = "ubuntu-osv-v1",
                LicenseEvidence = "Canonical Ubuntu Security Notices, CC BY-SA 4.0; https://github.com/canonical/ubuntu-security-notices/blob/main/LICENSE",
                RecordCount = 1, Normalized = true };
            source.LastObservedRevisionId = revision.Id;
            byte[] digest = Enumerable.Repeat((byte)7, 32).ToArray();
            const string advisory = "UBUNTU-CVE-2025-0012";
            await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
            {
                db.IntelligenceSources.Add(source);
                db.IntelligenceRevisions.Add(revision);
                db.UbuntuDocuments.Add(new UbuntuDocument { Digest = digest, MappingVersion = revision.MappingVersion, AdvisoryId = advisory,
                    Compressed = [1], OriginalLength = 1, ModifiedAt = now });
                db.UbuntuRevisionDocuments.Add(new UbuntuRevisionDocument { RevisionId = revision.Id, Digest = digest,
                    MappingVersion = revision.MappingVersion, AdvisoryId = advisory });
                await db.SaveChangesAsync(token);
            }
            using HttpClient admin = PingTestSite.Client(factory);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await CookieApi.UseAntiforgeryAsync(admin, token);
            await ActivateAsync(admin, source.Id, revision.Id, token);
            await using SecurityAnalysisDbContext verify = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(revision.Id, (await verify.IntelligenceActivations.SingleAsync(x => x.SourceId == source.Id, token)).RevisionId);
            IntelligenceRevision newer = new()
            { SourceId = source.Id, UpstreamVersion = "ubuntu-newer", RetrievedAt = now,
                Digest = Enumerable.Repeat((byte)9, 32).ToArray(), Artifact = [], SchemaVersion = revision.SchemaVersion,
                MappingVersion = revision.MappingVersion, LicenseEvidence = revision.LicenseEvidence, RecordCount = 1, Normalized = true };
            verify.IntelligenceRevisions.Add(newer);
            await verify.SaveChangesAsync(token);
            await verify.IntelligenceSources.Where(x => x.Id == source.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.LastObservedRevisionId, newer.Id), token);
            IntelligenceSourceView reported = await SourceAsync(admin, source.Id, token);
            Assert.AreEqual(revision.Id, reported.ActiveRevisionId);
            Assert.IsTrue(reported.ActiveVersionOutdated);
        }, context.CancellationToken);

    [TestMethod]
    public Task OfflineImport_RequiresAdministratorAndAntiforgery_AndShowsProvenance() =>
        IntelligenceTestSite.ExecuteAsync(async (factory, security, identity, token) =>
        {
            IntelligenceSource source = new() { Key = "cisa-kev", Enabled = true };
            await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
            { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            using HttpClient admin = PingTestSite.Client(factory);
            using HttpClient reader = PingTestSite.Client(factory);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            string uploadUrl = $"/settings/intelligence/{source.Id:D}/offline-import";
            byte[] payload = System.Text.Encoding.UTF8.GetBytes($"{{\"catalogVersion\":\"offline-test\",\"dateReleased\":\"{DateTimeOffset.UtcNow:O}\",\"count\":0,\"vulnerabilities\":[]}}");
            MultipartFormDataContent Upload(bool includeFile = true)
            {
                MultipartFormDataContent content = new();
                if (includeFile) content.Add(new ByteArrayContent(payload), "file", "catalog.json");
                return content;
            }
            using (MultipartFormDataContent content = Upload()) using (HttpResponseMessage response = await admin.PostAsync(uploadUrl, content, token)) Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            await CookieApi.UseAntiforgeryAsync(admin, token);
            using (MultipartFormDataContent content = Upload(false)) using (HttpResponseMessage response = await admin.PostAsync(uploadUrl, content, token)) Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            using (MultipartFormDataContent content = Upload()) using (HttpResponseMessage response = await reader.PostAsync(uploadUrl, content, token))
                Assert.IsFalse(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location?.ToString().Contains("import=saved", StringComparison.Ordinal) == true);
            await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
                Assert.AreEqual(0, await db.OfflineImports.CountAsync(token));
            using (MultipartFormDataContent content = Upload()) using (HttpResponseMessage response = await admin.PostAsync(uploadUrl, content, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
                Assert.Contains("import=saved", response.Headers.Location!.ToString());
            }
            string sourcePath = $"/api/v1/admin/intelligence/sources/{source.Id:D}";
            using HttpResponseMessage imported = await admin.GetAsync(sourcePath + "/revisions", token);
            imported.EnsureSuccessStatusCode();
            IntelligenceRevisionPage? revisions = await imported.Content.ReadFromJsonAsync<IntelligenceRevisionPage>(token);
            Assert.IsNotNull(revisions);
            IntelligenceRevisionView revision = Assert.ContainsSingle(revisions.Items);
            Assert.AreEqual("offline-test", revision.UpstreamVersion);
            Assert.IsNotNull(revision.LastOfflineImportAt);
            Guid revisionId = revision.Id;
            IntelligenceSourceView state = await SourceAsync(admin, source.Id, token);
            IntelligenceActivationRequest activation = new(revisionId, state.ActiveRevisionId, state.ActivationVersion, true);
            using (HttpResponseMessage unconfirmed = await admin.PostAsJsonAsync(sourcePath + "/activation", activation, token))
            {
                Assert.AreEqual(HttpStatusCode.Conflict, unconfirmed.StatusCode);
                Assert.Contains("offline-confirmation-required", await unconfirmed.Content.ReadAsStringAsync(token));
            }
            await ActivateAsync(admin, source.Id, revisionId, token, confirmOffline: true);
            OperationAudit[] audit = await ReadAuditsAsync(security, token);
            Assert.IsTrue(audit.Any(x => x.ResourceId == source.Id && x.Details is IntelligenceOfflineImported detail && detail.RevisionId == revisionId));
        }, context.CancellationToken);

    [TestMethod]
    public Task ManagementApi_ActivatesVersionAndProtectsCredential() =>
        IntelligenceTestSite.ExecuteAsync(async (factory, security, identity, token) =>
        {
            IntelligenceSource kev = new() { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow };
            IntelligenceSource gh = new() { Key = "github-reviewed", Enabled = true };
            IntelligenceSource sigma = new() { Key = "sigmahq-rules", Enabled = true };
            IntelligenceSource signature = new()
            { Key = "signature-base", Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow,
                LastError = "Signature-Base license unavailable or changed." };
            IntelligenceRevision revision = new()
            { SourceId = kev.Id, UpstreamVersion = "v-test", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = [], SchemaVersion = "a795af4c4afc47df12906b4c04e656156cf06493", MappingVersion = "kev-cve-v1",
                LicenseEvidence = "CISA KEV: CC0-1.0; cisagov/kev-data@a795af4c4afc47df12906b4c04e656156cf06493", RecordCount = 1, Normalized = true };
            IntelligenceRevision secondRevision = new()
            { SourceId = kev.Id, UpstreamVersion = "v-test-2", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = Enumerable.Repeat((byte)1, 32).ToArray(), Artifact = [], SchemaVersion = revision.SchemaVersion, MappingVersion = revision.MappingVersion,
                LicenseEvidence = revision.LicenseEvidence, RecordCount = 1, Normalized = true };
            IntelligenceRevision sigmaRevision = new()
            { SourceId = sigma.Id, UpstreamVersion = "test-sigma-commit", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = [], SchemaVersion = "sigma-yaml-source-v1", MappingVersion = "sigma-rule-source-v2",
                LicenseEvidence = "SigmaHQ rules: DRL-1.1, subject to individual rule terms; SigmaHQ/sigma@54967d64e6dda2b4daa81f47f7a8bf1f591b68a0", RecordCount = 1, Normalized = true };
            SigmaRule rule = new()
            { RevisionId = sigmaRevision.Id, Path = "rules/windows/example.yml", RuleId = "sample-rule", Title = "Example behavior",
                Author = "Example Author", Product = "windows", Digest = new byte[32], Content = System.Text.Encoding.UTF8.GetBytes("SECRET-RULE-CONTENT") };
            IntelligenceRevision signatureRevision = new()
            { SourceId = signature.Id, UpstreamVersion = "signature-test", RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = [], SchemaVersion = "signature-base-files-v1", MappingVersion = "signature-base-source-v2",
                LicenseEvidence = "Signature-Base repository terms and per-rule exceptions require review; Neo23x0/signature-base@eb8c53cb08ed103d031fe9c98d1d23e94904839d", RecordCount = 2, Normalized = true };
            SignatureFile signatureFile = new()
            { RevisionId = signatureRevision.Id, Path = "iocs/hash-iocs.txt", Kind = 0,
                Digest = new byte[32], Content = System.Text.Encoding.UTF8.GetBytes("SECRET-IOC-CONTENT") };
            byte[] yaraBytes = System.Text.Encoding.UTF8.GetBytes("rule example {\n meta:\n author = \"<script>alert(1)</script>\"\n license = \"Example\"\n condition: true\n}");
            SignatureFile yaraFile = new()
            { RevisionId = signatureRevision.Id, Path = "yara/example.yar", Kind = 1,
                Digest = SHA256.HashData(yaraBytes), Content = yaraBytes };
            await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
            {
                db.IntelligenceSources.AddRange(kev, gh, sigma, signature); db.IntelligenceRevisions.AddRange(revision, secondRevision, sigmaRevision, signatureRevision);
                db.SigmaRules.Add(rule); db.SignatureFiles.AddRange(signatureFile, yaraFile); await db.SaveChangesAsync(token);
                db.IocEntries.Add(new IocEntry { SignatureFileRowId = signatureFile.RowId, LineNumber = 1, Kind = "unsupported", Reason = "invalid-hash" });
                await db.SaveChangesAsync(token);
            }
            using HttpClient admin = PingTestSite.Client(factory);
            await PingTestSite.LoginAsync(admin, "admin", token);
            using (HttpResponseMessage rulesResponse = await admin.GetAsync($"/api/v1/admin/intelligence/sources/{sigma.Id:D}/revisions/{sigmaRevision.Id:D}/sigma-rules", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, rulesResponse.StatusCode);
                string body = await rulesResponse.Content.ReadAsStringAsync(token);
                Assert.Contains("Example behavior", body);
                Assert.DoesNotContain("SECRET-RULE-CONTENT", body);
            }
            using (HttpResponseMessage response = await admin.GetAsync($"/api/v1/admin/intelligence/sources/{signature.Id:D}/revisions/{signatureRevision.Id:D}/signature-files", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                string body = await response.Content.ReadAsStringAsync(token);
                Assert.Contains("iocs/hash-iocs.txt", body);
                Assert.DoesNotContain("SECRET-IOC-CONTENT", body);
            }
            string evidenceUrl = $"/api/v1/admin/intelligence/sources/{signature.Id:D}/revisions/{signatureRevision.Id:D}/signature-evidence?path=yara%2Fexample.yar";
            using (HttpResponseMessage response = await admin.GetAsync(evidenceUrl, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
                SignatureEvidenceView? evidence = await response.Content.ReadFromJsonAsync<SignatureEvidenceView>(cancellationToken: token);
                Assert.IsNotNull(evidence); Assert.IsTrue(evidence.IntegrityValid); Assert.HasCount(2, evidence.Lines);
            }
            using (HttpResponseMessage response = await admin.GetAsync(evidenceUrl + "&line=3", token))
            {
                SignatureEvidenceView? evidence = await response.Content.ReadFromJsonAsync<SignatureEvidenceView>(cancellationToken: token);
                Assert.IsNotNull(evidence); Assert.AreEqual(3, evidence.ContextLine); Assert.IsNotNull(evidence.Context);
                Assert.IsTrue(evidence.Context.Any(x => x.Text.Contains("rule example", StringComparison.Ordinal)));
            }
            using (HttpClient anon = PingTestSite.Client(factory))
            using (HttpResponseMessage forbidden = await anon.GetAsync(evidenceUrl, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, forbidden.StatusCode);
            string issuesUrl = $"/api/v1/admin/intelligence/sources/{signature.Id:D}/revisions/{signatureRevision.Id:D}/ioc-issues?path=iocs%2Fhash-iocs.txt";
            using (HttpResponseMessage response = await admin.GetAsync(issuesUrl, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                string body = await response.Content.ReadAsStringAsync(token);
                Assert.Contains("invalid-hash", body);
                Assert.DoesNotContain("SECRET-IOC-CONTENT", body);
            }
            using (HttpClient anon = PingTestSite.Client(factory))
            using (HttpResponseMessage forbidden = await anon.GetAsync(issuesUrl, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, forbidden.StatusCode);
            await CookieApi.UseAntiforgeryAsync(admin, token);
            await ActivateAsync(admin, kev.Id, revision.Id, token);
            await ActivateAsync(admin, kev.Id, secondRevision.Id, token);
            using (HttpResponseMessage revoked = await admin.PostAsync(
                $"/api/v1/admin/intelligence/sources/{kev.Id:D}/revisions/{secondRevision.Id:D}/revoke", null, token))
                Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
            Assert.IsTrue((await SourceAsync(admin, kev.Id, token)).ActiveUnavailable);
            await ActivateAsync(admin, kev.Id, revision.Id, token);
            OperationAudit[] revisionAudits = await ReadAuditsAsync(security, token);
            Assert.IsTrue(revisionAudits.Any(item => item.ResourceId == kev.Id && item.Details is IntelligenceRevisionRevoked revoked && revoked.RevisionId == secondRevision.Id));

            string credentialUrl = $"/api/v1/admin/intelligence/sources/{gh.Id:D}/advisory-credential";
            IntelligenceSourceView sourceState = await SourceAsync(admin, gh.Id, token);
            using (HttpResponseMessage response = await admin.PutAsJsonAsync(credentialUrl, new AdvisoryCredentialUpdate(sourceState.Version, false, "sensitive-test-token"), token))
                Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            sourceState = await SourceAsync(admin, gh.Id, token);
            Assert.IsTrue(sourceState.HasCredential);
            Assert.DoesNotContain("sensitive-test-token", JsonSerializer.Serialize(sourceState));
            using (HttpResponseMessage cleared = await admin.PutAsJsonAsync(credentialUrl, new AdvisoryCredentialUpdate(sourceState.Version, true, null), token))
                Assert.AreEqual(HttpStatusCode.NoContent, cleared.StatusCode);
            OperationAudit[] credentialAudits = await ReadAuditsAsync(security, token);
            Assert.IsTrue(credentialAudits.Any(x => x.ResourceId == gh.Id && x.Details is AdvisoryCredentialChanged { Configured: true }));
            Assert.DoesNotContain("sensitive-test-token", JsonSerializer.Serialize(credentialAudits));
            await using SecurityAnalysisDbContext check = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(revision.Id, (await check.IntelligenceActivations.SingleAsync(x => x.SourceId == kev.Id, token)).RevisionId);
            Assert.IsTrue((await check.IntelligenceRevisions.SingleAsync(x => x.Id == secondRevision.Id, token)).Revoked);
            Assert.IsNull((await check.IntelligenceSources.SingleAsync(x => x.Id == gh.Id, token)).ProtectedCredential);
        }, context.CancellationToken);

    [TestMethod]
    public Task ManagementPage_ProtectsAccessAndSavesSourcePolicy() =>
        IntelligenceTestSite.ExecuteAsync(async (factory, security, identity, token) =>
        {
            IntelligenceSource source = new() { Key = "cisa-kev", Enabled = true };
            await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
            { db.IntelligenceSources.Add(source); await db.SaveChangesAsync(token); }
            using HttpClient anonymous = PingTestSite.Client(factory);
            using HttpClient reader = PingTestSite.Client(factory);
            using HttpClient admin = PingTestSite.Client(factory);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            string url = $"/settings/intelligence?source={source.Id:D}";
            using (HttpResponseMessage response = await anonymous.GetAsync(url, token)) Assert.AreNotEqual(HttpStatusCode.OK, response.StatusCode);
            using (HttpResponseMessage response = await reader.GetAsync(url, token)) Assert.AreNotEqual(HttpStatusCode.OK, response.StatusCode);
            using HttpResponseMessage page = await admin.GetAsync(url, token);
            Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument? document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            Assert.Contains("CISA Known Exploited Vulnerabilities", document.Body!.TextContent);
            AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "intelligence-edit");
            Dictionary<string, string> fields = form.QuerySelectorAll("input[type=hidden][name]")
                .ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            fields["Input.Enabled"] = "false";
            fields["Input.Interval"] = "21600";
            fields["Input.Stale"] = "259200";
            fields["Input.Bytes"] = "1024";
            fields["Input.Records"] = "50000";
            using (HttpResponseMessage saved = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token))
                Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            fields["Input.Interval"] = "43200";
            using (HttpResponseMessage stale = await admin.PostAsync(url, new FormUrlEncodedContent(fields), token))
                Assert.Contains("無法儲存來源設定", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync(token)));
            IntelligenceSourceView current = await SourceAsync(admin, source.Id, token);
            Assert.IsFalse(current.Enabled);
            Assert.AreEqual(21600, current.UpdateIntervalSeconds);
            Assert.AreEqual(1024, current.MaximumBytes);
            OperationAudit[] audit = await ReadAuditsAsync(security, token);
            Assert.IsTrue(audit.Any(item => item.ResourceId == source.Id && item.Details is IntelligencePolicyChanged changed && !changed.Current.Enabled));
        }, context.CancellationToken);

    [TestMethod]
    public Task Management_RequiresAdministratorAndAntiforgery_AndNeverReturnsArtifact() =>
        IntelligenceTestSite.ExecuteAsync(async (factory, security, identity, token) =>
        {
            IntelligenceSource source = new() { Key = "cisa-kev", Enabled = true, LastSuccessfulCheckAt = DateTimeOffset.UtcNow };
            IntelligenceSource advisorySource = new() { Key = "github-reviewed", Enabled = true };
            string secret = "SECRET-ARTIFACT-MUST-NOT-BE-RETURNED";
            IntelligenceRevision revision = new()
            {
                SourceId = source.Id, UpstreamVersion = "v1", ReleasedAt = DateTimeOffset.UtcNow, RetrievedAt = DateTimeOffset.UtcNow,
                Digest = new byte[32], Artifact = System.Text.Encoding.UTF8.GetBytes(secret),
                SchemaVersion = "a795af4c4afc47df12906b4c04e656156cf06493", MappingVersion = "kev-cve-v1",
                LicenseEvidence = "CISA KEV: CC0-1.0; cisagov/kev-data@a795af4c4afc47df12906b4c04e656156cf06493", RecordCount = 1, Normalized = true
            };
            await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
            {
                db.IntelligenceSources.Add(source);
                db.IntelligenceSources.Add(advisorySource);
                db.IntelligenceRevisions.Add(revision);
                await db.SaveChangesAsync(token);
                db.AdvisoryImports.Add(new AdvisoryImport { SourceId = advisorySource.Id, SourceVersion = advisorySource.Version,
                    WindowStart = new(2023, 1, 1), WindowEnd = new(2023, 2, 1), StartedAt = DateTimeOffset.UtcNow,
                    Cursor = "SECRET-CURSOR", FailureCode = "fetch-failed" });
                await db.SaveChangesAsync(token);
            }
            string apiCredential;
            await using (AsyncServiceScope scope = identity.Services.CreateAsyncScope())
            {
                Account? account = await scope.ServiceProvider.GetRequiredService<UserManager<Account>>().FindByNameAsync("admin");
                Assert.IsNotNull(account);
                byte[] bytes = RandomNumberGenerator.GetBytes(32);
                ApiCredential credential = new("test", SHA256.HashData(bytes), true, DateTimeOffset.UtcNow.AddDays(1), account.Id);
                IdentityAccessDbContext db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
                db.ApiCredentials.Add(credential);
                await db.SaveChangesAsync(token);
                apiCredential = $"vlg_{credential.Id:D}.{WebEncoders.Base64UrlEncode(bytes)}";
            }
            using HttpClient anonymous = PingTestSite.Client(factory);
            using HttpClient reader = PingTestSite.Client(factory);
            using HttpClient admin = PingTestSite.Client(factory);
            using HttpClient api = PingTestSite.Client(factory);
            api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiCredential);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            const string path = "/api/v1/admin/intelligence/sources/";
            using (HttpResponseMessage result = await anonymous.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Forbidden, result.StatusCode);
            using (HttpResponseMessage result = await api.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await admin.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.IsTrue(result.Headers.CacheControl?.NoStore);
                string body = await result.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain(secret, body);
            }
            using (HttpResponseMessage result = await admin.GetAsync($"{path}{source.Id:D}/revisions", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.DoesNotContain(secret, await result.Content.ReadAsStringAsync(token));
            }
            string progressPath = $"{path}{advisorySource.Id:D}/advisory-progress";
            AdvisoryImportProgressView? advisoryProgress = null;
            using (HttpResponseMessage result = await anonymous.GetAsync(progressPath, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await reader.GetAsync(progressPath, token)) Assert.AreEqual(HttpStatusCode.Forbidden, result.StatusCode);
            using (HttpResponseMessage result = await api.GetAsync(progressPath, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await admin.GetAsync(progressPath, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.IsTrue(result.Headers.CacheControl?.NoStore);
                string body = await result.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain("SECRET-CURSOR", body);
                advisoryProgress = JsonSerializer.Deserialize<AdvisoryImportProgressView>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Assert.IsNotNull(advisoryProgress);
                Assert.AreEqual("failed", advisoryProgress.State);
                Assert.AreEqual("fetch-failed", advisoryProgress.FailureCode);
            }
            using (HttpResponseMessage result = await admin.GetAsync($"{path}{source.Id:D}/advisory-progress", token)) Assert.AreEqual(HttpStatusCode.NotFound, result.StatusCode);
            using (HttpResponseMessage result = await admin.GetAsync($"{path}?page=0", token)) Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
            using (HttpResponseMessage result = await admin.GetAsync($"{path}{Guid.CreateVersion7():D}/revisions", token)) Assert.AreEqual(HttpStatusCode.NotFound, result.StatusCode);
            IntelligenceActivationRequest request = new(revision.Id, null, "", false);
            using (HttpResponseMessage result = await admin.PostAsJsonAsync($"{path}{source.Id:D}/activation", request, token)) Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.IsNotNull(advisoryProgress?.ImportId);
            Assert.IsNotNull(advisoryProgress.Version);
            AdvisoryImportRecoveryRequest recovery = new(advisoryProgress.ImportId.Value, advisoryProgress.Version);
            string recoveryPath = $"{path}{advisorySource.Id:D}/advisory-recovery";
            string credentialPath = $"{path}{advisorySource.Id:D}/advisory-credential";
            AdvisoryCredentialUpdate credentialUpdate = new(Convert.ToBase64String(advisorySource.Version), false, "sensitive-github-token");
            using (HttpResponseMessage result = await anonymous.PostAsJsonAsync(recoveryPath, recovery, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await reader.PostAsJsonAsync(recoveryPath, recovery, token)) Assert.AreEqual(HttpStatusCode.Forbidden, result.StatusCode);
            using (HttpResponseMessage result = await api.PostAsJsonAsync(recoveryPath, recovery, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await admin.PostAsJsonAsync(recoveryPath, recovery, token)) Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
            using (HttpResponseMessage result = await anonymous.PutAsJsonAsync(credentialPath, credentialUpdate, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await reader.PutAsJsonAsync(credentialPath, credentialUpdate, token)) Assert.AreEqual(HttpStatusCode.Forbidden, result.StatusCode);
            using (HttpResponseMessage result = await api.PutAsJsonAsync(credentialPath, credentialUpdate, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            using (HttpResponseMessage result = await admin.PutAsJsonAsync(credentialPath, credentialUpdate, token)) Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
            using (HttpResponseMessage anti = await admin.GetAsync("/api/v1/session/antiforgery", token))
            using (JsonDocument json = JsonDocument.Parse(await anti.Content.ReadAsStringAsync(token)))
                admin.DefaultRequestHeaders.Add("RequestVerificationToken", json.RootElement.GetProperty("requestToken").GetString());
            using (HttpResponseMessage result = await admin.PostAsJsonAsync(recoveryPath, recovery with { Version = Convert.ToBase64String(new byte[8]) }, token)) Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
            using (HttpResponseMessage result = await admin.PostAsJsonAsync(recoveryPath, recovery, token)) Assert.AreEqual(HttpStatusCode.NoContent, result.StatusCode);
            using (HttpResponseMessage result = await admin.PostAsJsonAsync(recoveryPath, recovery, token)) Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
            using (HttpResponseMessage result = await admin.PutAsJsonAsync(credentialPath, credentialUpdate, token)) Assert.AreEqual(HttpStatusCode.NoContent, result.StatusCode);
            using (HttpResponseMessage result = await admin.PutAsJsonAsync(credentialPath, credentialUpdate, token)) Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
            using (HttpResponseMessage result = await admin.GetAsync(path, token))
            {
                string body = await result.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain("sensitive-github-token", body);
                IntelligenceSourcePage? items = JsonSerializer.Deserialize<IntelligenceSourcePage>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Assert.IsTrue(items?.Items.Single(x => x.Id == advisorySource.Id).HasCredential);
            }
            using (HttpResponseMessage result = await admin.PostAsJsonAsync($"{path}{source.Id:D}/activation", request, token)) Assert.AreEqual(HttpStatusCode.NoContent, result.StatusCode);
            using (HttpResponseMessage result = await admin.PostAsJsonAsync($"{path}{source.Id:D}/activation", request, token)) Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
            IntelligenceSourcePage? sourcePage = await admin.GetFromJsonAsync<IntelligenceSourcePage>(path, token);
            Assert.IsNotNull(sourcePage);
            IntelligenceSourceView current = sourcePage.Items.Single(x => x.Id == source.Id);
            IntelligencePolicyUpdate policy = new(true, 43_200, current.StaleAfterSeconds, current.MaximumBytes, current.MaximumRecords, current.Version);
            using (HttpResponseMessage result = await admin.PutAsJsonAsync($"{path}{source.Id:D}/policy", policy with { MaximumBytes = 67_108_865 }, token)) Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
            using (HttpResponseMessage result = await admin.PutAsJsonAsync($"{path}{source.Id:D}/policy", policy, token)) Assert.AreEqual(HttpStatusCode.NoContent, result.StatusCode);
            using (HttpResponseMessage result = await admin.PutAsJsonAsync($"{path}{source.Id:D}/policy", policy, token)) Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
            using (HttpResponseMessage result = await reader.PutAsJsonAsync($"{path}{source.Id:D}/policy", policy, token)) Assert.AreEqual(HttpStatusCode.Forbidden, result.StatusCode);
            using (HttpResponseMessage result = await api.PutAsJsonAsync($"{path}{source.Id:D}/policy", policy, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
            OperationAudit[] audit = await ReadAuditsAsync(security, token);
            Assert.IsTrue(audit.Any(x => x.Details is IntelligenceRevisionActivated));
            Assert.IsTrue(audit.Any(x => x.Details is IntelligencePolicyChanged));
            Assert.IsTrue(audit.Any(x => x.Details is AdvisoryImportAbandoned abandoned && abandoned.ImportId == recovery.ImportId));
            Assert.IsTrue(audit.Any(x => x.Details is AdvisoryCredentialChanged { Configured: true }));
        }, context.CancellationToken);
    private static async Task<IntelligenceSourceView> SourceAsync(HttpClient admin, Guid sourceId, CancellationToken token)
    {
        IntelligenceSourcePage? page = await admin.GetFromJsonAsync<IntelligenceSourcePage>("/api/v1/admin/intelligence/sources", token);
        Assert.IsNotNull(page);
        return page.Items.Single(item => item.Id == sourceId);
    }

    private static async Task ActivateAsync(HttpClient admin, Guid sourceId, Guid revisionId, CancellationToken token, bool confirmOffline = false)
    {
        IntelligenceSourceView source = await SourceAsync(admin, sourceId, token);
        IntelligenceActivationRequest input = new(revisionId, source.ActiveRevisionId, source.ActivationVersion, true, confirmOffline);
        using HttpResponseMessage response = await admin.PostAsJsonAsync($"/api/v1/admin/intelligence/sources/{sourceId:D}/activation", input, token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }

    private static async Task<OperationAudit[]> ReadAuditsAsync(WebApplicationFactory<SecurityHost::Program> security, CancellationToken token)
    {
        IDbContextFactory<SecurityAnalysisDbContext> contexts = security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>();
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        string[] payloads = await db.Database.SqlQueryRaw<string>("SELECT [Payload] AS [Value] FROM [scheduling].[Outbox]").ToArrayAsync(token);
        return payloads.Select(payload => JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(payload))
            .Where(request => request?.Kind == OperationAuditWork.Kind)
            .Select(request => JsonSerializer.Deserialize<OperationAudit>(request!.Payload)!).ToArray();
    }

}
