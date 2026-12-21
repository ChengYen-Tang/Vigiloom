using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Vigiloom.Infrastructure.Telemetry;

namespace Vigiloom.Infrastructure.Messaging;

// Invalidation only. No resource identifiers, credentials, telemetry or form values.
[Flags]
public enum ChangeArea
{
    None = 0, Ping = 1, Speed = 2, Host = 4, Application = 8, Events = 16,
    Resources = 32, Settings = 64, PingSettings = 128, SpeedSettings = 256, AgentSettings = 512, HostLogs = 1024
}

public sealed class ChangeSignals
{
    private int pending;
    public event Action<ChangeArea>? Received;
    public void Mark(ChangeArea area) => Interlocked.Or(ref pending, (int)area);
    internal ChangeArea Take() => (ChangeArea)Interlocked.Exchange(ref pending, 0);
    internal void Deliver(ChangeArea area) => Received?.Invoke(area);
}

public static class ChangeSignalRegistration
{
    public static void UseApiChangeSignals(this IApplicationBuilder app) =>
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            await next(context);
            HttpRequest request = context.Request;
            if (context.Response.StatusCode is < 200 or >= 300 ||
                request.Method is not ("PUT" or "PATCH" or "DELETE" or "POST") ||
                !request.Path.StartsWithSegments("/api/v1", out PathString api) ||
                !api.HasValue || api.StartsWithSegments("/agent") || api.Value!.EndsWith("/preview", StringComparison.OrdinalIgnoreCase)) return;
            ChangeArea area = api.Value.ToLowerInvariant().Split('/') switch
            {
                ["", "settings", "ping", ..] => ChangeArea.PingSettings,
                ["", "settings", "speed-tests" or "speed-retention", ..] => ChangeArea.SpeedSettings,
                ["", "agent-management" or "agents" or "agent-packages", ..] => ChangeArea.AgentSettings,
                ["", "devices" or "groups" or "service-instances" or "service-health", ..] => ChangeArea.Resources,
                ["", "service-discovery", "services" or "sources", ..] => ChangeArea.Resources,
                ["", "admin", "publications", ..] => ChangeArea.Resources,
                ["", "health-reports", ..] => ChangeArea.Application,
                ["", "settings" or "admin" or "log-quota" or "trace-quota" or "accounts", ..] => ChangeArea.Settings,
                _ => ChangeArea.None
            };
            if (area != ChangeArea.None) context.RequestServices.GetRequiredService<ChangeSignals>().Mark(area);
        });

    public static void AddChangeSignals(this IServiceCollection services, IConfiguration config, bool listen = false)
    {
        if (config.GetConnectionString("Garnet") is { Length: > 0 } address)
        {
            services.TryAddSingleton<IConnectionMultiplexer>(_ =>
            {
                ConfigurationOptions options = ConfigurationOptions.Parse(address);
                options.AbortOnConnectFail = false;
                return ConnectionMultiplexer.Connect(options);
            });
            services.AddHealthChecks().AddCheck<DependencyReadiness.Cache>("garnet",
                HealthStatus.Degraded, timeout: DependencyReadiness.Timeout);
        }
        services.AddSingleton<ChangeSignals>();
        services.AddHostedService(provider => new Relay(provider.GetRequiredService<ChangeSignals>(),
            provider, listen, provider.GetRequiredService<ILogger<Relay>>()));
    }

    // A burst of samples costs one bit per category, independent of the number of devices.
    private sealed class Relay(ChangeSignals signals, IServiceProvider services, bool listen, ILogger<Relay> logger) : BackgroundService
    {
        private static readonly RedisChannel Topic = RedisChannel.Literal("vigiloom:changes:v1");

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            ISubscriber? bus = services.GetService<IConnectionMultiplexer>()?.GetSubscriber();
            bool subscribed = false;
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
            while (!stoppingToken.IsCancellationRequested)
            {
                ChangeArea changes = signals.Take();
                try
                {
                    if (listen && bus is not null && !subscribed)
                    {
                        await bus.SubscribeAsync(Topic, Receive);
                        subscribed = true;
                    }
                    if (changes != ChangeArea.None)
                    {
                        if (bus is null) signals.Deliver(changes);
                        else await bus.PublishAsync(Topic, (int)changes);
                    }
                }
                catch (RedisException exception)
                {
                    signals.Mark(changes);
                    if (listen) signals.Deliver(changes);
                    logger.LogWarning("Live changes unavailable ({Reason}). Retrying.", exception.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                }
                await timer.WaitForNextTickAsync(stoppingToken);
            }
        }

        private void Receive(RedisChannel _, RedisValue value)
        {
            if (value.TryParse(out int mask)) signals.Deliver((ChangeArea)mask);
        }
    }
}
