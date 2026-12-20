extern alias IdentityHost;

using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.JSInterop;
using Vigiloom.Web.Authentication;
using Vigiloom.Infrastructure.Authentication;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Net.Http.Headers;
using IdentityHost::Vigiloom.Identity.Domain;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class BrowserSessionTests(TestContext context)
{
    [TestMethod]
    public Task RememberedTicketSlidesForThirtyDaysAndRespectsRevocation() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            FakeTimeProvider clock = new(DateTimeOffset.UtcNow);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureServices(services => services.PostConfigure<CookieAuthenticationOptions>(
                    IdentityConstants.ApplicationScheme, options => options.TimeProvider = clock));
            });
            CookieAuthenticationOptions options = web.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            AuthenticationTicket ReadTicket(HttpResponseMessage response, bool remember)
            {
                SetCookieHeaderValue header = response.Headers.GetValues("Set-Cookie").Select(value => SetCookieHeaderValue.Parse(value))
                    .Single(x => x.Name.Value == options.Cookie.Name);
                AuthenticationTicket? ticket = options.TicketDataFormat.Unprotect(header.Value.Value);
                Assert.IsNotNull(ticket);
                Assert.AreEqual(remember, ticket.Properties.IsPersistent);
                Assert.AreEqual(remember ? TimeSpan.FromDays(30) : TimeSpan.FromHours(8),
                    ticket.Properties.ExpiresUtc - ticket.Properties.IssuedUtc);
                Assert.AreEqual(remember ? ticket.Properties.ExpiresUtc : null, header.Expires);
                return ticket;
            }

            async Task<AuthenticationTicket> LoginAsync(HttpClient browser, bool remember)
            {
                string html = await browser.GetStringAsync("/account/login", token);
                AngleSharp.Html.Dom.IHtmlDocument page = await new HtmlParser().ParseDocumentAsync(html, token);
                Dictionary<string, string> fields = page.QuerySelectorAll("form input[type=hidden][name]")
                    .ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
                fields["Input.UserName"] = "reader";
                fields["Input.Password"] = "Strong-Password-123";
                if (remember) fields["Input.RememberMe"] = "true";
                using HttpResponseMessage login = await browser.PostAsync("/account/login", new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
                return ReadTicket(login, remember);
            }

            using HttpClient temporary = PingTestSite.Client(web);
            await LoginAsync(temporary, false);
            using HttpClient remembered = PingTestSite.Client(web);
            AuthenticationTicket original = await LoginAsync(remembered, true);
            using HttpClient legacy = web.CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
            original.Properties.Items.Remove("Vigiloom.BrowserSession");
            original.Properties.ExpiresUtc = original.Properties.IssuedUtc!.Value.AddHours(8);
            legacy.DefaultRequestHeaders.Add("Cookie", options.Cookie.Name + "=" + options.TicketDataFormat.Protect(original));
            const string path = "/api/v1/workspace/session";
            using HttpResponseMessage upgraded = await legacy.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.OK, upgraded.StatusCode);
            Assert.IsTrue(ReadTicket(upgraded, true).Properties.Items.ContainsKey("Vigiloom.BrowserSession"));
            clock.Advance(TimeSpan.FromDays(16));
            using HttpResponseMessage expired = await temporary.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, expired.StatusCode);
            using HttpResponseMessage renewal = await remembered.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.OK, renewal.StatusCode);
            AuthenticationTicket renewed = ReadTicket(renewal, true);
            Assert.AreEqual(original.Properties.IssuedUtc.Value.AddDays(46), renewed.Properties.ExpiresUtc);
            clock.Advance(TimeSpan.FromDays(15));
            using HttpResponseMessage continued = await remembered.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.OK, continued.StatusCode);
            await using AsyncServiceScope circuit = web.Services.CreateAsyncScope();
            ServerAuthenticationStateProvider provider = (ServerAuthenticationStateProvider)circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
            IDataProtectionProvider protection = circuit.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
            ClaimsPrincipal snapshot = renewed.Principal;
            ClaimsIdentity current = (ClaimsIdentity)snapshot.Identity!;
            Assert.IsTrue(current.HasClaim(x => x.Type == "Vigiloom.BrowserSession"));
            Assert.IsNull(BrowserSession.Renew(snapshot, await upgraded.Content.ReadAsStringAsync(token), protection));
            provider.SetAuthenticationState(Task.FromResult(new AuthenticationState(snapshot)));
            ServerWorkspaceIdentityClient client = new(provider, circuit.ServiceProvider.GetRequiredService<WorkspaceIdentityService>(),
                new SessionProof(await continued.Content.ReadAsStringAsync(token)), protection,
                circuit.ServiceProvider.GetRequiredService<IHostApplicationLifetime>());
            Assert.IsNotNull(await client.GetAsync(token));
            // Emulate the periodic revalidator clearing a dormant circuit after another tab renewed.
            current.RemoveClaim(current.FindFirst("Vigiloom.RenewAfterUnixMs"));
            current.AddClaim(new Claim("Vigiloom.RenewAfterUnixMs", "0"));
            current.RemoveClaim(current.FindFirst(SessionLifetime.ExpirationClaim));
            current.AddClaim(new Claim(SessionLifetime.ExpirationClaim, "0"));
            provider.SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal())));
            Assert.IsNotNull(await client.GetAsync(token));
            Assert.IsTrue(SessionLifetime.IsCurrent((await provider.GetCurrentStateAsync()).User));

            await using AsyncServiceScope scope = identity.Services.CreateAsyncScope();
            UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
            Account? reader = await users.FindByNameAsync("reader");
            Assert.IsNotNull(reader);
            Assert.IsTrue((await users.ChangePasswordAsync(reader, "Strong-Password-123", "Replacement-Password-321")).Succeeded);
            using HttpResponseMessage rejected = await remembered.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, rejected.StatusCode);
            Assert.IsNull(await client.GetAsync(token));
        }, context.CancellationToken);

    private sealed class SessionProof(string proof) : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            throw new NotSupportedException();

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.AreEqual("vigiloomSession", identifier);
            return ValueTask.FromResult((T)(object)proof);
        }
    }
}
