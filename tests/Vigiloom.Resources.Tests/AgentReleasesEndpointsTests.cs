using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Vigiloom.Contracts.Agent;
using Vigiloom.Resources.AgentPackages;

namespace Vigiloom.Resources.Tests;

[TestClass]
public sealed class AgentReleasesEndpointsTests
{
    [TestMethod]
    public async Task InternalReleaseListWorksAndPublicListRequiresAuthentication()
    {
        using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Resources"] = "Server=(localdb)\\MSSQLLocalDB;Database=unused;Integrated Security=true", ["Vigiloom:SelfTelemetry:Enabled"] = "false" }));
            builder.ConfigureTestServices(services =>
            {
                foreach (ServiceDescriptor? item in services.Where(item => item.ServiceType == typeof(IHostedService) && item.ImplementationType?.Name == "WorkDispatcher").ToArray())
                    services.Remove(item);
                services.RemoveAll<GitHubAgentReleases>();
                services.AddSingleton(new GitHubAgentReleases(new HttpClient(new EmptyReleasesHandler()) { BaseAddress = new Uri("https://example.invalid/") }));
            });
        });
        using HttpClient client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using HttpResponseMessage internalResponse = await client.GetAsync("/internal/v1/agent-releases?page=1", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, internalResponse.StatusCode);
        AgentReleasePage? page = await internalResponse.Content.ReadFromJsonAsync<AgentReleasePage>(cancellationToken: TestContext.CancellationToken);
        Assert.IsNotNull(page);
        Assert.IsEmpty(page.Items);
        using HttpResponseMessage publicResponse = await client.GetAsync("/api/v1/agent-releases?page=1", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, publicResponse.StatusCode);
    }

    public TestContext TestContext { get; set; } = null!;

    private sealed class EmptyReleasesHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") });
    }
}
