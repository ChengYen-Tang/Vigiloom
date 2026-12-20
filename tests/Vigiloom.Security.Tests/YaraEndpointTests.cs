using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Security.Application.Detection;

namespace Vigiloom.Security.Tests;

[TestClass]
public sealed class YaraEndpointTests
{
    [TestMethod]
    public async Task LibraryBindsAsAServiceAndRemainsInternal()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.AddHttpClient<ResourceDevices>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<YaraScans>();
        builder.Services.AddScoped<YaraLibrary>();
        await using WebApplication app = builder.Build();
        app.MapPublicYara();
        string?[] routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText).ToArray();
        Assert.Contains("/internal/v1/yara-scans/rules", routes);
        Assert.DoesNotContain(path => path is not null && path.StartsWith("/api/", StringComparison.Ordinal) &&
            path.Contains("/rules", StringComparison.Ordinal), routes);
    }
}
