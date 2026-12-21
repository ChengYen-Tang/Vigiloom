using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Infrastructure.Clients.Packages;

public static class PackagesClients
{
    public static void AddPackagesClients(this IServiceCollection services)
    {
        services.AddPlatformClient<RemoteAgentPackageLibrary>("Resources", 100);
        services.AddPlatformClient<RemoteAgentPackageQuery>("Resources");
        services.AddPlatformClient<RemoteAgentReleases>("Resources");
        services.AddPlatformClient<RemoteAgentAssignments>("Resources");
        services.AddPlatformClient<RemoteAgentOwnership>("Resources");
        services.AddScoped<IAgentPackageLibrary>(provider => provider.GetRequiredService<RemoteAgentPackageLibrary>());
        services.AddScoped<IAgentPackageQuery>(provider => provider.GetRequiredService<RemoteAgentPackageQuery>());
        services.AddScoped<IAgentAssignments>(provider => provider.GetRequiredService<RemoteAgentAssignments>());
        services.AddScoped<IDeviceInventoryAgent>(provider => provider.GetRequiredService<RemoteAgentOwnership>());
        services.AddScoped<IAgentOwnerResolver>(provider => provider.GetRequiredService<RemoteAgentOwnership>());
    }
}
