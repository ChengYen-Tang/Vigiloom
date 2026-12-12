using Vigiloom.Infrastructure.Work;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Reuses existing service handlers while event and Job transport remain separate.</summary>
public sealed class EventWorkAdapter<THandler>(THandler handler) : IServiceEventHandler where THandler : IServiceWorkHandler
{
    public async Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken) =>
        await handler.ExecuteAsync(new ServiceWork(message.Kind, message.Payload, message.Id.ToString("D")), cancellationToken);
}
