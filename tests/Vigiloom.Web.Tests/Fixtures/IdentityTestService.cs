extern alias IdentityHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;

namespace Vigiloom.Web.Tests.Fixtures;

/// <summary>Real identity service backed by its own test database.</summary>
internal sealed class IdentityTestService : IDisposable
{
    private readonly WebApplicationFactory<IdentityHost::Program> factory;

    private IdentityTestService(WebApplicationFactory<IdentityHost::Program> factory, string address)
    {
        this.factory = factory;
        Address = address;
    }

    public string Address { get; }
    public IDbContextFactory<IdentityAccessDbContext> Contexts => factory.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
    public IServiceProvider Services => factory.Services;

    public async Task SeedAccountAuditAsync(CancellationToken token)
    {
        var contexts = factory.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
        await using var db = await contexts.CreateDbContextAsync(token);
        var subject = Guid.CreateVersion7();
        db.AccountAuditEvents.AddRange(new AccountAuditEvent(null, subject, "PasswordResetCompleted", DateTimeOffset.UtcNow),
            new AccountAuditEvent(null, subject, "unapproved-sensitive-action", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(token);
    }

    public static async Task<IdentityTestService> StartAsync(string connectionString, CancellationToken token, bool seedAccounts = true)
    {
        var factory = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:VigiloomIdentity", connectionString);
            builder.UseSetting("Vigiloom:SetupToken", "test-only-bootstrap-secret-with-adequate-length");
            builder.UseUrls("http://127.0.0.1:0");
        });
        try
        {
            factory.UseKestrel(0);
            factory.StartServer();
            var contexts = factory.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            await using (var db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await RoleInitializer.InitializeAsync(contexts, token);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                foreach (var (name, role) in seedAccounts ? new[] { ("admin", BuiltInRoles.Administrator), ("reader", BuiltInRoles.ReadOnly) } : [])
                {
                    var user = new Account { UserName = name };
                    Assert.IsTrue((await users.CreateAsync(user, "Strong-Password-123")).Succeeded);
                    Assert.IsTrue((await users.AddToRoleAsync(user, role)).Succeeded);
                }
            }
            var address = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new IdentityTestService(factory, address);
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    public void Dispose() => factory.Dispose();
}
