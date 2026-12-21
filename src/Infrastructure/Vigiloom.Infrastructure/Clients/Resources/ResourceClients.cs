using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;

namespace Vigiloom.Infrastructure.Clients.Resources;

public static class ResourceClients
{
    public static void AddResourceClients(this IServiceCollection services)
    {
        services.AddPlatformClient<RemoteDeviceManagement>("Resources");
        services.AddPlatformClient<RemoteGroupManagement>("Resources");
        services.AddPlatformClient<RemoteServiceMembership>("Resources");
        services.AddScoped<IDeviceManagement>(provider => provider.GetRequiredService<RemoteDeviceManagement>());
        services.AddScoped<IGroupManagement>(provider => provider.GetRequiredService<RemoteGroupManagement>());
        services.AddScoped<IServiceMembership>(provider => provider.GetRequiredService<RemoteServiceMembership>());
    }
}
