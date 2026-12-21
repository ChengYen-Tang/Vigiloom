using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;

namespace Vigiloom.Infrastructure.Messaging;

public static class EventRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddVigiloomEvents(EventTopology topology)
        {
            services.AddSingleton(topology);
            services.TryAddSingleton<RabbitConnection>();
            services.AddHealthChecks().AddCheck<DependencyReadiness.Broker>("rabbitmq",
                HealthStatus.Degraded, timeout: DependencyReadiness.Timeout);
            services.TryAddSingleton<RabbitEventPublisher>();
            services.TryAddScoped<OutboxWriter>();
            services.TryAddScoped<EventOutbox>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, EventOutboxHandler>());
            return services;
        }

        public IServiceCollection AddVigiloomEventReceiver<THandler>(EventSubscription subscription, int consumerCount = 1)
            where THandler : class, IServiceEventHandler
        {
            services.AddScoped<IServiceEventHandler, THandler>();
            services.AddHostedService(provider => new RabbitEventReceiver(provider.GetRequiredService<RabbitConnection>(),
                provider.GetRequiredService<EventTopology>(), subscription, provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<ILogger<RabbitEventReceiver>>(), consumerCount));
            return services;
        }

        public IServiceCollection AddVigiloomEventWorkReceiver<THandler>(EventSubscription subscription, int consumerCount = 1)
            where THandler : class, IServiceWorkHandler
        {
            services.AddScoped<THandler>();
            return services.AddVigiloomEventReceiver<EventWorkAdapter<THandler>>(subscription, consumerCount);
        }
    }
}
