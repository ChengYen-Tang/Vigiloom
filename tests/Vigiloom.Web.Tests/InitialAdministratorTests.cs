extern alias IdentityHost;

using System.Net;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using IdentityHost::Vigiloom.Identity.Persistence;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Application.Retention;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InitialAdministratorTests
{
    private const string Token = "test-only-bootstrap-secret-with-adequate-length";
    public TestContext TestContext { get; set; } = null!;

    [AssemblyCleanup]
    public static async Task VerifyRunCleanup()
    {
        await Fixtures.IdentityCases.DisposeAsync();
        SqlTestDatabase.CompleteRun();
    }

    [TestMethod]
    public Task SetupAndLogin_RequireAntiforgeryAndRejectExternalRedirects() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using Fixtures.IdentityTestService identity = await Fixtures.IdentityTestService.StartAsync(database.ConnectionString, token, seedAccounts: false);
            using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Services:Identity:Url"] = identity.Address,
                    ["Hangfire:Enabled"] = "false",
                    ["Vigiloom:SetupToken"] = Token
                }));
            });
            using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost")
            });
            using HttpResponseMessage missingAntiforgery = await client.PostAsync("/account/setup", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["_handler"] = "setup", ["Input.SetupToken"] = Token, ["Input.UserName"] = "admin",
                ["Input.Password"] = "Strong-Password-123", ["Input.ConfirmPassword"] = "Strong-Password-123"
            }), token);
            Assert.AreEqual(HttpStatusCode.BadRequest, missingAntiforgery.StatusCode);

            async Task<Dictionary<string, string>> HiddenFields(string url)
            {
                using HttpResponseMessage response = await client.GetAsync(url, token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                return document.QuerySelectorAll("form input[type=hidden][name]")
                    .ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            }
            HtmlParser parser = new();
            AngleSharp.Html.Dom.IHtmlDocument before = await parser.ParseDocumentAsync(await client.GetStringAsync("/account/login", token), token);
            Assert.IsNotNull(before.QuerySelector("a[href='/account/setup']"));
            Dictionary<string, string>? setup = await HiddenFields("/account/setup");
            setup["Input.SetupToken"] = Token;
            setup["Input.UserName"] = "admin";
            setup["Input.Password"] = "short";
            setup["Input.ConfirmPassword"] = "short";
            using HttpResponseMessage setupResponse = await client.PostAsync("/account/setup", new FormUrlEncodedContent(setup), token);
            Assert.AreEqual(HttpStatusCode.Redirect, setupResponse.StatusCode, await setupResponse.Content.ReadAsStringAsync(token));
            Assert.AreEqual("/account/login?setup=complete&ReturnUrl=%2F", setupResponse.Headers.Location?.PathAndQuery);

            AngleSharp.Html.Dom.IHtmlDocument after = await parser.ParseDocumentAsync(await client.GetStringAsync("/account/login", token), token);
            Assert.IsNull(after.QuerySelector("a[href='/account/setup']"));
            Assert.IsNotNull(after.QuerySelector("a[href='/account/reset-password']"));
            using HttpResponseMessage closedSetup = await client.GetAsync("/account/setup", token);
            Assert.AreEqual("/account/login", closedSetup.Headers.Location?.PathAndQuery);

            const string loginUrl = "/account/login?ReturnUrl=https%3A%2F%2Fevil.example";
            async Task<string> BadLogin(string name, string password)
            {
                Dictionary<string, string>? form = await HiddenFields(loginUrl);
                form["Input.UserName"] = name;
                form["Input.Password"] = password;
                using HttpResponseMessage response = await client.PostAsync(loginUrl, new FormUrlEncodedContent(form), token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                AngleSharp.Html.Dom.IHtmlDocument? document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                return document.Body!.TextContent;
            }
            const string genericError = "帳號或密碼錯誤，或帳號暫時無法登入。";
            Assert.Contains(genericError, await BadLogin("missing-user", "Wrong-password-123"));
            for (int attempt = 0; attempt < 5; attempt++)
                Assert.Contains(genericError, await BadLogin("admin", "Wrong-password-123"));
            Assert.Contains(genericError, await BadLogin("admin", "short"));
            await using (AsyncServiceScope scope = identity.Services.CreateAsyncScope())
            {
                UserManager<Account> userManager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? account = await userManager.FindByNameAsync("admin");
                Assert.IsNotNull(account);
                Assert.IsTrue(await userManager.IsLockedOutAsync(account));
                Assert.IsTrue((await userManager.SetLockoutEndDateAsync(account, null)).Succeeded);
            }
            Dictionary<string, string>? login = await HiddenFields(loginUrl);
            login["Input.UserName"] = "admin";
            login["Input.Password"] = "short";
            using HttpResponseMessage loginResponse = await client.PostAsync(loginUrl, new FormUrlEncodedContent(login), token);
            Assert.AreEqual(HttpStatusCode.Redirect, loginResponse.StatusCode, await loginResponse.Content.ReadAsStringAsync(token));
            Assert.AreEqual("/", loginResponse.Headers.Location?.PathAndQuery);
            Assert.IsTrue(loginResponse.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies));
            Assert.Contains(cookie => cookie.Contains(".AspNetCore.Identity.Application", StringComparison.Ordinal) &&
                cookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase), cookies);
            string sessionCookie = cookies.Single(cookie => cookie.StartsWith(".AspNetCore.Identity.Application=", StringComparison.Ordinal)).Split(';')[0];
            using HttpClient staleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri("https://localhost")
            });
            staleClient.DefaultRequestHeaders.Add("Cookie", sessionCookie);
            using HttpResponseMessage completedSetup = await staleClient.GetAsync("/account/setup", token);
            Assert.AreEqual("/", completedSetup.Headers.Location?.PathAndQuery);
            using HttpResponseMessage scopedSetup = await staleClient.GetAsync("/account/setup?ReturnUrl=%2Fgroups", token);
            Assert.AreEqual("/groups", scopedSetup.Headers.Location?.PathAndQuery);
            using HttpResponseMessage noTokenLogout = await client.PostAsync("/account/logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["_handler"] = "logout" }), token);
            Assert.AreEqual(HttpStatusCode.BadRequest, noTokenLogout.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument devices = await parser.ParseDocumentAsync(await client.GetStringAsync("/devices", token), token);
            AngleSharp.Dom.IElement? logoutForm = devices.QuerySelector("header form[action^='/account/logout']");
            Assert.IsNotNull(logoutForm);
            string? logoutTarget = logoutForm.GetAttribute("action");
            Assert.AreEqual("/account/logout?ReturnUrl=%2Fdevices", logoutTarget);
            Dictionary<string, string> logout = logoutForm.QuerySelectorAll("input[type=hidden][name]")
                .ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
            using HttpResponseMessage logoutResponse = await client.PostAsync(logoutTarget, new FormUrlEncodedContent(logout), token);
            Assert.AreEqual(HttpStatusCode.Redirect, logoutResponse.StatusCode);
            Assert.AreEqual("/devices", logoutResponse.Headers.Location?.PathAndQuery);
            using HttpResponseMessage unauthorized = await client.GetAsync("/account/logout", token);
            Assert.AreEqual(HttpStatusCode.Redirect, unauthorized.StatusCode);
            Assert.Contains("/account/login", unauthorized.Headers.Location?.OriginalString ?? "");
            using HttpResponseMessage staleSession = await staleClient.GetAsync("/account/logout", token);
            Assert.AreEqual(HttpStatusCode.Redirect, staleSession.StatusCode);
            Assert.Contains("/account/login", staleSession.Headers.Location?.OriginalString ?? "");
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task InitialSetup_RejectsInvalidInputsAndCreatesOnlyOneAdministratorConcurrently() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using Fixtures.IdentityTestService identity = await Fixtures.IdentityTestService.StartAsync(database.ConnectionString, token, seedAccounts: false);
            IDbContextFactory<IdentityAccessDbContext> contexts = identity.Contexts;
            async Task<InitialAdministratorResult> Attempt(string? secret, string name, string password)
            {
                await using AsyncServiceScope scope = identity.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<InitialAdministrator>().CreateAsync(secret, name, password, token);
            }
            InitialAdministratorResult invalidSecret = await Attempt("incorrect", "alice", "Strong-Password-123");
            Assert.AreEqual(InitialAdministratorStatus.InvalidSetupToken, invalidSecret.Status);
            InitialAdministratorResult invalidPassword = await Attempt(Token, "alice", "");
            Assert.AreEqual(InitialAdministratorStatus.ValidationFailed, invalidPassword.Status);
            Assert.IsNotNull(invalidPassword.ErrorCodes);
            Assert.Contains("PasswordTooShort", invalidPassword.ErrorCodes);
            InitialAdministratorResult[] attempts = await Task.WhenAll(Attempt(Token, "alice", "Strong-Password-123"),
                Attempt(Token, "bob", "Strong-Password-456"));
            Assert.HasCount(1, attempts.Where(result => result.Status == InitialAdministratorStatus.Created));
            Assert.HasCount(1, attempts.Where(result => result.Status == InitialAdministratorStatus.AlreadyInitialized));
            await using IdentityAccessDbContext check = await contexts.CreateDbContextAsync(token);
            Assert.AreEqual(1, await check.Users.CountAsync(token));
            Assert.AreEqual(1, await check.UserRoles.CountAsync(token));
            Role administrator = await check.Roles.SingleAsync(role => role.NormalizedName == "ADMINISTRATOR", token);
            Assert.AreEqual(administrator.Id, (await check.UserRoles.SingleAsync(token)).RoleId);
            await using AsyncServiceScope updateScope = identity.Services.CreateAsyncScope();
            UserManager<Account> userManager = updateScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
            RoleManager<Role> roleManager = updateScope.ServiceProvider.GetRequiredService<RoleManager<Role>>();
            Account? user = await userManager.FindByIdAsync((await check.Users.SingleAsync(token)).Id.ToString());
            Assert.IsNotNull(user);
            Assert.IsTrue((await userManager.UpdateSecurityStampAsync(user)).Succeeded);
            Role? role = await roleManager.FindByNameAsync("Administrator");
            Assert.IsNotNull(role);
            Assert.IsTrue((await roleManager.UpdateAsync(role)).Succeeded);
            await check.Database.ExecuteSqlRawAsync("UPDATE [identity].[AccountAuditEvents] SET [OccurredAt] = DATEADD(day, -400, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [Action] = 'InitialAdministratorCreated'", token);
            await using (IDbContextTransaction retention = await check.Database.BeginTransactionAsync(token))
            {
                IdentityAuditRetention identityRetention = updateScope.ServiceProvider.GetRequiredService<IdentityAuditRetention>();
                await identityRetention.DeleteBatchAsync(check.Database.GetDbConnection(), retention.GetDbTransaction(), DateTimeOffset.UtcNow.AddDays(-365), 500, token);
                await retention.CommitAsync(token);
            }
            // Even out-of-band account deletion must not reopen first-time setup.
            await check.Database.ExecuteSqlRawAsync("DELETE FROM [identity].[AspNetUserRoles]; DELETE FROM [identity].[AspNetUsers];", token);
            Assert.AreEqual(InitialAdministratorStatus.AlreadyInitialized,
                (await Attempt(Token, "replacement", "Strong-Password-789")).Status);
        }, TestContext.CancellationToken);
}
