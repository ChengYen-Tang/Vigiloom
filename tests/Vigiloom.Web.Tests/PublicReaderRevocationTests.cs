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
        Guid id = Guid.CreateVersion7();
        PublishedDevicePolicy policy = new(id, "Public device", "private.example", true, true, false, null, 0, null, "v1", null);
        int resourceCalls = 0;
        using HttpClient resources = Client(request =>
        {
            Assert.AreEqual($"/internal/v1/publications/devices/{id:D}", request.RequestUri!.AbsolutePath);
            resourceCalls++;
            return revoke && resourceCalls == 2
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(policy) };
        });
        using HttpClient network = Client(request => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = JsonContent.Create(new PublicDevice(id, "Public device", "Operational", 1, null)) });
        using HttpClient observability = Client(_ => throw new AssertFailedException("Unexpected observability request."));
        PublicReader reader = new(new RemotePublicReader(resources, new RemoteNetworkPublicClient(network), new PublicObservationClient(observability)));

        PublicDevice? result = await reader.DeviceAsync(id, TestContext.CancellationToken);

        Assert.AreEqual(2, resourceCalls);
        if (revoke) Assert.IsNull(result);
        else { Assert.IsNotNull(result); Assert.AreEqual("Public device", result.Name); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GroupMembersAreHiddenWhenPolicyChangesDuringStatusRead(bool revokeGroup)
    {
        Guid id = Guid.CreateVersion7(); Guid group = Guid.CreateVersion7();
        PublishedDevicePolicy original = new(id, "Public device", "private.example", true, true, false, null, 0, null, "v1", null);
        PublishedDevicePolicy stricter = original with { ShowLatency = false, Version = "v2" };
        PublishedGroupPolicy groupPolicy = new(group, "Public group", "v1");
        int pageCalls = 0; int groupCalls = 0;
        using HttpClient resources = Client(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == $"/internal/v1/publications/groups/{group:D}")
            {
                groupCalls++;
                return revokeGroup && groupCalls == 2 ? new(HttpStatusCode.NotFound) :
                    new(HttpStatusCode.OK) { Content = JsonContent.Create(groupPolicy) };
            }
            Assert.AreEqual("/internal/v1/publications/devices", path);
            pageCalls++;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicPage<PublishedDevicePolicy>([pageCalls == 1 || revokeGroup ? original : stricter], 1, false)) };
        });
        using HttpClient network = Client(_ => new(HttpStatusCode.OK)
            { Content = JsonContent.Create(new[] { new PublicDevice(id, "Public device", "Operational", 12, null) }) });
        using HttpClient observability = Client(_ => throw new AssertFailedException("Unexpected observability request."));
        PublicReader reader = new(new RemotePublicReader(resources, new RemoteNetworkPublicClient(network), new PublicObservationClient(observability)));
        PublicPage<PublicDevice> result = await reader.DevicesAsync(null, 1, group, TestContext.CancellationToken);
        Assert.AreEqual(2, pageCalls);
        Assert.AreEqual(2, groupCalls);
        Assert.IsEmpty(result.Items);
    }

    public TestContext TestContext { get; set; } = null!;
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> send) =>
        new(new Handler(send)) { BaseAddress = new Uri("https://example.invalid/") };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
