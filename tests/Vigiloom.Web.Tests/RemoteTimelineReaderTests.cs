using Vigiloom.Infrastructure.Clients.Activity;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;
using Vigiloom.Web.Events;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteTimelineReaderTests(TestContext context)
{
    [TestMethod]
    public async Task QueryAndAuditUseOperationsContracts()
    {
        Guid group = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        EventTimelineQuery query = new(now.AddHours(-1), now, group, "host-log", 2);
        Guid actor = Guid.CreateVersion7();
        using HttpClient client = new(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Dictionary<string, Microsoft.Extensions.Primitives.StringValues> args = QueryHelpers.ParseQuery(request.RequestUri!.Query);
                Assert.AreEqual(group.ToString("D"), args["groupId"].ToString());
                Assert.AreEqual("host-log", args["source"].ToString());
                Assert.AreEqual("2", args["page"].ToString());
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new EventTimelinePage([], 2, false, false)) };
            }
            Assert.AreEqual("/internal/v1/audit/event-access", request.RequestUri!.AbsolutePath);
            OperationAudit? entry = await request.Content!.ReadFromJsonAsync<OperationAudit>(context.CancellationToken);
            Assert.IsNotNull(entry);
            Assert.AreEqual(actor, entry.ActorId);
            Assert.IsInstanceOfType<EventTimelineAccessed>(entry.Details);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        })) { BaseAddress = new Uri("http://operations/") };
        RemoteTimelineReader reader = new(client);
        Assert.AreEqual(2, (await new EventTimelineReader(reader).GetAsync(query, context.CancellationToken)).Page);
        await new EventTimelineAudit(reader, TimeProvider.System).RecordAsync(actor, query, 0, false, context.CancellationToken);
    }

    [TestMethod]
    public async Task SecurityCountFallsBackToFirstPageOnOlderOperations()
    {
        using HttpClient client = new(new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/internal/v1/events/security-count")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Assert.AreEqual("/internal/v1/events", request.RequestUri.AbsolutePath);
            Dictionary<string, Microsoft.Extensions.Primitives.StringValues> args = QueryHelpers.ParseQuery(request.RequestUri.Query);
            Assert.AreEqual("true", args["securityOnly"].ToString());
            Assert.AreEqual("true", args["excludeSelf"].ToString());
            Assert.AreEqual("1", args["page"].ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new EventTimelinePage([], 1, true, false)) });
        })) { BaseAddress = new Uri("http://operations/") };
        DateTimeOffset until = DateTimeOffset.UtcNow;
        EventTimelineReader reader = new(new(client));
        Assert.AreEqual(51, await reader.GetSecurityCountAsync(until.AddDays(-1), until, null, context.CancellationToken));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
