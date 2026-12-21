using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.SpeedTests;

namespace Vigiloom.Infrastructure.Clients.Network;

public static class NetworkClients
{
    public static void AddNetworkClients(this IServiceCollection services)
    {
        services.AddPlatformClient<RemotePingAdministration>("Network");
        services.AddPlatformClient<RemotePingHistory>("Network");
        services.AddPlatformClient<RemotePingStatusReader>("Network");
        services.AddPlatformClient<RemoteSpeedAdministration>("Network");
        services.AddPlatformClient<RemoteSpeedHistory>("Network");
        services.AddScoped<IPingSettings>(provider => provider.GetRequiredService<RemotePingAdministration>());
        services.AddScoped<IPingRetentionSettings>(provider => provider.GetRequiredService<RemotePingAdministration>());
        services.AddScoped<IPingStatusReader>(provider => provider.GetRequiredService<RemotePingStatusReader>());
        services.AddScoped<ISpeedSettings>(provider => provider.GetRequiredService<RemoteSpeedAdministration>());
        services.AddScoped<ISpeedRetentionSettings>(provider => provider.GetRequiredService<RemoteSpeedAdministration>());
        services.AddScoped<ISpeedCancellation>(provider => provider.GetRequiredService<RemoteSpeedAdministration>());
    }
}
