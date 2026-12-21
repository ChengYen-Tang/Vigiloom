extern alias IdentityHost;

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using IdentityHost::Vigiloom.Identity.Persistence;
using IdentityHost::Vigiloom.Identity.Domain;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ApiCredentialHttpTests
{
    public TestContext TestContext { get; set; } = null!;

    // Only Identity is part of this fixture. Do not wait for TCP timeouts rendering the dashboard behind the dialog.
    private sealed class IdentityOnly(Uri identity) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            request.RequestUri?.Authority == identity.Authority
                ? base.SendAsync(request, token)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    [TestMethod]
    public Task CredentialLifecycle_IsAuthorizedAuditedAndImmediatelyRevoked() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureServices(services => services.ConfigureHttpClientDefaults(client =>
                    client.AddHttpMessageHandler(() => new IdentityOnly(new Uri(identity.Address)))));
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Services:Identity:Url"] = identity.Address,
                    ["Services:Resources:Url"] = "http://127.0.0.1:1",
                    ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                    ["Services:Operations:Url"] = "http://127.0.0.1:1",
                    ["Hangfire:Enabled"] = "false",
                    ["Vigiloom:Authentication:RequestsPerMinute"] = "100"
                }));
            });
            IDbContextFactory<IdentityAccessDbContext> contexts = identity.Contexts;
            WebApplicationFactoryClientOptions settings = new() { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") };
            using HttpClient admin = factory.CreateClient(settings);
            using HttpClient client = factory.CreateClient(settings);
            async Task<(IDocument Document, Dictionary<string, string> Fields)> Form(string url, string name)
            {
                using HttpResponseMessage response = await admin.GetAsync(url, token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument doc = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                IElement form = doc.QuerySelectorAll("form").Single(e => e.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
                return (doc, form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(e => e.GetAttribute("name")!, e => e.GetAttribute("value") ?? ""));
            }
            async Task<HttpResponseMessage> Post(string url, string name, params (string Key, string Value)[] values)
            {
                (IDocument _, Dictionary<string, string> fields) = await Form(url, name);
                foreach ((string key, string value) in values) fields[key] = value;
                return await admin.PostAsync(url, new FormUrlEncodedContent(fields), token);
            }
            using (HttpResponseMessage denied = await client.GetAsync("/account/api-credentials", token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using (HttpResponseMessage anonymousApi = await client.GetAsync("/api/v1/access", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousApi.StatusCode);
            using (HttpResponseMessage login = await Post("/account/login", "login", ("Input.UserName", "admin"), ("Input.Password", "Strong-Password-123"))) Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
            using (HttpClient reader = factory.CreateClient(settings))
            {
                using HttpResponseMessage loginPage = await reader.GetAsync("/account/login", token);
                AngleSharp.Html.Dom.IHtmlDocument doc = await new HtmlParser().ParseDocumentAsync(await loginPage.Content.ReadAsStringAsync(token), token);
                IElement form = doc.QuerySelectorAll("form").Single(e => e.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "login");
                Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(e => e.GetAttribute("name")!, e => e.GetAttribute("value") ?? "");
                fields["Input.UserName"] = "reader"; fields["Input.Password"] = "Strong-Password-123";
                using HttpResponseMessage loggedIn = await reader.PostAsync("/account/login", new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.Redirect, loggedIn.StatusCode);
                IDocument readForm = await new HtmlParser().ParseDocumentAsync(await reader.GetStringAsync("/account/api-credentials?issue=true", token), token);
                Assert.IsNull(readForm.QuerySelector("[name='Input.CanWrite']"));
                Assert.IsNotNull(readForm.QuerySelector("[name='Input.Mcp']"));
                Assert.IsNotNull(readForm.QuerySelector("[name='Input.Api']"));
                using HttpResponseMessage denied = await reader.GetAsync("/settings/otlp-networks", token);
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using (HttpResponseMessage forged = await admin.PostAsync("/account/api-credentials?issue=true", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["_handler"] = "api-credential", ["Input.Name"] = "forged", ["Input.Days"] = "90", ["Input.Password"] = "Strong-Password-123"
            }), token)) Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
            using (HttpResponseMessage wrongPassword = await Post("/account/api-credentials?issue=true", "api-credential", ("Input.Name", "rejected"), ("Input.Api", "true"),
                ("Input.Days", "90"), ("Input.Password", "wrong")))
            {
                Assert.AreEqual(HttpStatusCode.OK, wrongPassword.StatusCode);
                Assert.IsNull((await new HtmlParser().ParseDocumentAsync(await wrongPassword.Content.ReadAsStringAsync(token), token)).QuerySelector("textarea[readonly]"));
            }
            IDocument issueForm = (await Form("/account/api-credentials?issue=true", "api-credential")).Document;
            IElement lifetime = issueForm.QuerySelector("input[name='Input.Days']")!;
            Assert.AreEqual("0", lifetime.GetAttribute("min"));
            Assert.AreEqual("365", lifetime.GetAttribute("max"));
            Assert.AreEqual("30", lifetime.GetAttribute("value"));
            async Task<string> Issue(string name, bool canWrite, string days)
            {
                using HttpResponseMessage response = await Post("/account/api-credentials?issue=true", "api-credential", ("Input.Name", name),
                    ("Input.Days", days), ("Input.Api", "true"), ("Input.CanWrite", canWrite ? "true" : "false"), ("Input.Password", "Strong-Password-123"));
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore);
                IDocument doc = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                Assert.IsNull(doc.QuerySelector("dialog .overlay, dialog table"));
                string? secret = doc.QuerySelector("[aria-labelledby='credential-title'] textarea[readonly]")?.TextContent;
                Assert.IsFalse(string.IsNullOrEmpty(secret));
                return secret!;
            }
            string first = await Issue("integration rotation", false, "0");
            string second = await Issue("integration rotation", true, "365");
            using (HttpResponseMessage list = await admin.GetAsync("/account/api-credentials", token))
            {
                string html = await list.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain(first, html);
                Assert.DoesNotContain(second, html);
                Assert.Contains("integration rotation", html);
                IDocument active = await new HtmlParser().ParseDocumentAsync(html, token);
                Assert.Contains("永不到期", active.QuerySelector("tbody")!.TextContent);
            }
            Guid id = Guid.ParseExact(first.Substring(4, 36), "D");
            Assert.AreEqual('7', id.ToString("D")[14]);
            Guid secondId = Guid.ParseExact(second.Substring(4, 36), "D");
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                ApiCredential record = await db.ApiCredentials.SingleAsync(x => x.Id == id, token);
                Assert.IsNull(record.ExpiresAt);
                Assert.IsNotNull((await db.ApiCredentials.SingleAsync(x => x.Id == secondId, token)).ExpiresAt);
                Assert.AreSequenceEqual(SHA256.HashData(WebEncoders.Base64UrlDecode(first[41..])), record.Verifier);
                Assert.AreEqual(2, await db.ApiCredentialAuditEvents.CountAsync(token));
                await db.Database.OpenConnectionAsync(token);
                await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = """
                    SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
                    JOIN sys.schemas s ON s.schema_id = t.schema_id
                    WHERE s.name = 'identity' AND t.name = 'ApiCredentials' AND
                    ((i.name = 'PK_ApiCredentials' AND i.is_primary_key = 1 AND i.type = 2) OR
                     (i.name = 'IX_ApiCredentials_RowId' AND i.is_unique = 1 AND i.type = 1))
                    """;
                Assert.AreEqual(2, (int)(await command.ExecuteScalarAsync(token))!);
            }
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first);
            using (HttpResponseMessage valid = await client.GetAsync("/api/v1/access", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, valid.StatusCode);
                Assert.IsTrue(valid.Headers.CacheControl?.NoStore);
                using JsonDocument json = JsonDocument.Parse(await valid.Content.ReadAsStringAsync(token));
                Assert.AreEqual(id.ToString("D"), json.RootElement.GetProperty("clientId").GetString());
                Assert.HasCount(1, json.RootElement.GetProperty("scopes").EnumerateArray());
            }
            using (HttpResponseMessage cannotManageAccounts = await client.GetAsync("/api/v1/accounts/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, cannotManageAccounts.StatusCode);
            using (HttpResponseMessage cannotViewPlatform = await client.GetAsync("/api/v1/operations/platform-status", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, cannotViewPlatform.StatusCode);
            foreach (string? source in new[] { "accounts", "api-credentials", "devices", "agent-identity", "agent-settings", "scheduling" })
                using (HttpResponseMessage cannotViewAudit = await client.GetAsync($"/api/v1/operations/audit-feed/{source}?from=2026-11-01T00%3A00%3A00Z&to=2026-11-02T00%3A00%3A00Z", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, cannotViewAudit.StatusCode);
            char[]? changed = first.ToCharArray(); changed[41] = changed[41] == 'A' ? 'B' : 'A';
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string(changed));
            using (HttpResponseMessage invalid = await client.GetAsync("/api/v1/access", token))
            {
                Assert.AreEqual(HttpStatusCode.Unauthorized, invalid.StatusCode);
                using JsonDocument json = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync(token));
                Assert.AreEqual("unauthorized", json.RootElement.GetProperty("code").GetString());
            }
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second);
            using (HttpResponseMessage valid = await client.GetAsync("/api/v1/access", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, valid.StatusCode);
                using JsonDocument json = JsonDocument.Parse(await valid.Content.ReadAsStringAsync(token));
                Assert.HasCount(2, json.RootElement.GetProperty("scopes").EnumerateArray());
            }
            string listUrl = "/account/api-credentials";
            string selectionUrl;
            using (HttpResponseMessage list = await admin.GetAsync(listUrl, token))
            {
                IDocument document = await new HtmlParser().ParseDocumentAsync(await list.Content.ReadAsStringAsync(token), token);
                IElement row = document.QuerySelectorAll("tbody tr").Single(element => element.QuerySelector("td:nth-child(2)")?.TextContent == "API · 唯讀");
                selectionUrl = row.QuerySelector("a")!.GetAttribute("href")!.Split('#')[0];
                Assert.AreEqual($"{listUrl}?revoke={id:D}", selectionUrl);
            }
            using (HttpResponseMessage rejected = await Post(selectionUrl, "api-credential", ("Input.Password", "wrong")))
            {
                IDocument document = await new HtmlParser().ParseDocumentAsync(await rejected.Content.ReadAsStringAsync(token), token);
                Assert.IsNotNull(document.QuerySelector("dialog[data-workspace-dialog] [role=alert]"));
                Assert.IsNull(document.QuerySelector("dialog .overlay, dialog table"));
                Assert.AreEqual(listUrl, document.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
            }
            using (HttpResponseMessage revoke = await Post(selectionUrl, "api-credential", ("Input.Password", "Strong-Password-123")))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, revoke.StatusCode);
                string message = await admin.GetStringAsync(revoke.Headers.Location, token);
                IDocument result = await new HtmlParser().ParseDocumentAsync(message, token);
                Assert.Contains(status => status.TextContent.Contains("憑證已撤銷", StringComparison.Ordinal),
                    result.QuerySelectorAll("dialog [role=status]"));
                Assert.AreEqual(1, result.QuerySelectorAll("dialog tbody tr").Length);
            }
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first);
            using (HttpResponseMessage revoked = await client.GetAsync("/api/v1/access", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second);
            using (HttpResponseMessage stillValid = await client.GetAsync("/api/v1/access", token)) Assert.AreEqual(HttpStatusCode.OK, stillValid.StatusCode);
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                ApiCredential? record = await db.ApiCredentials.SingleAsync(x => x.Id == secondId, token);
                db.Entry(record).Property(x => x.ExpiresAt).CurrentValue = DateTimeOffset.UtcNow.AddMinutes(-1);
                await db.SaveChangesAsync(token);
                Assert.AreEqual(3, await db.ApiCredentialAuditEvents.CountAsync(token));
            }
            using (HttpResponseMessage expired = await client.GetAsync("/api/v1/access", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, expired.StatusCode);
            foreach ((string filter, int count, string label) in new (string, int, string)[]
                { ("", 0, "有效"), ("expired", 1, "已到期"), ("revoked", 1, "已撤銷"), ("all", 2, "全部") })
            {
                string html = await admin.GetStringAsync($"{listUrl}?status={filter}&ReturnUrl=%2Fdevices", token);
                IDocument view = await new HtmlParser().ParseDocumentAsync(html, token);
                Assert.AreEqual(label, view.QuerySelector(".credential-filters [aria-current]")?.TextContent);
                Assert.AreEqual(count, view.QuerySelectorAll("dialog tbody tr").Length);
                Assert.AreEqual("/devices", view.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
                if (count == 1) Assert.AreEqual(label, view.QuerySelector("dialog td:nth-child(4)")?.TextContent);
            }
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                Guid creator = await db.ApiCredentials.Where(x => x.Id == id).Select(x => x.CreatedBy).SingleAsync(token);
                for (int i = 0; i < 50; i++)
                    db.ApiCredentials.Add(new ApiCredential($"test {i}", RandomNumberGenerator.GetBytes(32), false, DateTimeOffset.UtcNow.AddDays(1), creator));
                await db.SaveChangesAsync(token);
            }
            string expiredList = await admin.GetStringAsync(listUrl + "?status=expired", token);
            IDocument singlePage = await new HtmlParser().ParseDocumentAsync(expiredList, token);
            Assert.AreEqual(1, singlePage.QuerySelectorAll("dialog tbody tr").Length);
            Assert.Contains("integration rotation", singlePage.QuerySelector("dialog tbody")!.TextContent);
            string all = await admin.GetStringAsync(listUrl + "?status=all&ReturnUrl=%2Fdevices", token);
            IDocument firstPage = await new HtmlParser().ParseDocumentAsync(all, token);
            string next = firstPage.QuerySelector("dialog a[href*='page=2']")!.GetAttribute("href")!;
            Assert.AreEqual(listUrl + "?status=all&page=2&ReturnUrl=%2Fdevices", next);
            IDocument lastPage = await new HtmlParser().ParseDocumentAsync(await admin.GetStringAsync(next, token), token);
            Assert.AreEqual(2, lastPage.QuerySelectorAll("dialog tbody tr").Length);
            using HttpResponseMessage issued = await Post("/account/api-credentials?issue=true", "api-credential",
                ("Input.Name", "MCP integration"), ("Input.Days", "30"), ("Input.Mcp", "true"), ("Input.CanWrite", "true"), ("Input.Password", "Strong-Password-123"));
            IDocument confirmation = await new HtmlParser().ParseDocumentAsync(await issued.Content.ReadAsStringAsync(token), token);
            string mcp = confirmation.QuerySelector("textarea[readonly]")!.TextContent;
            Assert.StartsWith("vlg_", mcp);
            Assert.IsNotNull(confirmation.QuerySelector("input[readonly][value$='/mcp']"));
            string updated = await admin.GetStringAsync(listUrl, token);
            IDocument updatedList = await new HtmlParser().ParseDocumentAsync(updated, token);
            Assert.Contains("MCP · 管理員", updatedList.QuerySelector("tbody")!.TextContent);
            Assert.DoesNotContain(mcp, updated);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", mcp);
            using HttpResponseMessage mcpDenied = await client.GetAsync("/api/v1/access", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, mcpDenied.StatusCode);
        }, TestContext.CancellationToken);
}
