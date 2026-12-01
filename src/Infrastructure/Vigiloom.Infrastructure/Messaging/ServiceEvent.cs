namespace Vigiloom.Infrastructure.Messaging;

/// <summary>An event identifier remains unchanged when delivery is retried.</summary>
public sealed record ServiceEvent(Guid Id, string Kind, string Payload);

/// <summary>A service handles an event independently of other subscribers.</summary>
public interface IServiceEventHandler
{
    Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken);
}

/// <summary>One durable queue per subscribing service; its instances share the queue.</summary>
public sealed record EventSubscription(string Queue, IReadOnlyList<string> Kinds);
