extern alias IdentityHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Globalization;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using IdentityHost::Vigiloom.Identity.Application;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Devices;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Diagnostics;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Web.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RemoteIdentityHttpTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task WebApi_UsesIdentityHostForCredentialAndRevocation() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDatabase, token) =>
        {
            int sessionRequests = 0;
            int cookieRequests = 0;
            int revocationRequests = 0;
            int passwordRequests = 0;
            int twoFactorCompletions = 0;
            int credentialManagementRequests = 0;
            int accountManagementRequests = 0;
            int passwordOperationRequests = 0;
            int twoFactorSettingRequests = 0;
            int auditRequests = 0;
            using WebApplicationFactory<IdentityHost::Program> identity = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:VigiloomIdentity"] = identityDatabase.ConnectionString,
                    ["Vigiloom:SetupToken"] = "test-only-bootstrap-secret-with-adequate-length"
                })));
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Services:Identity:Url"] = "http://identity",
                    ["Services:Operations:Url"] = "http://127.0.0.1:1",
                    ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                    ["Services:Resources:Url"] = "http://127.0.0.1:1",
                    ["Services:Network:Url"] = "http://127.0.0.1:1",
                    ["Services:Observability:Url"] = "http://127.0.0.1:1",
                    ["Services:Security:Url"] = "http://127.0.0.1:1"
                }));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteApiCredentialValidation))
                    .ConfigurePrimaryHttpMessageHandler(() => identity.Server.CreateHandler()));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteWorkspaceIdentity))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), _ => Interlocked.Increment(ref sessionRequests))));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteCookieValidator))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), request =>
                    {
                        Interlocked.Increment(ref cookieRequests);
                        if (request.RequestUri?.AbsolutePath == "/internal/identity/sessions/revoke") Interlocked.Increment(ref revocationRequests);
                    })));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(IdentityCookieValidator))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), _ => Interlocked.Increment(ref cookieRequests))));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemotePasswordLogin))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), request =>
                    {
                        if (request.RequestUri?.AbsolutePath == "/internal/identity/password-login") Interlocked.Increment(ref passwordRequests);
                        if (request.RequestUri?.AbsolutePath == "/internal/identity/two-factor/complete") Interlocked.Increment(ref twoFactorCompletions);
                    })));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteCredentialManagement))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), _ => Interlocked.Increment(ref credentialManagementRequests))));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteAccountManagement))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), _ => Interlocked.Increment(ref accountManagementRequests))));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteAccountPasswordOperations))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), request =>
                    {
                        if (request.Method == HttpMethod.Post) Interlocked.Increment(ref passwordOperationRequests);
                    })));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteTwoFactorSettings))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), _ => Interlocked.Increment(ref twoFactorSettingRequests))));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteIdentityAuditReader))
                    .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(identity.Server.CreateHandler(), _ => Interlocked.Increment(ref auditRequests))));
            });
            using (IServiceScope registrationScope = web.Services.CreateScope())
                Assert.IsInstanceOfType<RemoteApiCredentialValidation>(registrationScope.ServiceProvider.GetRequiredService<IApiCredentialValidation>());
            IDbContextFactory<IdentityAccessDbContext> contexts = identity.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            await using (IdentityAccessDbContext identityDb = await contexts.CreateDbContextAsync(token)) await identityDb.Database.MigrateAsync(token);
            await RoleInitializer.InitializeAsync(contexts, token);
            await using AsyncServiceScope scope = web.Services.CreateAsyncScope();
            await using AsyncServiceScope identityScope = identity.Services.CreateAsyncScope();
            UserManager<Account>? users = identityScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
            Account? user = new() { UserName = "remote-reader" };
            Assert.IsTrue((await users.CreateAsync(user, "Reader-Password-123")).Succeeded);
            Assert.IsTrue((await users.AddToRoleAsync(user, BuiltInRoles.ReadOnly)).Succeeded);
            byte[] secret = RandomNumberGenerator.GetBytes(32);
            ApiCredential credential = new("remote", SHA256.HashData(secret), true, DateTimeOffset.UtcNow.AddDays(1), user.Id);
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                db.ApiCredentials.Add(credential);
                await db.SaveChangesAsync(token);
            }
            using HttpClient client = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            using (HttpClient anonymous = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
            using (HttpResponseMessage denied = await anonymous.GetAsync("/api/v1/access", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"vlg_{credential.Id:D}.{WebEncoders.Base64UrlEncode(secret)}");
            using (HttpResponseMessage valid = await client.GetAsync("/api/v1/access", token))
                Assert.AreEqual(HttpStatusCode.OK, valid.StatusCode);
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                ApiCredential stored = await db.ApiCredentials.SingleAsync(x => x.Id == credential.Id, token);
                stored.Revoke(DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(token);
            }
            using HttpResponseMessage revoked = await client.GetAsync("/api/v1/access", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);

            using HttpClient browser = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using HttpResponseMessage loginPage = await browser.GetAsync("/account/login", token);
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await loginPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "login");
            Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            fields["Input.UserName"] = "remote-reader";
            fields["Input.Password"] = "wrong-password";
            using (HttpResponseMessage failedLogin = await browser.PostAsync("/account/login", new FormUrlEncodedContent(fields), token))
                Assert.AreEqual(HttpStatusCode.OK, failedLogin.StatusCode);
            await using (AsyncServiceScope verifyFailure = identity.Services.CreateAsyncScope())
            {
                UserManager<Account> failedUsers = verifyFailure.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? failedAccount = await failedUsers.FindByIdAsync(user.Id.ToString("D"));
                Assert.AreEqual(1, await failedUsers.GetAccessFailedCountAsync(failedAccount!));
            }
            fields["Input.Password"] = "Reader-Password-123";
            using (HttpResponseMessage login = await browser.PostAsync("/account/login", new FormUrlEncodedContent(fields), token))
                Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
            using (HttpResponseMessage authorized = await browser.GetAsync("/api/v1/workspace/identity", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, authorized.StatusCode);
                Assert.IsTrue(authorized.Headers.Contains("Set-Cookie"));
            }
            Assert.IsGreaterThan(0, cookieRequests);
            await identityScope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Entry(user).ReloadAsync(token);
            IdentityOptions options = scope.ServiceProvider.GetRequiredService<IOptions<IdentityOptions>>().Value;
            ClaimsPrincipal principal = new(new ClaimsIdentity([
                new Claim(options.ClaimsIdentity.UserIdClaimType, user.Id.ToString("D")),
                new Claim(options.ClaimsIdentity.SecurityStampClaimType, (await users.GetSecurityStampAsync(user))!),
                new Claim(SessionLifetime.ExpirationClaim, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
            ], "test"));
            CredentialManagement management = scope.ServiceProvider.GetRequiredService<CredentialManagement>();
            Assert.AreEqual(user.Id, Assert.ContainsSingle((await management.ListAsync(principal, 1, token)).Credentials).OwnerId);
            Account? administrator = new() { UserName = "remote-admin" };
            Assert.IsTrue((await users.CreateAsync(administrator, "Admin-Password-123")).Succeeded);
            Assert.IsTrue((await users.AddToRoleAsync(administrator, BuiltInRoles.Administrator)).Succeeded);
            ClaimsPrincipal? adminPrincipal = new(new ClaimsIdentity([
                new Claim(options.ClaimsIdentity.UserIdClaimType, administrator.Id.ToString("D")),
                new Claim(options.ClaimsIdentity.SecurityStampClaimType, (await users.GetSecurityStampAsync(administrator))!),
                new Claim(SessionLifetime.ExpirationClaim, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
            ], "test"));
            AccountManagement? accountManagement = scope.ServiceProvider.GetRequiredService<AccountManagement>();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await accountManagement.ListAsync(principal, 1, token));
            ResetCodeResult createdAccount = await accountManagement.CreateAsync(adminPrincipal, "managed-reader", BuiltInRoles.ReadOnly, token);
            Assert.AreEqual(AccountOperationStatus.Success, createdAccount.Result.Status);
            Assert.IsNotNull(createdAccount.AccountId);
            Guid managedId = createdAccount.AccountId.Value;
            Assert.AreEqual(AccountOperationStatus.Success, (await accountManagement.RenameAsync(adminPrincipal, managedId, "renamed-reader", token)).Status);
            Assert.AreEqual("renamed-reader", (await accountManagement.GetAsync(adminPrincipal, managedId, token))!.UserName);
            Assert.AreEqual(AccountOperationStatus.Success, (await accountManagement.SetRoleAsync(adminPrincipal, managedId, BuiltInRoles.Administrator, token)).Status);
            Assert.AreEqual(AccountOperationStatus.Success, (await accountManagement.SetRoleAsync(adminPrincipal, managedId, BuiltInRoles.ReadOnly, token)).Status);
            Assert.AreEqual(AccountOperationStatus.InvalidCredentials, (await accountManagement.ResetTwoFactorAsync(adminPrincipal, managedId, "wrong-password", token)).Status);
            Assert.AreEqual(AccountOperationStatus.Success, (await accountManagement.ResetTwoFactorAsync(adminPrincipal, managedId, "Admin-Password-123", token)).Status);
            AccountPasswordOperations passwordOperations = scope.ServiceProvider.GetRequiredService<AccountPasswordOperations>();
            Assert.AreEqual(InitialAdministratorStatus.InvalidSetupToken, (await passwordOperations.CreateAsync("bad", "another-admin", "Admin-Password-123", token)).Status);
            Assert.AreEqual(InitialAdministratorStatus.AlreadyInitialized, (await passwordOperations.CreateAsync("test-only-bootstrap-secret-with-adequate-length", "another-admin", "Admin-Password-123", token)).Status);
            ResetCodeResult? reset = await accountManagement.IssuePasswordResetAsync(adminPrincipal, managedId, token);
            Assert.AreEqual(AccountOperationStatus.Success, reset.Result.Status);
            Assert.IsFalse(await passwordOperations.RedeemAsync("renamed-reader", "bad", "Initial-Password-123", token));
            Assert.IsTrue(await passwordOperations.RedeemAsync("renamed-reader", reset.Code!, "Initial-Password-123", token));
            Account? managedUser = await users.FindByIdAsync(managedId.ToString("D"));
            ClaimsPrincipal managedPrincipal = new(new ClaimsIdentity([
                new Claim(options.ClaimsIdentity.UserIdClaimType, managedId.ToString("D")),
                new Claim(options.ClaimsIdentity.SecurityStampClaimType, (await users.GetSecurityStampAsync(managedUser!))!)
            ], "test"));
            Assert.AreEqual(AccountOperationStatus.Success, (await passwordOperations.ChangeAsync(managedPrincipal, "Initial-Password-123", "Changed-Password-456", token)).Status);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await passwordOperations.ChangeAsync(managedPrincipal, "Changed-Password-456", "Another-Password-789", token));
            Assert.AreEqual(6, passwordOperationRequests);
            Assert.AreEqual(AccountOperationStatus.Success, (await accountManagement.DeleteAsync(adminPrincipal, managedId, token)).Status);
            Assert.IsNull(await accountManagement.GetAsync(adminPrincipal, managedId, token));
            ApiCredentialIssueResult? issued = await management.IssueAsync(adminPrincipal, "remote-managed", false, 30, "Admin-Password-123", token);
            Assert.AreEqual(ApiCredentialStatus.Success, issued.Status);
            Assert.IsFalse(string.IsNullOrEmpty(issued.Secret));
            Guid issuedId = Guid.Parse(issued.Secret!.Substring(4, 36));
            ApiCredentialPage listed = await management.ListAsync(adminPrincipal, 1, token);
            Assert.Contains(item => item.Id == issuedId, listed.Credentials);
            using HttpClient apiReader = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            apiReader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.Secret);
            using (HttpResponseMessage apiReaderAccess = await apiReader.GetAsync("/api/v1/access", token))
                Assert.AreEqual(HttpStatusCode.OK, apiReaderAccess.StatusCode);
            Assert.AreEqual(ApiCredentialStatus.Success, await management.RevokeAsync(adminPrincipal, issuedId, "Admin-Password-123", token));
            using (HttpResponseMessage apiReaderRevoked = await apiReader.GetAsync("/api/v1/access", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, apiReaderRevoked.StatusCode);
            Assert.AreEqual(4, credentialManagementRequests);
            ApiCredentialPage restricted = await management.ListAsync(principal, 1, token, selectedId: issuedId, allOwners: true);
            Assert.IsNull(restricted.Selected);
            Assert.IsTrue(restricted.Credentials.All(x => x.OwnerId == user.Id));
            const string readerPassword = "Reader-Password-123";
            Assert.AreEqual(ApiCredentialStatus.NotFound, await management.RevokeAsync(principal, issuedId, readerPassword, token));
            Assert.AreEqual(ApiCredentialStatus.InvalidInput,
                (await management.IssueAsync(principal, "forged admin", true, 30, readerPassword, token, TokenUse.Both)).Status);
            Assert.AreEqual(ApiCredentialStatus.InvalidInput,
                (await management.IssueAsync(principal, "missing use", false, 30, readerPassword, token, TokenUse.None)).Status);
            ApiCredentialIssueResult personal = await management.IssueAsync(principal, "reader PAT", false, 30, readerPassword, token, TokenUse.Both);
            Assert.AreEqual(ApiCredentialStatus.Success, personal.Status);
            Guid personalId = Guid.ParseExact(personal.Secret!.Substring(4, 36), "D");
            Assert.IsNull((await management.ListAsync(adminPrincipal, 1, token, selectedId: personalId)).Selected);
            ApiCredentialPage shared = await management.ListAsync(adminPrincipal, 1, token, selectedId: personalId, allOwners: true);
            Assert.AreEqual(user.UserName, shared.Selected?.OwnerName);
            await using (IdentityAccessDbContext stored = await contexts.CreateDbContextAsync(token))
            {
                Guid mcpId = (await stored.ApiCredentials.SingleAsync(x => x.Id == personalId, token)).McpActorId!.Value;
                IdentityAuditReader names = scope.ServiceProvider.GetRequiredService<IdentityAuditReader>();
                Dictionary<Guid, string> actors = await names.NamesAsync(adminPrincipal, [personalId, mcpId], token);
                Assert.AreEqual("remote-reader · reader PAT · API", actors[personalId]);
                Assert.AreEqual("remote-reader · reader PAT · MCP", actors[mcpId]);
            }
            Assert.AreEqual(ApiCredentialStatus.Success, await management.RevokeAsync(adminPrincipal, personalId, "Admin-Password-123", token));
            using HttpClient adminBrowser = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using HttpResponseMessage adminLoginPage = await adminBrowser.GetAsync("/account/login", token);
            AngleSharp.Html.Dom.IHtmlDocument adminLoginDocument = await new HtmlParser().ParseDocumentAsync(await adminLoginPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement adminLoginForm = adminLoginDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "login");
            Dictionary<string, string>? adminLoginFields = adminLoginForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            adminLoginFields["Input.UserName"] = "remote-admin";
            adminLoginFields["Input.Password"] = "Admin-Password-123";
            using (HttpResponseMessage adminLogin = await adminBrowser.PostAsync("/account/login", new FormUrlEncodedContent(adminLoginFields), token))
                Assert.AreEqual(HttpStatusCode.Redirect, adminLogin.StatusCode);
            using HttpResponseMessage accountsPage = await adminBrowser.GetAsync("/account/manage?create=true", token);
            Assert.AreEqual(HttpStatusCode.OK, accountsPage.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument accountsDocument = await new HtmlParser().ParseDocumentAsync(await accountsPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement createForm = accountsDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "account-manage");
            Dictionary<string, string>? createFields = createForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            createFields["Input.UserName"] = "remote-ui-reader";
            createFields["Input.Role"] = BuiltInRoles.ReadOnly;
            int beforeCreate = accountManagementRequests;
            using (HttpResponseMessage createResponse = await adminBrowser.PostAsync("/account/manage?create=true", new FormUrlEncodedContent(createFields), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, createResponse.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument createdDocument = await new HtmlParser().ParseDocumentAsync(await createResponse.Content.ReadAsStringAsync(token), token);
                Assert.IsNotNull(createdDocument.QuerySelector("[aria-labelledby='account-editor'] textarea[readonly]"));
            }
            Assert.IsGreaterThan(beforeCreate, accountManagementRequests);
            IdentityAuditReader auditReader = scope.ServiceProvider.GetRequiredService<IdentityAuditReader>();
            OperationAuditQuery auditQuery = new(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMinutes(1), 1);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await auditReader.QueryAsync(principal, AuditFeedSource.Accounts, auditQuery, token));
            AuditFeedPage auditPage = await auditReader.QueryAsync(adminPrincipal, AuditFeedSource.Accounts, auditQuery, token);
            Assert.Contains(item => item.Action == AuditFeedAction.AccountCreated, auditPage.Items);
            Dictionary<Guid, string> actorNames = await auditReader.NamesAsync(adminPrincipal, [administrator.Id], token);
            Assert.AreEqual("remote-admin", actorNames[administrator.Id]);
            string from = Uri.EscapeDataString(auditQuery.From.ToString("O", CultureInfo.InvariantCulture));
            string to = Uri.EscapeDataString(auditQuery.To.ToString("O", CultureInfo.InvariantCulture));
            using (HttpResponseMessage auditResponse = await adminBrowser.GetAsync($"/api/v1/operations/audit-feed/accounts?from={from}&to={to}", token))
                Assert.AreEqual(HttpStatusCode.OK, auditResponse.StatusCode);
            Assert.IsGreaterThan(3, auditRequests);
            int beforeAuditPage = auditRequests;
            string fromDate = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string toDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            using (HttpResponseMessage auditUi = await adminBrowser.GetAsync($"/settings/audit?source=accounts&start={fromDate}&end={toDate}", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, auditUi.StatusCode);
                Assert.Contains("remote-admin", await auditUi.Content.ReadAsStringAsync(token));
            }
            Assert.IsGreaterThan(beforeAuditPage, auditRequests);
            using HttpResponseMessage managementPage = await adminBrowser.GetAsync("/account/api-credentials?issue=true", token);
            Assert.AreEqual(HttpStatusCode.OK, managementPage.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument managementDocument = await new HtmlParser().ParseDocumentAsync(await managementPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement issueForm = managementDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "api-credential");
            Dictionary<string, string>? issueFields = issueForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            issueFields["Input.Name"] = "remote-from-ui";
            issueFields["Input.Days"] = "30";
            issueFields["Input.Api"] = "true";
            issueFields["Input.Password"] = "Admin-Password-123";
            using (HttpResponseMessage issueResponse = await adminBrowser.PostAsync("/account/api-credentials?issue=true", new FormUrlEncodedContent(issueFields), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, issueResponse.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument issueDocument = await new HtmlParser().ParseDocumentAsync(await issueResponse.Content.ReadAsStringAsync(token), token);
                Assert.IsNotNull(issueDocument.QuerySelector("[aria-labelledby='credential-title'] textarea[readonly]"));
            }
            Assert.IsGreaterThan(4, credentialManagementRequests);
            using HttpResponseMessage settingsPage = await adminBrowser.GetAsync("/account/two-factor-settings", token);
            Assert.AreEqual(HttpStatusCode.OK, settingsPage.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument settingsDocument = await new HtmlParser().ParseDocumentAsync(await settingsPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement beginForm = settingsDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "begin-two-factor");
            Dictionary<string, string>? beginFields = beginForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            beginFields["BeginInput.Password"] = "Admin-Password-123";
            using HttpResponseMessage beginResponse = await adminBrowser.PostAsync("/account/two-factor-settings", new FormUrlEncodedContent(beginFields), token);
            Assert.AreEqual(HttpStatusCode.OK, beginResponse.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument beginDocument = await new HtmlParser().ParseDocumentAsync(await beginResponse.Content.ReadAsStringAsync(token), token);
            string? settingsKey = beginDocument.QuerySelector(".account-qr code")?.TextContent;
            Assert.IsFalse(string.IsNullOrEmpty(settingsKey));
            AngleSharp.Dom.IElement enableForm = beginDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "enable-two-factor");
            Dictionary<string, string>? enableFields = enableForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            enableFields["ConfirmInput.Code"] = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(settingsKey!)).ComputeTotp();
            using HttpResponseMessage enableResponse = await adminBrowser.PostAsync("/account/two-factor-settings", new FormUrlEncodedContent(enableFields), token);
            Assert.AreEqual(HttpStatusCode.OK, enableResponse.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument enabledDocument = await new HtmlParser().ParseDocumentAsync(await enableResponse.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(enabledDocument.QuerySelector("textarea[aria-label='雙重驗證復原碼']"));
            AngleSharp.Dom.IElement disableForm = enabledDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "disable-two-factor");
            Dictionary<string, string>? disableFields = disableForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            disableFields["DisableInput.Password"] = "Admin-Password-123";
            disableFields["DisableInput.Code"] = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(settingsKey!)).ComputeTotp();
            using HttpResponseMessage disableResponse = await adminBrowser.PostAsync("/account/two-factor-settings", new FormUrlEncodedContent(disableFields), token);
            Assert.AreEqual(HttpStatusCode.OK, disableResponse.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument disabledDocument = await new HtmlParser().ParseDocumentAsync(await disableResponse.Content.ReadAsStringAsync(token), token);
            Assert.IsNull(disabledDocument.QuerySelector("input[value='disable-two-factor']"));
            Assert.IsNotNull(disabledDocument.QuerySelector("input[value='begin-two-factor']"));
            Assert.IsGreaterThan(3, twoFactorSettingRequests);
            string applicationCookie = disableResponse.Headers.GetValues("Set-Cookie")
                .Single(value => value.StartsWith(".AspNetCore.Identity.Application=", StringComparison.Ordinal)).Split(';')[0];
            using WebApplicationFactory<Program> secondWeb = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Services:Identity:Url"] = "http://identity",
                    ["Services:Operations:Url"] = "http://127.0.0.1:1",
                    ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                    ["Services:Resources:Url"] = "http://127.0.0.1:1",
                    ["Services:Network:Url"] = "http://127.0.0.1:1",
                    ["Services:Observability:Url"] = "http://127.0.0.1:1",
                    ["Services:Security:Url"] = "http://127.0.0.1:1"
                }));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(IdentityCookieValidator))
                    .ConfigurePrimaryHttpMessageHandler(() => identity.Server.CreateHandler()));
                builder.ConfigureTestServices(services => services.AddHttpClient(nameof(RemoteWorkspaceIdentity))
                    .ConfigurePrimaryHttpMessageHandler(() => identity.Server.CreateHandler()));
            });
            using HttpClient secondBrowser = secondWeb.CreateClient(new WebApplicationFactoryClientOptions
                { BaseAddress = new Uri("https://localhost"), HandleCookies = false, AllowAutoRedirect = false });
            secondBrowser.DefaultRequestHeaders.Add("Cookie", applicationCookie);
            using (HttpResponseMessage secondInstance = await secondBrowser.GetAsync("/api/v1/workspace/identity", token))
                Assert.AreEqual(HttpStatusCode.OK, secondInstance.StatusCode);
            await identityScope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Entry(administrator).ReloadAsync(token);
            Assert.IsTrue((await users.UpdateSecurityStampAsync(administrator)).Succeeded);
            using (HttpResponseMessage revokedOnSecondInstance = await secondBrowser.GetAsync("/api/v1/workspace/identity", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, revokedOnSecondInstance.StatusCode);
            WorkspaceIdentityService workspace = scope.ServiceProvider.GetRequiredService<WorkspaceIdentityService>();
            IdentityRevalidatingAuthenticationStateProvider revalidation = (IdentityRevalidatingAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
            Contracts.Workspace.WorkspaceIdentity? validSession = await workspace.GetAsync(principal, token);
            Assert.AreEqual("remote-reader", validSession!.UserName);
            Assert.Contains(BuiltInRoles.ReadOnly, validSession.Roles);
            Assert.IsTrue(await revalidation.RevalidateAsync(principal, token));
            Assert.IsTrue((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(5))).Succeeded);
            Assert.IsNull(await workspace.GetAsync(principal, token));
            Assert.IsTrue(await revalidation.RevalidateAsync(principal, token));
            Assert.IsTrue((await users.SetLockoutEndDateAsync(user, null)).Succeeded);
            using HttpResponseMessage logoutPage = await browser.GetAsync("/account/logout", token);
            Assert.AreEqual(HttpStatusCode.OK, logoutPage.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument logoutDocument = await new HtmlParser().ParseDocumentAsync(await logoutPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement logoutForm = logoutDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "logout");
            Dictionary<string, string> logoutFields = logoutForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            using (HttpResponseMessage logout = await browser.PostAsync("/account/logout", new FormUrlEncodedContent(logoutFields), token))
                Assert.AreEqual(HttpStatusCode.Redirect, logout.StatusCode);
            Assert.AreEqual(1, revocationRequests);
            await identityScope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Entry(user).ReloadAsync(token);
            using (HttpResponseMessage expiredCookie = await browser.GetAsync("/api/v1/workspace/identity", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, expiredCookie.StatusCode);
            Assert.IsNull(await workspace.GetAsync(principal, token));
            Assert.IsFalse(await revalidation.RevalidateAsync(principal, token));
            Assert.IsGreaterThanOrEqualTo(7, sessionRequests);

            Assert.IsTrue((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
            string? authenticatorKey = await users.GetAuthenticatorKeyAsync(user);
            Assert.IsFalse(string.IsNullOrEmpty(authenticatorKey));
            await using (AsyncServiceScope keyScope = identity.Services.CreateAsyncScope())
            {
                UserManager<Account> identityUsers = keyScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? identityUser = await identityUsers.FindByIdAsync(user.Id.ToString("D"));
                Assert.AreEqual(authenticatorKey, await identityUsers.GetAuthenticatorKeyAsync(identityUser!));
            }
            Assert.IsTrue((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
            using HttpClient twoFactorBrowser = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using HttpResponseMessage twoFactorLoginPage = await twoFactorBrowser.GetAsync("/account/login", token);
            AngleSharp.Html.Dom.IHtmlDocument loginDocument = await new HtmlParser().ParseDocumentAsync(await twoFactorLoginPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement loginForm = loginDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "login");
            Dictionary<string, string>? loginFields = loginForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            loginFields["Input.UserName"] = "remote-reader";
            loginFields["Input.Password"] = "Reader-Password-123";
            using HttpResponseMessage twoFactorLogin = await twoFactorBrowser.PostAsync("/account/login", new FormUrlEncodedContent(loginFields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, twoFactorLogin.StatusCode);
            Assert.AreEqual(4, passwordRequests);
            string challengePath = twoFactorLogin.Headers.Location!.PathAndQuery;
            Assert.Contains("/account/two-factor", challengePath);
            int callsBeforeChallenge = cookieRequests;
            using HttpResponseMessage challenge = await twoFactorBrowser.GetAsync(challengePath, token);
            {
                Assert.AreEqual(HttpStatusCode.OK, challenge.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument challengeDocument = await new HtmlParser().ParseDocumentAsync(await challenge.Content.ReadAsStringAsync(token), token);
                AngleSharp.Dom.IElement challengeForm = challengeDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "totp-login");
                Dictionary<string, string>? challengeFields = challengeForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
                challengeFields["TotpInput.Code"] = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(authenticatorKey!)).ComputeTotp();
                using HttpResponseMessage completed = await twoFactorBrowser.PostAsync(challengePath, new FormUrlEncodedContent(challengeFields), token);
                Assert.AreEqual(HttpStatusCode.Redirect, completed.StatusCode);
            }
            Assert.AreEqual(1, twoFactorCompletions);
            using (HttpResponseMessage authenticated = await twoFactorBrowser.GetAsync("/api/v1/workspace/identity", token))
                Assert.AreEqual(HttpStatusCode.OK, authenticated.StatusCode);
            Assert.IsGreaterThan(callsBeforeChallenge, cookieRequests);
            using HttpClient pendingBrowser = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using HttpResponseMessage pendingPage = await pendingBrowser.GetAsync("/account/login", token);
            AngleSharp.Html.Dom.IHtmlDocument pendingDocument = await new HtmlParser().ParseDocumentAsync(await pendingPage.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement pendingForm = pendingDocument.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "login");
            Dictionary<string, string>? pendingFields = pendingForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            pendingFields["Input.UserName"] = "remote-reader";
            pendingFields["Input.Password"] = "Reader-Password-123";
            using HttpResponseMessage pendingLogin = await pendingBrowser.PostAsync("/account/login", new FormUrlEncodedContent(pendingFields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, pendingLogin.StatusCode);
            await identityScope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Entry(user).ReloadAsync(token);
            Assert.IsTrue((await users.UpdateSecurityStampAsync(user)).Succeeded);
            using HttpResponseMessage invalidChallenge = await pendingBrowser.GetAsync(challengePath, token);
            Assert.AreEqual(HttpStatusCode.Redirect, invalidChallenge.StatusCode);

            string[] recoveryCodes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.ToArray();
            string recoveryStamp = await users.GetSecurityStampAsync(user);
            using HttpClient identityClient = identity.CreateClient();
            CompleteTwoFactorRequest recoveryRequest = new(user.Id, recoveryStamp, recoveryCodes[0], true);
            using (HttpResponseMessage invalidRecovery = await identityClient.PostAsJsonAsync("/internal/identity/two-factor/complete", recoveryRequest with { Code = "invalid" }, token))
                Assert.AreEqual(HttpStatusCode.Conflict, invalidRecovery.StatusCode);
            using (HttpResponseMessage validRecovery = await identityClient.PostAsJsonAsync("/internal/identity/two-factor/complete", recoveryRequest, token))
                Assert.AreEqual(HttpStatusCode.OK, validRecovery.StatusCode);
            using (HttpResponseMessage replayedRecovery = await identityClient.PostAsJsonAsync("/internal/identity/two-factor/complete", recoveryRequest, token))
                Assert.AreEqual(HttpStatusCode.Conflict, replayedRecovery.StatusCode);
            await using (AsyncServiceScope verifyRecovery = identity.Services.CreateAsyncScope())
            {
                UserManager<Account> identityUsers = verifyRecovery.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? identityUser = await identityUsers.FindByIdAsync(user.Id.ToString("D"));
                Assert.AreEqual(1, await identityUsers.GetAccessFailedCountAsync(identityUser!));
            }

            Account locked = new() { UserName = "remote-locked" };
            Assert.IsTrue((await users.CreateAsync(locked, "Reader-Password-123")).Succeeded);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                using HttpResponseMessage failed = await identityClient.PostAsJsonAsync("/internal/identity/password-login", new PasswordLoginRequest("remote-locked", "wrong-password"), token);
                Assert.AreEqual(HttpStatusCode.Unauthorized, failed.StatusCode);
            }
            using HttpResponseMessage lockedLogin = await identityClient.PostAsJsonAsync("/internal/identity/password-login", new PasswordLoginRequest("remote-locked", "Reader-Password-123"), token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, lockedLogin.StatusCode);
        }, TestContext.CancellationToken);

    private sealed class CountingHandler(HttpMessageHandler inner, Action<HttpRequestMessage> count) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            count(request);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
