extern alias ResourcesHost;
using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Infrastructure.Clients.Applications;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http.Json;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ResourcesHost::Vigiloom.Resources.Application;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Services;

namespace Vigiloom.Web.Tests.Fixtures;

internal static class PublicationTestSite
{
    public static Task ExecuteAsync(Func<WebApplicationFactory<Program>, WebApplicationFactory<ResourcesHost::Program>, CancellationToken, Task> action, CancellationToken token) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDb, inner) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(identityDb.ConnectionString, inner);
            using WebApplicationFactory<ResourcesHost::Program> resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:Resources", resourcesDb.ConnectionString);
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<IApplicationSourceVerifier>();
                    services.AddSingleton<IApplicationSourceVerifier>(new ActiveSources());
                });
            });
            using HttpClient resourceClient = resources.CreateClient();
            await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(inner))
                await db.Database.MigrateAsync(inner);
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(resourcesDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(inner);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemotePublicationManagement>().ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                    services.AddHttpClient<RemotePublicReader>().ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                    services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                    services.AddHttpClient<RemoteGroupManagement>().ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                    services.AddHttpClient<RemoteServiceMembership>().ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                    services.AddHttpClient<RemoteApplicationManagement>().ConfigurePrimaryHttpMessageHandler(() => resources.Server.CreateHandler());
                    services.RemoveAll<IPingStatusReader>(); services.AddSingleton<IPingStatusReader>(new UnknownPing());
                    services.AddHttpClient<ServiceQueries>().ConfigurePrimaryHttpMessageHandler(() => new UnknownHealth());
                    services.AddHttpClient<RemoteNetworkPublicClient>().ConfigurePrimaryHttpMessageHandler(() => new History());
                });
            });
            await action(web, resources, inner);
        }, outer), token);

    private sealed class UnknownHealth : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            object result = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) switch
            {
                ["internal", "v1", "services", string id] => new Vigiloom.Contracts.Services.ServiceDetails(
                    Guid.Parse(id), "Orders", "orders", "", "production", now, false, false, null, null, null, now),
                ["internal", "v1", "health", _, "status"] => new ServiceHealthStatus(ServiceHealthState.Unknown, 0, 0),
                ["internal", "v1", "health", _, "history"] => new ServiceHealthHistory([], null, 1),
                ["internal", "v1", "services", _, "http-metrics"] => new ServiceHttpMetrics("Missing", null, null, null, null, null),
                _ => throw new InvalidOperationException($"Unexpected service request {request.RequestUri.AbsolutePath}.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }

    private sealed class ActiveSources : IApplicationSourceVerifier
    {
        public Task<ApplicationSourceStatus> GetAsync(Guid sourceId, CancellationToken token) =>
            Task.FromResult(new ApplicationSourceStatus(true, "Source"));
    }

    private sealed class History : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/history", StringComparison.Ordinal) &&
                !request.RequestUri.AbsolutePath.EndsWith("/publication-preview", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset point = now.AddTicks(-(now.UtcTicks % TimeSpan.FromMinutes(5).Ticks)).AddDays(-2);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new PublicDeviceHistory([new(point, 12.34)], now)) });
        }
    }

    private sealed class UnknownPing : IPingStatusReader
    {
        public Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string version, CancellationToken token) => Task.FromResult(
            new DevicePingStatus(id, targets.Select(target => new PingTargetStatus(target, null, "central", Reachability.Unknown,
                "尚無量測資料", null, null, null, false)).ToArray()));
        public Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<Guid, DevicePingStatus>>(new Dictionary<Guid, DevicePingStatus>());
    }
}
