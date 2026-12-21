using Vigiloom.Infrastructure.Clients.Platform;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteLineTests(TestContext context)
{
    [TestMethod]
    public async Task PreservesAdministratorSettings()
    {
        Guid actor = Guid.CreateVersion7();
        using HttpClient client = new(new Handler(actor)) { BaseAddress = new Uri("http://operations/") };
        RemoteLine remote = new(client);
        LineChannelView view = await remote.GetAsync(context.CancellationToken);
        Assert.IsTrue(view.Enabled);
        Assert.AreEqual(10, view.AggregationSeconds);
        Assert.IsTrue(await remote.SaveAsync(new(true, "token", "secret", 15), actor, context.CancellationToken));
    }

    [TestMethod]
    public async Task RemoteSettingsDoNotRequireLocalOperationsServices()
    {
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Services:Operations:Url"] = "http://operations" }).Build();
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(config);
        services.AddHttpClient<RemoteLine>(client => client.BaseAddress = new Uri("http://operations/"))
            .ConfigurePrimaryHttpMessageHandler(() => new Handler(Guid.Empty));
        services.AddScoped<LineManagement>();
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        LineChannelView view = await scope.ServiceProvider.GetRequiredService<LineManagement>().GetAsync(context.CancellationToken);
        Assert.IsTrue(view.Enabled);
    }

    private sealed class Handler(Guid actor) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new LineChannelInfo(true, true, true, [], 10)) };
            if (request.Method == HttpMethod.Put)
            {
                LineChannelChange? input = await request.Content!.ReadFromJsonAsync<LineChannelChange>(token);
                Assert.IsNotNull(input);
                Assert.AreEqual(actor, input.ActorId);
                Assert.AreEqual(15, input.AggregationSeconds);
                return new(HttpStatusCode.NoContent);
            }
            throw new InvalidOperationException("Unexpected LINE request.");
        }
    }
}
