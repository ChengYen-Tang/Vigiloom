using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class PublicReaderRevocationTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeviceStatusRechecksPublicationBeforeReturning(bool revoke)
    {
        var id = Guid.CreateVersion7();
        var policy = new PublishedDevicePolicy(id, "Public device", "private.example", true, true, false, null, 0, null, "v1", null);
        var resourceCalls = 0;
        using var resources = Client(request =>
        {
            Assert.AreEqual($"/internal/v1/publications/devices/{id:D}", request.RequestUri!.AbsolutePath);
            resourceCalls++;
            return revoke && resourceCalls == 2
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(policy) };
        });
        using var network = Client(request => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = JsonContent.Create(new PublicDevice(id, "Public device", "Operational", 1, null)) });
        using var observability = Client(_ => throw new AssertFailedException("Unexpected observability request."));
        var reader = new PublicReader(new RemotePublicReader(resources, new RemoteNetworkPublicClient(network), new PublicObservationClient(observability)));

        var result = await reader.DeviceAsync(id, TestContext.CancellationToken);

        Assert.AreEqual(2, resourceCalls);
        if (revoke) Assert.IsNull(result);
        else { Assert.IsNotNull(result); Assert.AreEqual("Public device", result.Name); }
    }

    public TestContext TestContext { get; set; } = null!;
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> send) =>
        new(new Handler(send)) { BaseAddress = new Uri("https://example.invalid/") };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
