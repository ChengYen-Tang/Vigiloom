using Microsoft.Extensions.DependencyInjection;

namespace Vigiloom.Infrastructure.Clients.Applications;

public static class ApplicationsClients
{
    public static void AddApplicationsClients(this IServiceCollection services)
    {
        services.AddPlatformClient<ServiceQueries>("Observability");
        services.AddPlatformClient<RemotePublicationManagement>("Resources");
        services.AddScoped<PublicationPreviewReader>();
    }
}
