using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Notifications;

namespace Vigiloom.Infrastructure.Clients.Platform;

public static class PlatformServiceClients
{
    public static void AddPlatformClients(this IServiceCollection services)
    {
        services.AddPlatformClient<AuditRetentionAccess>("Operations");
        services.AddPlatformClient<RemoteLine>("Operations");
        services.AddPlatformClient<RemoteNotificationReader>("Operations");
        services.AddPlatformClient<LogQuotaReader>("Operations");
        services.AddPlatformClient<TraceQuotaAccess>("Observability");
        services.AddPlatformClient<RemoteAgentReceiver>("HostMonitoring");
        services.AddPlatformClient<RemoteJobOverview>("Operations");
        services.AddScoped<LineManagement>();
        services.AddScoped<INotificationReader, OperationsNotificationReader>();
        services.AddScoped<PlatformStatus>();
        services.AddScoped<JobOverview>();
        services.AddScoped<IAgentReceiverMonitoring>(provider => provider.GetRequiredService<RemoteAgentReceiver>());
    }
}
