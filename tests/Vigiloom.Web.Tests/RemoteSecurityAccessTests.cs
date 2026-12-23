using Vigiloom.Infrastructure.Clients.Security;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Web.HostMonitoring;
using Vigiloom.Web.AgentVersions;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteSecurityAccessTests
{
    [TestMethod]
    public async Task RemoteQueriesDoNotRequireLocalSecurityServices()
    {
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Services:Security:Url"] = "http://security", ["Services:Security:IntelligenceEnabled"] = "true" }).Build();
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(config);
        services.AddHttpClient("security", client => client.BaseAddress = new Uri("http://security/"))
            .ConfigurePrimaryHttpMessageHandler(() => new BadRequestHandler());
        services.AddScoped<DetectionAccess>();
        services.AddScoped<InventoryAccess>();
        services.AddScoped<VulnerabilityAccess>();
        services.AddScoped<IntegrityAccess>();
        services.AddScoped<IntegritySettingsAccess>();
        services.AddScoped<InventorySettingsAccess>();
        services.AddScoped<BaselineAccess>();
        services.AddScoped<IntelligenceStatusAccess>();
        services.AddScoped<IntelligencePublicationAccess>();
        services.AddScoped<IntelligenceImportAccess>();
        services.AddScoped<IntelligenceSettingsAccess>();
        services.AddScoped<SigmaEvidenceAccess>();
        services.AddScoped<SigmaRuleAccess>();
        services.AddScoped<CustomBaselineAccess>();
        services.AddScoped<YaraScanAccess>();
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        Guid id = Guid.CreateVersion7();
        DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(-1);
        DateTimeOffset end = DateTimeOffset.UtcNow;
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<DetectionAccess>().GetEventsAsync(id, start, end, null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<InventoryAccess>().GetAsync(id, null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<VulnerabilityAccess>().GetCurrentAsync(id, 1, null, null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<IntegrityAccess>().GetAsync(id, null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => scope.ServiceProvider.GetRequiredService<IntegritySettingsAccess>().ListAsync(id, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => scope.ServiceProvider.GetRequiredService<InventorySettingsAccess>().GetAsync(id, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => scope.ServiceProvider.GetRequiredService<BaselineAccess>().GetAsync(id, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<IntelligenceStatusAccess>().GetSourcesAsync(1, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<IntelligencePublicationAccess>().ActivateAsync(id, id, null, "", false, id, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => scope.ServiceProvider.GetRequiredService<IntelligenceImportAccess>().ImportAsync(id, new MemoryStream(), id, CancellationToken.None));
        Assert.IsNotNull(scope.ServiceProvider.GetRequiredService<IntelligenceSettingsAccess>());
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => scope.ServiceProvider.GetRequiredService<SigmaEvidenceAccess>().GetAsync(id, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<SigmaRuleAccess>().GetAsync(null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => scope.ServiceProvider.GetRequiredService<CustomBaselineAccess>().ReadAsync(id, id, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<YaraScanAccess>().ListAsync(id, CancellationToken.None));
    }

    private sealed class BadRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
    }
}
