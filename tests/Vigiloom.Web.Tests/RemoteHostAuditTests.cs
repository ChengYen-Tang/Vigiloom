using Vigiloom.Infrastructure.Clients.Activity;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Web.Diagnostics;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteHostAuditTests(TestContext context)
{
    [TestMethod]
    public async Task AgentIdentityUsesOperationsHistoryAfterResourcesCutover()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        OperationAuditQuery query = new(now.AddMinutes(-1), now.AddMinutes(1));
        Guid device = Guid.CreateVersion7(); Guid agent = Guid.CreateVersion7(); Guid actor = Guid.CreateVersion7(); Guid package = Guid.CreateVersion7();
        OperationAuditEntry[] entries =
        [
            new(now, agent, device, null, AgentRegistration: new(AgentRegistrationAction.AgentEnrolled, agent, true)),
            new(now.AddSeconds(-1), actor, device, null, AgentAssignment: new(agent, package, null))
        ];
        using HttpClient client = new(new Handler(request =>
        {
            Assert.AreEqual("/internal/v1/audit/agent-registration", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new OperationAuditPage(entries, 1, false, false)) });
        })) { BaseAddress = new Uri("http://operations/") };
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Services:Resources:Url"] = "http://resources", ["Services:Operations:Url"] = "http://operations" }).Build();
        using ServiceProvider services = new ServiceCollection().AddSingleton(new RemoteAuditQuery(client))
            .AddSingleton(provider => new AuditQueryReader(provider.GetRequiredService<RemoteAuditQuery>())).AddSingleton<AgentIdentityAuditFeed>().BuildServiceProvider();
        AuditFeedReader reader = new(null!, null!, services.GetRequiredService<AgentIdentityAuditFeed>(), null!, null!, null!);
        AuditFeedPage? page = await reader.QueryAsync(new ClaimsPrincipal(), AuditFeedSource.AgentIdentity, query, context.CancellationToken);
        Assert.HasCount(2, page.Items);
        Assert.AreEqual(AuditFeedAction.AgentEnrolled, page.Items[0].Action);
        Assert.IsNull(page.Items[0].ActorId);
        Assert.AreEqual(agent, page.Items[0].AgentId);
        Assert.AreEqual(AuditFeedAction.AgentVersionAssignmentCancelled, page.Items[1].Action);
        Assert.AreEqual(actor, page.Items[1].ActorId);
        Assert.AreEqual(package, page.Items[1].AgentVersion!.PreviousPackageId);
    }

    [TestMethod]
    public async Task AuditReaderRoutesHostSourcesToHostService()
    {
        OperationAuditQuery query = new(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        AuditFeedPage expected = new(AuditFeedSource.AgentMetricSettings, [], 1, false, false);
        using HttpClient client = new(new Handler(async request =>
        {
            Assert.AreEqual("/internal/v1/audit/query", request.RequestUri!.AbsolutePath);
            AuditFeedRequest? input = await request.Content!.ReadFromJsonAsync<AuditFeedRequest>(context.CancellationToken);
            Assert.AreEqual(expected.Source, input!.Source);
            Assert.AreEqual(query, input.Query);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(expected) };
        })) { BaseAddress = new Uri("http://host/") };
        using ServiceProvider services = new ServiceCollection().AddSingleton(new RemoteHostAuditFeed(client)).BuildServiceProvider();
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Services:HostMonitoring:Url"] = "http://host" }).Build();
        AuditFeedReader reader = new(null!, null!, null!, services.GetRequiredService<RemoteHostAuditFeed>(), null!, null!);
        AuditFeedPage actual = await reader.QueryAsync(new ClaimsPrincipal(), expected.Source, query, context.CancellationToken);
        Assert.AreEqual(expected.Source, actual.Source);
        Assert.AreEqual(expected.Page, actual.Page);
    }

    [TestMethod]
    public async Task AuditReaderRoutesInventoryToSecurityService()
    {
        OperationAuditQuery query = new(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        AuditFeedPage expected = new(AuditFeedSource.InventorySettings, [], 1, false, false);
        using HttpClient client = new(new Handler(async request =>
        {
            Assert.AreEqual("/internal/v1/inventory-settings/audit", request.RequestUri!.AbsolutePath);
            Assert.AreEqual(query, await request.Content!.ReadFromJsonAsync<OperationAuditQuery>(context.CancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(expected) };
        })) { BaseAddress = new Uri("http://security/") };
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Services:Security:Url"] = "http://security" }).Build();
        AuditFeedReader reader = new(null!, null!, null!, null!, null!, new ClientFactory(client));
        Assert.AreEqual(expected.Source, (await reader.QueryAsync(new ClaimsPrincipal(), expected.Source, query, context.CancellationToken)).Source);
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
