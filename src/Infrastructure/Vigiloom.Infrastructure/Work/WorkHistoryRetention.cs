using System.Data;
using Microsoft.Data.SqlClient;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Infrastructure.Work;

/// <summary>Removes expired terminal service dispatch records owned by one service.</summary>
public sealed class WorkHistoryRetention(string connectionString)
{
    private const string LegacyWorkType = "temporal.service-work";

    public async Task<string> DatabaseAsync(CancellationToken token)
    {
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT CONCAT(CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), '/', DB_NAME())";
        return (string)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<long> CountAsync(DateTimeOffset cutoff, CancellationToken token)
    {
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT_BIG(*) FROM scheduling.Outbox
            WHERE MessageType IN (@type, @eventType) AND ((State = 2 AND CompletedAt < @cutoff) OR
                (State = 3 AND COALESCE(LastAttemptAt, CreatedAt) < @cutoff));
            """;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 128).Value = LegacyWorkType;
        command.Parameters.Add("@eventType", SqlDbType.NVarChar, 128).Value = EventOutboxHandler.Type;
        command.Parameters.Add("@cutoff", SqlDbType.DateTimeOffset).Value = cutoff;
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<int> DeleteBatchAsync(DateTimeOffset cutoff, int batchSize, CancellationToken token)
    {
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            ;WITH expired AS (
                SELECT TOP (@batch) * FROM scheduling.Outbox
                WHERE MessageType IN (@type, @eventType) AND ((State = 2 AND CompletedAt < @cutoff) OR
                    (State = 3 AND COALESCE(LastAttemptAt, CreatedAt) < @cutoff))
                ORDER BY COALESCE(CompletedAt, LastAttemptAt, CreatedAt), RowId
            )
            DELETE FROM expired;
            """;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 128).Value = LegacyWorkType;
        command.Parameters.Add("@eventType", SqlDbType.NVarChar, 128).Value = EventOutboxHandler.Type;
        command.Parameters.Add("@cutoff", SqlDbType.DateTimeOffset).Value = cutoff;
        command.Parameters.Add("@batch", SqlDbType.Int).Value = batchSize;
        return await command.ExecuteNonQueryAsync(token);
    }
}
