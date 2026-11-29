using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class DeviceHistoryPreviewTests(TestContext context)
{
    [TestMethod]
    public async Task PreviewUsesNetworkServiceAndRespectsUnavailableResources()
    {
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var exists = true;
        var calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.AreEqual($"/internal/v1/ping/{id:D}/publication-preview", request.RequestUri!.AbsolutePath);
            return exists
                ? new HttpResponseMessage(HttpStatusCode.OK)
                  { Content = JsonContent.Create(new PublicDeviceHistory([new(now, 12.5)])) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        })) { BaseAddress = new Uri("http://network/") };
        var reader = new DeviceHistoryPreviewReader(new RemoteNetworkPublicClient(http));

        var result = await reader.ReadAsync(id, context.CancellationToken);
        Assert.AreEqual(12.5, Assert.ContainsSingle(result!.Points).AverageLatencyMilliseconds);
        exists = false;
        Assert.IsNull(await reader.ReadAsync(id, context.CancellationToken));
        Assert.IsNull(await reader.ReadAsync(Guid.Empty, context.CancellationToken));
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task PreviewRequiresAdministrator() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var id = Guid.CreateVersion7();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Network:Url", "http://network");
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services => services.AddHttpClient<RemoteNetworkPublicClient>()
                .ConfigurePrimaryHttpMessageHandler(() => new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new PublicDeviceHistory([])) })));
        });
        using var anonymous = PingTestSite.Client(web);
        using var reader = PingTestSite.Client(web);
        using var admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        await PingTestSite.LoginAsync(admin, "admin", token);
        var path = $"/api/v1/admin/publications/devices/{id:D}/history-preview";
        using (var response = await anonymous.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (var response = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        using var allowed = await admin.GetAsync(path, token);
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        Assert.IsTrue(allowed.Headers.CacheControl?.NoStore);
    }, context.CancellationToken);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
