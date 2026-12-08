extern alias SecurityHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Web.Tests.Fixtures;

internal static class IntelligenceTestSite
{
    public static Task ExecuteAsync(Func<WebApplicationFactory<Program>, WebApplicationFactory<SecurityHost::Program>, IdentityTestService, CancellationToken, Task> action, CancellationToken token) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (securityDb, inner) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(identityDb.ConnectionString, inner);
            using WebApplicationFactory<SecurityHost::Program> security = new WebApplicationFactory<SecurityHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:Security", securityDb.ConnectionString);
                builder.UseSetting("Temporal:Enabled", "true");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
            });
            using HttpClient securityClient = security.CreateClient();
            await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(inner))
                await db.Database.MigrateAsync(inner);
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(securityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(inner);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Operations:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient("security")
                    .ConfigurePrimaryHttpMessageHandler(() => security.Server.CreateHandler()));
            });
            await action(web, security, identity, inner);
        }, outer), token);
}
