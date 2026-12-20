extern alias IdentityHost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using IdentityHost::Vigiloom.Identity.Persistence;
using IdentityHost::Vigiloom.Identity.Domain;
using Vigiloom.Contracts.Operations;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AccountManagementHttpTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task AdministratorCanCreateAccount_ReaderCanResetAndChangePassword_ButCannotManage() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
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
            using HttpClient admin = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
            using HttpClient reader = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
            using (HttpClient httpAdmin = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("http://localhost") }))
            {
                await PingTestSite.LoginAsync(httpAdmin, "admin", token);
                using HttpResponseMessage authenticated = await httpAdmin.GetAsync("/api/v1/session/antiforgery", token);
                Assert.AreEqual(HttpStatusCode.OK, authenticated.StatusCode);
            }

            async Task<(IDocument Document, Dictionary<string, string> Fields)> Form(HttpClient client, string url, string formName)
            {
                using HttpResponseMessage response = await client.GetAsync(url, token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                IElement form = document.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == formName);
                Dictionary<string, string> fields = form.QuerySelectorAll("input[type=hidden][name]")
                    .ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
                return (document, fields);
            }
            async Task<HttpResponseMessage> Post(HttpClient client, string url, string name, params (string Key, string Value)[] values)
            {
                (IDocument _, Dictionary<string, string> fields) = await Form(client, url, name);
                foreach ((string key, string value) in values) fields[key] = value;
                return await client.PostAsync(url, new FormUrlEncodedContent(fields), token);
            }
            using (HttpResponseMessage login = await Post(admin, "/account/login", "login", ("Input.UserName", "admin"), ("Input.Password", "Strong-Password-123")))
                Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
            using HttpResponseMessage created = await Post(admin, "/account/manage?create=true", "account-manage", ("Input.UserName", "managed-reader"), ("Input.Role", "Read only"));
            Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument createdDocument = await new HtmlParser().ParseDocumentAsync(await created.Content.ReadAsStringAsync(token), token);
            string? code = createdDocument.QuerySelector("[aria-labelledby='account-editor'] textarea[readonly]")?.TextContent;
            Assert.IsFalse(string.IsNullOrWhiteSpace(code));
            Assert.IsTrue(created.Headers.CacheControl?.NoStore);

            const string destination = "/devices?group=lab&page=2";
            string returnQuery = "?ReturnUrl=" + Uri.EscapeDataString(destination);
            (IDocument loginPage, Dictionary<string, string> _) = await Form(reader, "/account/login" + returnQuery, "login");
            string resetUrl = loginPage.QuerySelector("a[href^='/account/reset-password']")!.GetAttribute("href")!;
            Assert.AreEqual("/account/reset-password" + returnQuery, resetUrl);
            (IDocument resetPage, Dictionary<string, string> _) = await Form(reader, resetUrl, "reset-password");
            Assert.IsNotNull(resetPage.QuerySelector($"a[href='/account/login{returnQuery}']"));
            using HttpResponseMessage reset = await Post(reader, resetUrl, "reset-password", ("Input.UserName", "managed-reader"),
                ("Input.Code", code!), ("Input.Password", "123"), ("Input.ConfirmPassword", "123"));
            Assert.AreEqual(HttpStatusCode.Redirect, reset.StatusCode);
            string returnToLogin = reset.Headers.Location!.PathAndQuery;
            Assert.AreEqual("/account/login" + returnQuery, returnToLogin);
            using (HttpResponseMessage login = await Post(reader, returnToLogin, "login", ("Input.UserName", "managed-reader"), ("Input.Password", "123")))
                Assert.AreEqual(destination, login.Headers.Location?.PathAndQuery);
            using (HttpClient anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") }))
            using (HttpResponseMessage denied = await anonymous.GetAsync("/api/v1/accounts/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (HttpResponseMessage denied = await reader.GetAsync("/api/v1/accounts/", token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage noCsrf = await admin.PostAsJsonAsync("/api/v1/accounts/", new { userName = "api-reader", role = "Read only" }, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, noCsrf.StatusCode);
            using (HttpResponseMessage anti = await admin.GetAsync("/api/v1/session/antiforgery", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, anti.StatusCode);
                using JsonDocument json = JsonDocument.Parse(await anti.Content.ReadAsStringAsync(token));
                admin.DefaultRequestHeaders.Add("RequestVerificationToken", json.RootElement.GetProperty("requestToken").GetString());
            }
            Guid apiId;
            using (HttpResponseMessage apiCreated = await admin.PostAsJsonAsync("/api/v1/accounts/", new { userName = "api-reader", role = "Read only" }, token))
            {
                Assert.AreEqual(HttpStatusCode.Created, apiCreated.StatusCode);
                Assert.IsTrue(apiCreated.Headers.CacheControl?.NoStore);
                using JsonDocument json = JsonDocument.Parse(await apiCreated.Content.ReadAsStringAsync(token));
                apiId = json.RootElement.GetProperty("id").GetGuid();
                Assert.IsFalse(string.IsNullOrEmpty(json.RootElement.GetProperty("setupCode").GetString()));
            }
            using (HttpResponseMessage apiGet = await admin.GetAsync($"/api/v1/accounts/{apiId}", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, apiGet.StatusCode);
                string body = await apiGet.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain("password", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("setupCode", body, StringComparison.OrdinalIgnoreCase);
            }
            using (HttpResponseMessage renamed = await admin.PutAsJsonAsync($"/api/v1/accounts/{apiId}/name", new { userName = "api-renamed" }, token)) Assert.AreEqual(HttpStatusCode.NoContent, renamed.StatusCode);
            using (HttpResponseMessage invalidRole = await admin.PutAsJsonAsync($"/api/v1/accounts/{apiId}/role", new { role = "Unknown" }, token))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidRole.StatusCode);
                using JsonDocument json = JsonDocument.Parse(await invalidRole.Content.ReadAsStringAsync(token));
                Assert.AreEqual("bad_request", json.RootElement.GetProperty("code").GetString());
            }
            using (HttpResponseMessage role = await admin.PutAsJsonAsync($"/api/v1/accounts/{apiId}/role", new { role = "Administrator" }, token)) Assert.AreEqual(HttpStatusCode.NoContent, role.StatusCode);
            using (HttpResponseMessage apiReset = await admin.PostAsync($"/api/v1/accounts/{apiId}/password-reset", null, token)) Assert.AreEqual(HttpStatusCode.OK, apiReset.StatusCode);
            using (HttpResponseMessage deleted = await admin.DeleteAsync($"/api/v1/accounts/{apiId}", token)) Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
            using (HttpResponseMessage denied = await reader.GetAsync("/account/manage", token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
                using HttpRequestMessage request = new(HttpMethod.Get, denied.Headers.Location);
                request.Headers.AcceptLanguage.ParseAdd("en");
                using HttpResponseMessage page = await reader.SendAsync(request, token);
                IDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
                Assert.AreEqual("Access denied", document.QuerySelector("h1")!.TextContent);
            }
            using (HttpResponseMessage changed = await Post(reader, "/account/change-password", "change-password", ("Input.CurrentPassword", "123"),
                ("Input.NewPassword", "新密碼"), ("Input.ConfirmPassword", "新密碼")))
                Assert.AreEqual(HttpStatusCode.Redirect, changed.StatusCode);
            using (HttpResponseMessage signedOut = await reader.GetAsync("/account/change-password", token)) Assert.AreEqual(HttpStatusCode.Redirect, signedOut.StatusCode);
            using (HttpResponseMessage newLogin = await Post(reader, "/account/login", "login", ("Input.UserName", "managed-reader"), ("Input.Password", "新密碼")))
                Assert.AreEqual(HttpStatusCode.Redirect, newLogin.StatusCode);

            Guid readerId;
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
                readerId = (await db.Users.SingleAsync(user => user.NormalizedUserName == "MANAGED-READER", token)).Id;
            string detailUrl = $"/account/manage/{readerId}";
            using (HttpResponseMessage forbidden = await reader.GetAsync(detailUrl, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, forbidden.StatusCode);
                Assert.Contains("/account/access-denied", forbidden.Headers.Location?.OriginalString ?? "");
            }
            using (HttpResponseMessage rename = await Post(admin, detailUrl, "account-manage", ("Input.UserName", "reader2"), ("Input.Role", "Read only")))
                Assert.AreEqual(HttpStatusCode.Redirect, rename.StatusCode);
            using (HttpResponseMessage afterRename = await reader.GetAsync("/account/change-password", token))
                Assert.AreEqual(HttpStatusCode.Redirect, afterRename.StatusCode);
            using (HttpResponseMessage renamedLogin = await Post(reader, "/account/login", "login", ("Input.UserName", "reader2"), ("Input.Password", "新密碼")))
                Assert.AreEqual(HttpStatusCode.Redirect, renamedLogin.StatusCode);
            using (HttpResponseMessage forged = await reader.PostAsync(detailUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["_handler"] = "account-manage", ["Input.UserName"] = "reader2", ["Input.Role"] = "Administrator"
            }), token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, forged.StatusCode);
                Assert.Contains("/account/access-denied", forged.Headers.Location?.OriginalString ?? "");
            }
            using (HttpResponseMessage promote = await Post(admin, detailUrl, "account-manage", ("Input.UserName", "reader2"), ("Input.Role", "Administrator")))
                Assert.AreEqual(HttpStatusCode.Redirect, promote.StatusCode);
            (IDocument promoted, _) = await Form(admin, detailUrl, "account-manage");
            Assert.AreEqual("reader2", promoted.QuerySelector("input[name='Input.UserName']")?.GetAttribute("value"));
            Assert.IsNotNull(promoted.QuerySelector("select[name='Input.Role'] option[value='Administrator'][selected]"));
            using (HttpResponseMessage stale = await reader.GetAsync("/account/change-password", token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, stale.StatusCode);
                Assert.Contains("/account/login", stale.Headers.Location?.OriginalString ?? "");
            }
            using (HttpResponseMessage demote = await Post(admin, detailUrl, "account-manage", ("Input.UserName", "reader2"), ("Input.Role", "Read only")))
                Assert.AreEqual(HttpStatusCode.Redirect, demote.StatusCode);
            using HttpResponseMessage resetIssued = await Post(admin, detailUrl, "account-reset");
            Assert.AreEqual(HttpStatusCode.OK, resetIssued.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument resetDocument = await new HtmlParser().ParseDocumentAsync(await resetIssued.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual("reader2", resetDocument.QuerySelector("#account-editor")?.TextContent);
            string? resetCode = resetDocument.QuerySelector("[aria-labelledby='account-editor'] textarea[readonly]")?.TextContent;
            Assert.IsFalse(string.IsNullOrWhiteSpace(resetCode));
            using (HttpResponseMessage resetAgain = await Post(reader, "/account/reset-password", "reset-password", ("Input.UserName", "reader2"),
                ("Input.Code", resetCode!), ("Input.Password", "Reader-Reset-Password-789"), ("Input.ConfirmPassword", "Reader-Reset-Password-789")))
                Assert.AreEqual(HttpStatusCode.Redirect, resetAgain.StatusCode);
            using (HttpResponseMessage login = await Post(reader, "/account/login", "login", ("Input.UserName", "reader2"), ("Input.Password", "Reader-Reset-Password-789")))
                Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
            using (HttpResponseMessage anti = await reader.GetAsync("/api/v1/session/antiforgery", token))
            {
                using JsonDocument json = JsonDocument.Parse(await anti.Content.ReadAsStringAsync(token));
                reader.DefaultRequestHeaders.Add("RequestVerificationToken", json.RootElement.GetProperty("requestToken").GetString());
            }
            using (HttpResponseMessage changed = await reader.PutAsJsonAsync("/api/v1/session/password", new { currentPassword = "Reader-Reset-Password-789", newPassword = "Reader-Final-Password-123" }, token))
                Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
            using (HttpResponseMessage stale = await reader.GetAsync("/api/v1/session/antiforgery", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, stale.StatusCode);
            using (HttpResponseMessage deletion = await admin.DeleteAsync($"/api/v1/accounts/{readerId:D}", token))
                Assert.AreEqual(HttpStatusCode.NoContent, deletion.StatusCode);
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
                Assert.IsFalse(await db.Users.AnyAsync(user => user.Id == readerId, token));
        }, TestContext.CancellationToken);
}
