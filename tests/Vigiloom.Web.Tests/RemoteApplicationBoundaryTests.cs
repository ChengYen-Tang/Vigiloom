using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Web.Services;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteApplicationBoundaryTests(TestContext context)
{
    [TestMethod]
    public async Task CandidateApprovalAndStateChangeUseResources()
    {
        var actor = Guid.CreateVersion7();
        var candidate = Guid.CreateVersion7();
        var service = Guid.CreateVersion7();
        using var client = new HttpClient(new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/approve", StringComparison.Ordinal))
            {
                var approval = await request.Content!.ReadFromJsonAsync<ApplicationApprovalRequest>(cancellationToken: context.CancellationToken);
                Assert.AreEqual(actor, approval!.ActorId);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ApplicationApprovalResult(ApplicationApprovalStatus.Approved, service)) };
            }
            var change = await request.Content!.ReadFromJsonAsync<ApplicationStateChange>(cancellationToken: context.CancellationToken);
            Assert.AreEqual(actor, change!.ActorId);
            Assert.AreEqual("archive", change.Action);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(ApplicationStateChangeStatus.Updated) };
        })) { BaseAddress = new Uri("http://resources/") };
        var approvalResult = await new RemoteCandidateAdministration(client).ApproveAsync(candidate, actor, context.CancellationToken);
        Assert.AreEqual(ApprovalStatus.Approved, approvalResult.Status);
        Assert.AreEqual(service, approvalResult.ServiceId);
        var result = await new RemoteApplicationManagement(client).SetArchivedAsync(service, "version", true, actor, context.CancellationToken);
        Assert.AreEqual(ApplicationStateChangeStatus.Updated, result);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => response(request);
    }
}
