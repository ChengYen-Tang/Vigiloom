using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Network.Application;

/// <summary>Records the transition delivery in the same transaction as the Ping state.</summary>
public sealed class EventPingTransitionSink(OutboxWriter outbox) : IPingTransitionSink
{
    public Task RecordAsync(PingTransition transition, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        if (connection is not SqlConnection sql || transaction is not SqlTransaction sqlTransaction)
            throw new InvalidOperationException("A SQL Server transaction is required.");
        var delivery = new PingTransitionDelivery(transition, transition.PreviousTransitionGeneration);
        var work = new ServiceWork(PingTransitionDelivery.Kind, JsonSerializer.Serialize(delivery));
        return outbox.WriteAsync(EventOutbox.Wrap(Guid.CreateVersion7(), work.Kind, work.Payload), sql, sqlTransaction, token);
    }
}
