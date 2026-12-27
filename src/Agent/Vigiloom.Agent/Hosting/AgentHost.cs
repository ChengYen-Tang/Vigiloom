using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Hosting.Metrics;
using Vigiloom.Agent.Hosting.Logs;
using Vigiloom.Agent.Hosting.Inventory;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Updates;
using Vigiloom.Agent.Core.Security;

namespace Vigiloom.Agent.Hosting;

/// <summary>Composition root for the Agent host.</summary>
public static class AgentHost
{
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
        // The Agent collects its own journal. Routine HTTP logs can trigger another upload.
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.Services.AddWindowsService(options => options.ServiceName = "Vigiloom Agent");
        builder.Services.AddSystemd();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpClient<IdentityClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddTransient<AgentEnrollmentBootstrap>();
        builder.Services.AddHttpClient<AgentVersionClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentYaraClient>(client => { ConfigureClient(client); client.MaxResponseContentBufferSize = 512 * 1024; }).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentHeartbeatClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentBatchClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentSettingsClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentQueueCapacityClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentMetricSettingsClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentInventorySettingsClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentLogSettingsClient>(client => { ConfigureClient(client); client.MaxResponseContentBufferSize = 512 * 1024; }).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentIntegritySettingsClient>(client => { ConfigureClient(client); client.MaxResponseContentBufferSize = 2 * 1024 * 1024; }).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<AgentBaselineSettingsClient>(client => { ConfigureClient(client); client.MaxResponseContentBufferSize = 2 * 1024 * 1024; }).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<InventoryStatusClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddHttpClient<Vigiloom.Agent.Core.Integrity.IntegrityStatusClient>(ConfigureClient).ConfigurePrimaryHttpMessageHandler(CreateHandler);
        builder.Services.AddSingleton<AgentSettingsRuntime>();
        builder.Services.AddSingleton<AgentQueueCapacityRuntime>();
        builder.Services.AddSingleton<AgentMetricSettingsRuntime>();
        builder.Services.AddSingleton<InventorySettingsRuntime>();
        builder.Services.AddSingleton<SamplingBudgetCoordinator>();
        builder.Services.AddSingleton<AgentLogSettingsRuntime>();
        builder.Services.AddSingleton<Vigiloom.Agent.Hosting.Integrity.AgentIntegritySettingsRuntime>();
        builder.Services.AddSingleton<Vigiloom.Agent.Hosting.Baseline.AgentBaselineSettingsRuntime>();
        builder.Services.AddSingleton<AgentLogStatusRuntime>();
        builder.Services.AddSingleton<AgentModuleFailures>();
        builder.Services.AddSingleton<AgentWorkNotifications>();
        builder.Services.AddSingleton<AgentHeartbeatConnection>();
        builder.Services.AddSingleton<IAgentHeartbeatTransport>(provider => provider.GetRequiredService<AgentHeartbeatConnection>());
        builder.Services.AddHostedService<AgentEnrollmentWorker>();
        builder.Services.AddHostedService<AgentConnectionWorker>();
        builder.Services.AddHostedService<AgentSettingsWorker>();
        builder.Services.AddHostedService<AgentUpdateWorker>();
        builder.Services.AddHostedService<YaraScanWorker>();
        builder.Services.AddHostedService<HeartbeatWorker>();
        builder.Services.AddHostedService<BatchWorker>();
        // Stop the producer before the sender during default sequential shutdown.
        builder.Services.AddHostedService<MetricWorker>();
        builder.Services.AddHostedService<VirtualMachineWorker>();
        builder.Services.AddHostedService<LogWorker>();
        builder.Services.AddHostedService<InventoryWorker>();
        builder.Services.AddHostedService<Vigiloom.Agent.Hosting.Integrity.IntegrityWorker>();
        builder.Services.AddHostedService<Vigiloom.Agent.Hosting.Baseline.BaselineWorker>();
        return builder;
    }

    private static void ConfigureClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = 64 * 1024;
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        SslOptions = new() { RemoteCertificateValidationCallback = Vigiloom.BuildingBlocks.Networking.ServerConnection.AcceptCertificate },
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10)
    };
}
