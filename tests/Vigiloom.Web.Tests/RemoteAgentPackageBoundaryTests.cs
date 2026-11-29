using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Web.AgentPackages;
using Vigiloom.Web.AgentVersions;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteAgentPackageBoundaryTests(TestContext context)
{
    [TestMethod]
    public async Task PackageRemovalAndAssignmentUseResources()
    {
        var actor = Guid.CreateVersion7();
        var agent = Guid.CreateVersion7();
        var package = Guid.CreateVersion7();
        using var client = new HttpClient(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Delete)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(AgentPackageRemovalResult.InUse) };
            var body = await request.Content!.ReadFromJsonAsync<AgentVersionAssignmentCommand>(cancellationToken: context.CancellationToken);
            Assert.AreEqual(actor, body!.ActorId);
            Assert.AreEqual(package, body.PackageId);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(VersionAssignmentResult.Saved) };
        })) { BaseAddress = new Uri("http://resources/") };
        Assert.AreEqual(AgentPackageRemovalResult.InUse, await new RemoteAgentPackageLibrary(client).RemoveAsync(package, context.CancellationToken));
        Assert.AreEqual(VersionAssignmentResult.Saved, await new RemoteAgentAssignments(client).SetAsync(agent, package, "version", actor, context.CancellationToken));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => response(request);
    }
}
