using Vigiloom.Infrastructure.Clients.Security;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Web.AgentVersions;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class YaraScanAccessTests
{
    [TestMethod]
    public void PublicSyncOnlyReadsStandaloneRulesFromGitHub()
    {
        Assert.IsTrue(YaraScanAccess.PublicRule("https://raw.githubusercontent.com/org/project/main/test.yar"));
        Assert.IsFalse(YaraScanAccess.PublicRule("https://raw.githubusercontent.com@localhost/org/project/main/test.yar"));
        Assert.IsFalse(YaraScanAccess.PublicRule("http://raw.githubusercontent.com/org/project/main/test.yara"));
        Assert.IsFalse(YaraScanAccess.PublicRule("https://raw.githubusercontent.com/org/project/main/test.yara?token=private"));
    }

    [TestMethod]
    public async Task RemoteBadRequestPreservesInputErrorForAllOperations()
    {
        using HttpClient http = new(new BadRequestHandler()) { BaseAddress = new Uri("http://security/") };
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Services:Security:Url"] = "http://security" }).Build();
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        YaraScanAccess scans = new(services, new Clients(http));
        Guid device = Guid.CreateVersion7();
        Guid scan = Guid.CreateVersion7();
        await Assert.ThrowsAsync<ArgumentException>(() => scans.ListAsync(device, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => scans.GetAsync(device, scan, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => scans.CancelAsync(device, scan, CancellationToken.None));
    }

    private sealed class Clients(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
    private sealed class BadRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
    }
}
