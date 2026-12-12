using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Persists health notifications for delivery with the source state change.</summary>
public sealed class EventHealthTransitionSink(HttpClient resources, OutboxWriter outbox) : IHealthTransitionSink
{
    public async Task RecordAsync(HealthTransition transition, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        if (connection is not SqlConnection sql || transaction is not SqlTransaction sqlTransaction)
            throw new InvalidOperationException("A SQL Server transaction is required.");
        ResourceGroupSnapshot[] groups = await resources.GetFromJsonAsync<ResourceGroupSnapshot[]>(
            $"internal/v1/application-services/{transition.ServiceId:D}/groups", token)
            ?? throw new InvalidOperationException("The service group response was empty.");
        HealthTransitionDelivery delivery = new(transition, transition.PreviousTransitionGeneration, groups);
        ServiceWork work = new(HealthTransitionDelivery.Kind, JsonSerializer.Serialize(delivery));
        await outbox.WriteAsync(EventOutbox.Wrap(Guid.CreateVersion7(), work.Kind, work.Payload), sql, sqlTransaction, token);
    }
}
