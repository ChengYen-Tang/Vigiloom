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
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool exists = true;
        int calls = 0;
        using HttpClient http = new(new Handler(request =>
        {
            calls++;
            Assert.AreEqual($"/internal/v1/ping/{id:D}/publication-preview", request.RequestUri!.AbsolutePath);
            return exists
                ? new HttpResponseMessage(HttpStatusCode.OK)
                  { Content = JsonContent.Create(new PublicDeviceHistory([new(now, 12.5)])) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        })) { BaseAddress = new Uri("http://network/") };
        DeviceHistoryPreviewReader reader = new(new RemoteNetworkPublicClient(http));

        PublicDeviceHistory? result = await reader.ReadAsync(id, context.CancellationToken);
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
        using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        Guid id = Guid.CreateVersion7();
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Network:Url", "http://network");
            builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services => services.AddHttpClient<RemoteNetworkPublicClient>()
                .ConfigurePrimaryHttpMessageHandler(() => new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new PublicDeviceHistory([])) })));
        });
        using HttpClient anonymous = PingTestSite.Client(web);
        using HttpClient reader = PingTestSite.Client(web);
        using HttpClient admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        await PingTestSite.LoginAsync(admin, "admin", token);
        string path = $"/api/v1/admin/publications/devices/{id:D}/history-preview";
        using (HttpResponseMessage response = await anonymous.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        using HttpResponseMessage allowed = await admin.GetAsync(path, token);
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        Assert.IsTrue(allowed.Headers.CacheControl?.NoStore);
    }, context.CancellationToken);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
