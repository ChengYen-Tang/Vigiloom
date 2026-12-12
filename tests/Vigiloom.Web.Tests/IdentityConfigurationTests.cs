extern alias IdentityHost;

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.WebAssembly.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using IdentityHost::Vigiloom.Identity.Domain;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class IdentityConfigurationTests
{
    [TestMethod]
    public async Task Policies_EnforceRoleBoundaries()
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        IAuthorizationService authorization = factory.Services.GetRequiredService<IAuthorizationService>();
        static ClaimsPrincipal Principal(string? role) => role is null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));
        Assert.IsTrue((await authorization.AuthorizeAsync(Principal(BuiltInRoles.Administrator), AccessPolicies.Administrator)).Succeeded);
        Assert.IsFalse((await authorization.AuthorizeAsync(Principal(BuiltInRoles.ReadOnly), AccessPolicies.Administrator)).Succeeded);
        Assert.IsTrue((await authorization.AuthorizeAsync(Principal(BuiltInRoles.ReadOnly), AccessPolicies.MonitoringRead)).Succeeded);
        Assert.IsFalse((await authorization.AuthorizeAsync(Principal(null), AccessPolicies.MonitoringRead)).Succeeded);
    }

    [TestMethod]
    public void Identity_UsesBuiltInStoresAndRestrictiveCookieSettings()
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Services:Identity:Url", "http://127.0.0.1:1");
        });
        using IServiceScope scope = factory.Services.CreateScope();
        IServiceProvider services = scope.ServiceProvider;
        AuthenticationOptions authentication = services.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        Assert.AreEqual(IdentityConstants.ApplicationScheme, authentication.DefaultScheme);
        using WebApplicationFactory<IdentityHost::Program> identity = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:VigiloomIdentity", "Server=127.0.0.1;Database=identity-test;Integrated Security=true;TrustServerCertificate=true"));
        using IServiceScope identityScope = identity.Services.CreateScope();
        Assert.IsNotNull(identityScope.ServiceProvider.GetRequiredService<UserManager<Account>>());
        Assert.IsNotNull(identityScope.ServiceProvider.GetRequiredService<RoleManager<Role>>());
        CookieAuthenticationOptions cookie = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        Assert.IsTrue(cookie.Cookie.HttpOnly);
        Assert.AreEqual(Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest, cookie.Cookie.SecurePolicy);
        Assert.AreEqual(Microsoft.AspNetCore.Http.SameSiteMode.Lax, cookie.Cookie.SameSite);
        Assert.AreEqual(TimeSpan.FromHours(8), cookie.ExpireTimeSpan);
        Assert.IsNotNull(cookie.Events.OnValidatePrincipal);
        Assert.IsNotNull(services.GetRequiredService<IdentityCookieValidator>());
        Assert.IsFalse(services.GetRequiredService<IOptions<AuthenticationStateSerializationOptions>>().Value.SerializeAllClaims);
    }
}
