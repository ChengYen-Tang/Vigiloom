using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;

namespace Vigiloom.Infrastructure.Messaging;

public static class EventRegistration
{
    public static IServiceCollection AddVigiloomEvents(this IServiceCollection services, EventTopology topology)
    {
        services.AddSingleton(topology);
        services.TryAddSingleton<RabbitConnection>();
        services.TryAddSingleton<RabbitEventPublisher>();
        services.TryAddScoped<OutboxWriter>();
        services.TryAddScoped<EventOutbox>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, EventOutboxHandler>());
        return services;
    }

    public static IServiceCollection AddVigiloomEventReceiver<THandler>(this IServiceCollection services, EventSubscription subscription)
        where THandler : class, IServiceEventHandler
    {
        services.AddScoped<IServiceEventHandler, THandler>();
        services.AddHostedService(provider => new RabbitEventReceiver(provider.GetRequiredService<RabbitConnection>(),
            provider.GetRequiredService<EventTopology>(), subscription, provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<RabbitEventReceiver>>()));
        return services;
    }

    public static IServiceCollection AddVigiloomEventWorkReceiver<THandler>(this IServiceCollection services, EventSubscription subscription)
        where THandler : class, IServiceWorkHandler
    {
        services.AddScoped<THandler>();
        return services.AddVigiloomEventReceiver<EventWorkAdapter<THandler>>(subscription);
    }
}
