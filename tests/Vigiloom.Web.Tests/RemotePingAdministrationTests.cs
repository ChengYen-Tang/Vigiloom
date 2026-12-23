using Vigiloom.Infrastructure.Clients.Network;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Network;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemotePingAdministrationTests(TestContext context)
{
    [TestMethod]
    public async Task SendsRetentionPreviewAndPreservesConflict()
    {
        Guid actor = Guid.CreateVersion7();
        PingRetentionPreviewRequest input = new(10, 30, "version");
        using HttpClient client = new(new Handler(async request =>
        {
            Assert.AreEqual("/internal/v1/ping/retention/preview", request.RequestUri!.AbsolutePath);
            PingRetentionPreviewCommand? command = await request.Content!.ReadFromJsonAsync<PingRetentionPreviewCommand>(context.CancellationToken);
            Assert.IsNotNull(command);
            Assert.AreEqual(actor, command.Actor);
            Assert.AreEqual(input, command.Input);
            return new HttpResponseMessage(HttpStatusCode.Conflict);
        })) { BaseAddress = new Uri("http://network/") };
        IPingRetentionSettings remote = (IPingRetentionSettings)new RemotePingAdministration(client);
        Assert.IsNull(await remote.PreviewAsync(input, actor, context.CancellationToken));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
