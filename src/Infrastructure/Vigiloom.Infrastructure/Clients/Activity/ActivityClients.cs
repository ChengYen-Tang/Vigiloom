using Microsoft.Extensions.DependencyInjection;

namespace Vigiloom.Infrastructure.Clients.Activity;

public static class ActivityClients
{
    public static void AddActivityClients(this IServiceCollection services)
    {
        services.AddPlatformClient<RemoteTimelineReader>("Operations");
        services.AddPlatformClient<HostLogEvidenceReader>("Operations");
        services.AddPlatformClient<RemoteAuditQuery>("Operations");
        services.AddScoped<EventTimelineReader>();
        services.AddScoped<EventTimelineAudit>();
        services.AddScoped<AuditQueryReader>();
    }
}
