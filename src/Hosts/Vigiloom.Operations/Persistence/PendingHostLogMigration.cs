using System.Text.Json;
using Microsoft.Data.SqlClient;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;

namespace Vigiloom.Operations.Persistence;

internal static class PendingHostLogMigration
{
    internal static async Task CopyAsync(SqlConnection source, SqlConnection target, SqlTransaction transaction, string queue, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        await using SqlCommand command = new("""
            SELECT MessageId, MessageType, Payload, State FROM scheduling.Outbox
            WHERE (MessageType IN (@sigma, @ioc) AND State IN (0, 1)) OR MessageType = @temporal
            ORDER BY RowId
            """, source);
        command.Parameters.AddWithValue("@sigma", HostLogDispatch.MessageType);
        command.Parameters.AddWithValue("@ioc", HostLogDispatch.IocMessageType);
        command.Parameters.AddWithValue("@temporal", TemporalOutboxHandler.Type);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(token);
        OutboxWriter writer = new([new MigrationHandler()]);
        while (await reader.ReadAsync(token))
        {
            Guid deliveryId = reader.GetGuid(0);
            string type = reader.GetString(1);
            string payload = reader.GetString(2);
            int state = reader.GetInt32(3);
            TemporalWorkRequest? temporal = type == TemporalOutboxHandler.Type ? JsonSerializer.Deserialize<TemporalWorkRequest>(payload) : null;
            string kind = temporal?.Work.Kind ?? type;
            if (kind is not (HostLogDispatch.MessageType or HostLogDispatch.IocMessageType or HostLogDispatch.CombinedMessageType)) continue;
            HostLogDispatch dispatch = JsonSerializer.Deserialize<HostLogDispatch>(temporal?.Work.Payload ?? payload)
                ?? throw new InvalidOperationException("The pending host log delivery is empty.");
            foreach (Guid messageId in dispatch.MessageIds.Distinct())
            {
                await using SqlCommand reference = new("INSERT INTO logs.HostLogSecurityReferences (DeliveryId, AgentId, MessageId) SELECT @delivery, @agent, @message WHERE EXISTS (SELECT 1 FROM logs.HostLogs WHERE AgentId = @agent AND MessageId = @message)", target, transaction);
                reference.Parameters.AddWithValue("@delivery", deliveryId);
                reference.Parameters.AddWithValue("@agent", dispatch.AgentId);
                reference.Parameters.AddWithValue("@message", messageId);
                await reference.ExecuteNonQueryAsync(token);
            }
            if (state is 0 or 1)
            {
                TemporalWorkRequest work = temporal ?? new TemporalWorkRequest(queue, new ServiceWork(kind, payload));
                await writer.WriteAsync(new(deliveryId, TemporalOutboxHandler.Type, JsonSerializer.Serialize(work)), target, transaction, token);
            }
        }
    }

    private sealed class MigrationHandler : IOutboxHandler
    {
        public string MessageType => TemporalOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
