using Vigiloom.Infrastructure.Clients.Overview;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class PublicReaderRevocationTests
{
    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 2)]
    [DataRow(50, 2)]
    public async Task GroupDirectoryRechecksThePageAndUsesCurrentCounts(int count, int expectedCalls)
    {
        PublishedGroupSummary[] groups = Enumerable.Range(0, count)
            .Select(i => new PublishedGroupSummary(Guid.CreateVersion7(), $"Group {i}", i, 0, "v1")).ToArray();
        int calls = 0;
        using HttpClient resources = Client(request =>
        {
            calls++;
            if (count == 1 && calls == 2)
            {
                Assert.AreEqual($"/internal/v1/publications/groups/{groups[0].Id:D}/summary", request.RequestUri!.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(groups[0] with { ServiceCount = 1 }) };
            }
            Assert.AreEqual("/internal/v1/publications/groups?search=Group&page=2", request.RequestUri!.PathAndQuery);
            PublishedGroupSummary[] results = calls == 1 ? groups : groups.Reverse().Select(x => x with { ServiceCount = 1 }).ToArray();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicPage<PublishedGroupSummary>(results, 2, calls == 1)) };
        });
        RemotePublicReader reader = new(resources, new RemoteNetworkPublicClient(resources), new PublicObservationClient(resources));

        PublicPage<PublicGroup> result = await reader.GroupsAsync("Group", 2, TestContext.CancellationToken);

        Assert.AreEqual(expectedCalls, calls);
        Assert.IsTrue(result.HasMore);
        Assert.AreEqual(2, result.Page);
        Assert.AreSequenceEqual(groups.Select(x => x.Id), result.Items.Select(x => x.Id));
        Assert.IsTrue(result.Items.All(x => x.ServiceCount == 1));
    }

    [TestMethod]
    public async Task GroupDirectoryRechecksDisplacedIdsAndExcludesRevokedOrChangedGroups()
    {
        PublishedGroupSummary moved = new(Guid.CreateVersion7(), "Moved", 1, 0, "v1");
        PublishedGroupSummary revoked = new(Guid.CreateVersion7(), "Revoked", 2, 0, "v1");
        PublishedGroupSummary changed = new(Guid.CreateVersion7(), "Changed", 3, 0, "v1");
        int pages = 0;
        using HttpClient resources = Client(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == $"/internal/v1/publications/groups/{moved.Id:D}/summary")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(moved with { DeviceCount = 4 }) };
            if (path == $"/internal/v1/publications/groups/{revoked.Id:D}/summary") return new(HttpStatusCode.NotFound);
            Assert.AreEqual("/internal/v1/publications/groups", path);
            PublishedGroupSummary[] items = ++pages == 1 ? [moved, revoked, changed] : [changed with { Version = "v2" }];
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicPage<PublishedGroupSummary>(items, 1, false)) };
        });
        RemotePublicReader reader = new(resources, new RemoteNetworkPublicClient(resources), new PublicObservationClient(resources));

        PublicPage<PublicGroup> result = await reader.GroupsAsync(null, 1, TestContext.CancellationToken);

        Assert.AreEqual(new PublicGroup(moved.Id, moved.Name, 4, 0), result.Items.Single());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeviceStatusRechecksPublicationBeforeReturning(bool revoke)
    {
        Guid id = Guid.CreateVersion7();
        PublishedDevicePolicy policy = new(id, "Public device", "private.example", true, null, "v1");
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
        PublishedDevicePolicy original = new(id, "Public device", "private.example", true, null, "v1");
        PublishedDevicePolicy stricter = original with { Enabled = false, Version = "v2" };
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
