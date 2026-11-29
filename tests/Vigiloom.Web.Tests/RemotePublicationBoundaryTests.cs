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
        var id = Guid.CreateVersion7();
        var calls = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.AreEqual($"/internal/v1/ping/{id:D}/publication-preview", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicDeviceHistory([])) };
        })) { BaseAddress = new Uri("http://network/") };
        var reader = new DeviceHistoryPreviewReader(new RemoteNetworkPublicClient(client));
        Assert.IsNotNull(await reader.ReadAsync(id, context.CancellationToken));
        Assert.IsNull(await reader.ReadAsync(Guid.Empty, context.CancellationToken));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task TemplateChangesForwardActorToResources()
    {
        var actor = Guid.CreateVersion7();
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.AreEqual("/internal/v1/publication-management/templates", request.RequestUri!.AbsolutePath);
            var body = request.Content!.ReadFromJsonAsync<PublicationManagementRequest<CreatePublicationTemplate>>(cancellationToken: context.CancellationToken).GetAwaiter().GetResult();
            Assert.AreEqual(actor, body!.ActorId);
            Assert.AreEqual("Public", body.Input.Name);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new TemplateOperationResult<PublicationTemplateItem>(TemplateOperationStatus.Success)) };
        })) { BaseAddress = new Uri("http://resources/") };
        var remote = new RemotePublicationManagement(client);
        Assert.AreEqual(TemplateOperationStatus.Success, (await remote.CreateAsync(new("Public", true, true), actor, context.CancellationToken)).Status);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request));
    }
}
