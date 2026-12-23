using Vigiloom.Infrastructure.Clients.Security;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Web.AgentVersions;
using Vigiloom.Web.HostMonitoring;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteSettingsBoundaryTests(TestContext context)
{
    [TestMethod]
    public async Task SecuritySettingsAndBaselineDoNotRequireLocalDatabase()
    {
        ServiceCollection services = new();
        services.AddHttpClient("security", client => client.BaseAddress = new Uri("http://security/"))
            .ConfigurePrimaryHttpMessageHandler(() => new NotFoundHandler());
        services.AddScoped<IntegritySettingsAccess>();
        services.AddScoped<InventorySettingsAccess>();
        services.AddScoped<BaselineAccess>();
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        Guid id = Guid.CreateVersion7();
        Assert.IsNull(await scope.ServiceProvider.GetRequiredService<IntegritySettingsAccess>().ListAsync(id, context.CancellationToken));
        Assert.IsNull(await scope.ServiceProvider.GetRequiredService<InventorySettingsAccess>().GetAsync(id, context.CancellationToken));
        Assert.IsNull(await scope.ServiceProvider.GetRequiredService<BaselineAccess>().GetAsync(id, context.CancellationToken));
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
