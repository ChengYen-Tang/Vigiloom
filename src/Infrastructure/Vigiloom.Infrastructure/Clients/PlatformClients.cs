using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Vigiloom.Infrastructure.Clients;

internal static class PlatformClients
{
    internal static void AddPlatformClient<T>(this IServiceCollection services, string service, int timeoutSeconds = 30) where T : class =>
        services.AddHttpClient<T>((provider, client) =>
        {
            string? url = provider.GetRequiredService<IConfiguration>()[$"Services:{service}:Url"];
            if (!string.IsNullOrWhiteSpace(url)) client.BaseAddress = new Uri(url.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
          .AddServiceDiscovery();
}
