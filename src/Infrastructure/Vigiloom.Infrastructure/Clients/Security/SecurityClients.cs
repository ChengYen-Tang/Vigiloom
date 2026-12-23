using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Vigiloom.Infrastructure.Clients.Security;

public static class SecurityClients
{
    public static void AddSecurityClients(this IServiceCollection services)
    {
        services.AddHttpClient("yara-public", client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddHttpClient("security", (services, client) =>
        {
            string address = services.GetRequiredService<IConfiguration>()["Services:Security:Url"] ?? "http://vigiloom-security";
            client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }).AddServiceDiscovery();
        services.AddScoped<BaselineAccess>();
        services.AddScoped<CustomBaselineAccess>();
        services.AddScoped<DetectionAccess>();
        services.AddScoped<IntegrityAccess>();
        services.AddScoped<IntelligenceImportAccess>();
        services.AddScoped<IntelligencePublicationAccess>();
        services.AddScoped<IntelligenceSettingsAccess>();
        services.AddScoped<IntelligenceStatusAccess>();
        services.AddScoped<InventoryAccess>();
        services.AddScoped<SigmaEvidenceAccess>();
        services.AddScoped<SigmaRuleAccess>();
        services.AddScoped<VulnerabilityAccess>();
        services.AddScoped<YaraScanAccess>();
        services.AddScoped<InventorySettingsAccess>();
        services.AddScoped<IntegritySettingsAccess>();
    }
}
