using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class PublicationFailureTests(TestContext context)
{
    [TestMethod]
    public async Task PublicApiDoesNotRevealDownstreamFailure()
    {
        var failure = new FailingResources();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services => services.AddHttpClient<RemotePublicReader>()
                .ConfigurePrimaryHttpMessageHandler(() => failure));
        });
        using var client = PingTestSite.Client(web);
        using var response = await client.GetAsync("/api/v1/public/devices", context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.IsGreaterThan(0, failure.Calls);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(context.CancellationToken) +
            string.Join('\n', response.Headers.Concat(response.Content.Headers).Select(header => $"{header.Key}: {string.Join(", ", header.Value)}"));
        Assert.DoesNotContain("private-internal-server", body);
        Assert.DoesNotContain("10.49.12.33", body);
        Assert.DoesNotContain("SELECT secret", body);
    }

    private sealed class FailingResources : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            throw new HttpRequestException("private-internal-server 10.49.12.33 SELECT secret");
        }
    }
}
