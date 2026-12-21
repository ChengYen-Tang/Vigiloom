using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Web.Services;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteApplicationBoundaryTests(TestContext context)
{
    [TestMethod]
    public async Task RegistrationAndStateChangeUseResources()
    {
        Guid actor = Guid.CreateVersion7();
        Guid source = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        using HttpClient client = new(new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/internal/v1/application-services")
            {
                RegisterApplicationRequest? registration = await request.Content!.ReadFromJsonAsync<RegisterApplicationRequest>(cancellationToken: context.CancellationToken);
                Assert.AreEqual(actor, registration!.ActorId);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new RegisterApplicationResult(service, true)) };
            }
            ApplicationStateChange? change = await request.Content!.ReadFromJsonAsync<ApplicationStateChange>(cancellationToken: context.CancellationToken);
            Assert.AreEqual(actor, change!.ActorId);
            Assert.AreEqual("archive", change.Action);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(ApplicationStateChangeStatus.Updated) };
        })) { BaseAddress = new Uri("http://resources/") };
        RegisterApplicationResult registrationResult = await new ApplicationRegistrationClient(client).RegisterAsync(new(source, "api", "prod", "API", "", actor), context.CancellationToken);
        Assert.IsTrue(registrationResult.Created);
        Assert.AreEqual(service, registrationResult.ServiceId);
        ApplicationStateChangeStatus result = await new RemoteApplicationManagement(client).SetArchivedAsync(service, "version", true, actor, context.CancellationToken);
        Assert.AreEqual(ApplicationStateChangeStatus.Updated, result);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => response(request);
    }
}
