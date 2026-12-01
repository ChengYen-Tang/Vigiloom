using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Vigiloom.Infrastructure.Messaging;

public static class EventRegistration
{
    public static IServiceCollection AddVigiloomEvents(this IServiceCollection services, EventTopology topology)
    {
        services.AddSingleton(topology);
        services.TryAddSingleton<RabbitConnection>();
        services.TryAddSingleton<RabbitEventPublisher>();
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
}
