using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TemplateApiBoundaryTests(TestContext context)
{
    [TestMethod]
    public Task TemplateEndpointsEnforceRoleAndAntiforgery() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var handler = new Resources();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services => services.AddHttpClient<RemotePublicationManagement>().ConfigurePrimaryHttpMessageHandler(() => handler));
        });
        using var anonymous = PingTestSite.Client(web);
        using var reader = PingTestSite.Client(web);
        using var admin = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(reader, "reader", token);
        await PingTestSite.LoginAsync(admin, "admin", token);
        const string url = "/api/v1/admin/publications/templates";
        using (var denied = await anonymous.GetAsync(url, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        using (var denied = await reader.GetAsync(url, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var list = await admin.GetAsync(url, token))
        {
            Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
            Assert.IsTrue(list.Headers.CacheControl?.NoStore);
            var page = await list.Content.ReadFromJsonAsync<PublicationTemplatePage>(cancellationToken: token);
            Assert.AreEqual(handler.Template.Id, Assert.ContainsSingle(page!.Items).Id);
        }
        using (var impact = await admin.GetAsync($"{url}/{handler.Template.Id:D}/impact", token))
        {
            Assert.AreEqual(HttpStatusCode.OK, impact.StatusCode);
            Assert.IsTrue(impact.Headers.CacheControl?.NoStore);
            Assert.AreEqual(1, (await impact.Content.ReadFromJsonAsync<PublicationImpact>(cancellationToken: token))!.Count);
        }
        var input = new CreatePublicationTemplate("New template", false, true);
        using (var denied = await reader.PostAsJsonAsync(url, input, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var missing = await admin.PostAsJsonAsync(url, input, token)) Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        var antiforgery = await admin.GetFromJsonAsync<JsonElement>("/api/v1/session/antiforgery", token);
        admin.DefaultRequestHeaders.Add("RequestVerificationToken", antiforgery.GetProperty("requestToken").GetString());
        using var created = await admin.PostAsJsonAsync(url, input, token);
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        Assert.AreEqual("New template", (await created.Content.ReadFromJsonAsync<PublicationTemplateItem>(cancellationToken: token))!.Name);
        Assert.IsTrue(handler.Actor.HasValue && handler.Actor.Value != Guid.Empty);
    }, context.CancellationToken);

    private sealed class Resources : HttpMessageHandler
    {
        public PublicationTemplateItem Template { get; } = new(Guid.CreateVersion7(), "Network", true, false, true, "version");
        public Guid? Actor { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/internal/v1/publication-management/templates")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PublicationTemplatePage([Template], 1, false)) };
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/internal/v1/publication-management/templates/{Template.Id:D}/impact")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new TemplateOperationResult<PublicationImpact>(TemplateOperationStatus.Success,
                    new(1, 1, 1, [new(Guid.CreateVersion7(), "Router", true)], "fingerprint", Template.Version))) };
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/internal/v1/publication-management/templates", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<PublicationManagementRequest<CreatePublicationTemplate>>(cancellationToken: token);
            Actor = body!.ActorId;
            var created = Template with { Id = Guid.CreateVersion7(), Name = body.Input.Name! };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new TemplateOperationResult<PublicationTemplateItem>(TemplateOperationStatus.Success, created)) };
        }
    }
}
