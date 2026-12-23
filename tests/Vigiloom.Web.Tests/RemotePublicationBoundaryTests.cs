using Vigiloom.Infrastructure.Clients.Applications;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemotePublicationBoundaryTests(TestContext context)
{
    [TestMethod]
    public async Task DeviceHistoryPreviewUsesNetworkService()
    {
        Guid id = Guid.CreateVersion7();
        int calls = 0;
        using HttpClient client = new(new Handler(request =>
        {
            calls++;
            Assert.AreEqual($"/internal/v1/ping/{id:D}/publication-preview", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicDeviceHistory([])) };
        })) { BaseAddress = new Uri("http://network/") };
        DeviceHistoryPreviewReader reader = new(new RemoteNetworkPublicClient(client));
        Assert.IsNotNull(await reader.ReadAsync(id, context.CancellationToken));
        Assert.IsNull(await reader.ReadAsync(Guid.Empty, context.CancellationToken));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task PublicationChangesForwardActorToResources()
    {
        Guid actor = Guid.CreateVersion7();
        Guid id = Guid.CreateVersion7();
        PublicationChange change = new(true, PublicationPolicy.BaselineVersion, "version");
        using HttpClient client = new(new Handler(request =>
        {
            Assert.AreEqual($"/internal/v1/publication-management/devices/{id:D}", request.RequestUri!.AbsolutePath);
            PublicationManagementRequest<PublicationChange>? body = request.Content!.ReadFromJsonAsync<PublicationManagementRequest<PublicationChange>>(cancellationToken: context.CancellationToken).GetAwaiter().GetResult();
            Assert.AreEqual(actor, body!.ActorId);
            Assert.AreEqual(change, body.Input);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicationSaveResult(PublicationSaveStatus.Updated)) };
        })) { BaseAddress = new Uri("http://resources/") };
        RemotePublicationManagement remote = new(client);
        Assert.AreEqual(PublicationSaveStatus.Updated, (await remote.SaveAsync("devices", id, change, actor, context.CancellationToken)).Status);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request));
    }
}
