extern alias ResourcesHost;
extern alias OperationsHost;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Vigiloom.Web.Devices;
using Vigiloom.Web.Groups;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class ServiceDiscoveryRoutingTests(TestContext context)
{
    [TestMethod]
    public async Task WebResourceClientsResolveLogicalServiceName()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication upstream = builder.Build();
        upstream.MapGet("/probe", () => "resources");
        await upstream.StartAsync(context.CancellationToken);
        Uri address = new(upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Resources:Url"] = "http://test-resources",
                ["Services:test-resources:http:0"] = address.Authority
            })));
        using HttpClient startup = web.CreateClient();
        IHttpClientFactory clients = web.Services.GetRequiredService<IHttpClientFactory>();
        foreach (string? name in new[] { nameof(RemoteDeviceManagement), nameof(RemoteGroupManagement), nameof(RemotePublicReader) })
        {
            using HttpClient client = clients.CreateClient(name);
            Assert.AreEqual("resources", await client.GetStringAsync("/probe", context.CancellationToken));
        }
    }

    [TestMethod]
    public async Task ResourceClientsResolveLogicalServiceName()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication upstream = builder.Build();
        upstream.MapGet("/probe", () => "host");
        await upstream.StartAsync(context.CancellationToken);
        Uri address = new(upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        using WebApplicationFactory<ResourcesHost::Program> resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Observability:Url"] = "http://test-host",
                ["Services:test-host:http:0"] = address.Authority
            })));
        using HttpClient startup = resources.CreateClient();
        IHttpClientFactory clients = resources.Services.GetRequiredService<IHttpClientFactory>();
        foreach (string? name in new[] { "IPackageRuntimeUsage", "IHostAgentVersion", "ObservationSourceVerifier" })
        {
            using HttpClient client = clients.CreateClient(name);
            Assert.AreEqual("host", await client.GetStringAsync("http://test-host/probe", context.CancellationToken));
        }
    }

    [TestMethod]
    public async Task OperationsIdentityClientResolvesLogicalServiceName()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication upstream = builder.Build();
        upstream.MapGet("/probe", () => "identity");
        await upstream.StartAsync(context.CancellationToken);
        Uri address = new(upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        using WebApplicationFactory<OperationsHost::Program> host = new WebApplicationFactory<OperationsHost::Program>().WithWebHostBuilder(web =>
        {
            web.UseSetting("Hangfire:Enabled", "false");
            web.UseSetting("Temporal:EnableOperationsWorker", "false");
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Operations"] = "Server=localhost;Database=unused;Integrated Security=true;Encrypt=false",
                ["Services:Identity:Url"] = "http://test-identity",
                ["Services:test-identity:http:0"] = address.Authority
            }));
            web.ConfigureTestServices(services =>
            {
                foreach (ServiceDescriptor? item in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                    x.ImplementationType?.Name is "WorkDispatcher" or "LineAggregationWorker").ToArray()) services.Remove(item);
            });
        });
        using HttpClient startup = host.CreateClient();
        using HttpClient client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("RemoteIdentityAuditRetention");
        Assert.AreEqual("identity", await client.GetStringAsync("/probe", context.CancellationToken));
    }
}

