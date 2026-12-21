using Microsoft.Extensions.DependencyInjection;

namespace Vigiloom.Infrastructure.Clients.Overview;

public static class OverviewClients
{
    public static void AddOverviewClients(this IServiceCollection services)
    {
        services.AddPlatformClient<RemoteResourceNames>("Resources", 3);
        services.AddPlatformClient<PublicObservationClient>("Observability");
        services.AddPlatformClient<SourceDirectory>("Observability");
        services.AddScoped<WorkspaceOverviewReader>();
        services.AddScoped<WorkspaceAlertHistory>();
    }
}
