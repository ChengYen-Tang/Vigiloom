using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Management;

public static class ManagementClients
{
    public static void AddManagementClients(this IServiceCollection services)
    {
        services.AddPlatformClient<RemoteApplicationManagement>("Resources");
        services.AddPlatformClient<ApplicationRegistrationClient>("Resources");
        services.AddPlatformClient<CollectorManagement>("Observability");
        services.AddPlatformClient<HealthAdmin>("Observability");
        services.AddPlatformClient<InstanceManagement>("Observability");
        services.AddPlatformClient<ReceptionManagement>("Observability");
        services.AddPlatformClient<RemoteDeploymentLinks>("Resources");
        services.AddPlatformClient<TelemetryRetentionAccess>("Observability");
        services.AddScoped<IApplicationManagement>(provider => provider.GetRequiredService<RemoteApplicationManagement>());
        services.AddScoped<IDeploymentLinks>(provider => provider.GetRequiredService<RemoteDeploymentLinks>());
    }
}
