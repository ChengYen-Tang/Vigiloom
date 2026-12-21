using Vigiloom.Infrastructure.Clients.Overview;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class PublicStatusStreamTests(TestContext context)
{
    [TestMethod]
    [DataRow(PublicationResourceKind.Device)]
    [DataRow(PublicationResourceKind.Service)]
    [DataRow(PublicationResourceKind.Group)]
    public async Task RevocationEndsStreamAndReleasesItsSlot(PublicationResourceKind kind)
    {
        Guid id = Guid.CreateVersion7(); DateTimeOffset now = DateTimeOffset.UtcNow; int reads = 0;
        using HttpClient resources = Client(_ =>
        {
            if (Interlocked.Increment(ref reads) > 2) return new(HttpStatusCode.NotFound);
            object policy = kind switch
            {
                PublicationResourceKind.Device => new PublishedDevicePolicy(id, "Public device", "private.example", true, null, "v1"),
                PublicationResourceKind.Service => new PublishedServicePolicy(id, "Public service", PublicationPolicy.BaselineVersion, now, "v1"),
                _ => new PublishedGroupSummary(id, "Public group", 1, 0, "v1")
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(policy) };
        });
        using HttpClient network = Client(_ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicDevice(id, "Public device", "Operational", 1, null)) });
        using HttpClient observation = Client(request =>
        {
            object body = request.RequestUri!.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal)
                ? new[] { new PublicObservationVersions(id, [1], [2]) }
                : new Dictionary<Guid, PublicHealthOverview> { [id] = new(new ServiceHealthStatus(ServiceHealthState.Healthy, 1, 0), now, false, false) };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        });
        PublicReader reader = new(new RemotePublicReader(resources, new RemoteNetworkPublicClient(network), new PublicObservationClient(observation)));
        using PublicStreamAdmission admission = new(1, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), TimeProvider.System);
        ServiceCollection services = new(); services.AddLogging(); services.AddRouting();
        await using ServiceProvider provider = services.BuildServiceProvider();
        DefaultHttpContext? http = new() { RequestServices = provider, RequestAborted = context.CancellationToken };
        await using MemoryStream body = new(); http.Response.Body = body;
        await new PublicStatusStream(kind, id, reader, admission).ExecuteAsync(http).WaitAsync(TimeSpan.FromSeconds(3), context.CancellationToken);
        string text = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("event: status", text); Assert.Contains("event: unavailable", text);
        Assert.AreEqual(1, admission.Slots.CurrentCount);
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> send) =>
        new(new Handler(send)) { BaseAddress = new Uri("https://example.invalid/") };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request));
    }
}
