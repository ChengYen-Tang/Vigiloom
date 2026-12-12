using Microsoft.Data.SqlClient;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;

namespace Vigiloom.Observability.Tests.Fixtures;

internal sealed class NoopTemporalOutboxHandler : IOutboxHandler
{
    public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
    public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) => Task.CompletedTask;
}
