using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Infrastructure.Clients.HostMonitoring;

public static class HostMonitoringClients
{
    public static void AddHostMonitoringClients(this IServiceCollection services)
    {
        services.AddPlatformClient<RemoteEsxi>("HostMonitoring");
        services.AddScoped<IEsxiMonitoring>(provider => provider.GetRequiredService<RemoteEsxi>());
        services.AddPlatformClient<RemoteAgentSettings>("HostMonitoring");
        services.AddPlatformClient<RemoteAgentStatus>("HostMonitoring");
        services.AddPlatformClient<RemoteHostLogs>("Operations");
        services.AddPlatformClient<RemoteHostLogSettings>("HostMonitoring");
        services.AddPlatformClient<RemoteHostMetrics>("HostMonitoring");
        services.AddPlatformClient<RemoteHostThresholds>("HostMonitoring");
        services.AddPlatformClient<RemoteInboxSettings>("HostMonitoring");
        services.AddPlatformClient<RemoteInventoryStatus>("HostMonitoring");
        services.AddScoped<IAgentSettings>(provider => provider.GetRequiredService<RemoteAgentSettings>());
        services.AddScoped<IAgentQueueCapacitySettings>(provider => provider.GetRequiredService<RemoteAgentSettings>());
        services.AddScoped<IAgentMetricSettings>(provider => provider.GetRequiredService<RemoteAgentSettings>());
        services.AddScoped<IAgentStatusReader>(provider => provider.GetRequiredService<RemoteAgentStatus>());
        services.AddScoped<Vigiloom.Contracts.Agent.Diagnostics.IWatchdogReader>(provider => provider.GetRequiredService<RemoteAgentStatus>());
        services.AddScoped<IVirtualMachineReader>(provider => provider.GetRequiredService<RemoteAgentStatus>());
        services.AddScoped<IAgentOverviewReader>(provider => provider.GetRequiredService<RemoteAgentStatus>());
        services.AddScoped<IHostLogMonitoring>(provider => provider.GetRequiredService<RemoteAgentStatus>());
        services.AddScoped<IAgentQueueCapacityStatusReader>(provider => provider.GetRequiredService<RemoteAgentStatus>());
        services.AddScoped<IAgentSettingsStatusReader>(provider => provider.GetRequiredService<RemoteAgentStatus>());
        services.AddScoped<IHostLogHistory>(provider => provider.GetRequiredService<RemoteHostLogs>());
        services.AddScoped<IHostLogConfiguration>(provider => provider.GetRequiredService<RemoteHostLogSettings>());
        services.AddScoped<IHostMetricHistory>(provider => provider.GetRequiredService<RemoteHostMetrics>());
        services.AddScoped<IHostMetricThresholds>(provider => provider.GetRequiredService<RemoteHostThresholds>());
        services.AddScoped<IAgentInboxSettings>(provider => provider.GetRequiredService<RemoteInboxSettings>());
        services.AddScoped<IAgentReplayPolicy>(provider => provider.GetRequiredService<RemoteInboxSettings>());
    }
}
