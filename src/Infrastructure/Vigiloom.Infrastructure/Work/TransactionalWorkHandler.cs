using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Vigiloom.Infrastructure.Work;

/// <summary>Commits a service's SQL effect and durable delivery receipt together.</summary>
public sealed class TransactionalWorkHandler(
    string connectionString,
    Func<ServiceWork, SqlConnection, SqlTransaction, CancellationToken, Task<string?>> execute) : IServiceWorkHandler
{
    public async Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(work.DeliveryId, out Guid id) || id.Version != 7)
            throw new ArgumentException("A UUID v7 delivery ID is required.", nameof(work));
        byte[] hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { work.Kind, work.Payload }));
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            // Reserve the individual message key before running any work. Its receipt stays uncommitted
            // until the work succeeds, so unrelated deliveries can use other keys in the same index.
            await using SqlCommand reserve = new("""
                INSERT INTO scheduling.WorkReceipts (MessageId, PayloadHash, Result, CompletedAt)
                VALUES (@id, @hash, NULL, SYSDATETIMEOFFSET());
                """, connection, transaction);
            reserve.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            reserve.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
            await reserve.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException duplicate) when (duplicate.Number is 2601 or 2627)
        {
            // A conflicting insert cannot finish until its owner commits or rolls back.
            if (transaction.Connection is not null) await transaction.RollbackAsync(cancellationToken);
            await using SqlCommand lookup = new("SELECT PayloadHash, Result FROM scheduling.WorkReceipts WHERE MessageId = @id", connection);
            lookup.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            await using SqlDataReader reader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw;
            if (!CryptographicOperations.FixedTimeEquals((byte[])reader[0], hash))
                throw new InvalidOperationException("The delivery ID is already associated with different work.");
            return reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        string? result = await execute(work, connection, transaction, cancellationToken);
        await using (SqlCommand complete = new("""
            UPDATE scheduling.WorkReceipts SET Result = @result, CompletedAt = SYSDATETIMEOFFSET() WHERE MessageId = @id;
            SELECT @@ROWCOUNT;
            """, connection, transaction))
        {
            complete.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            complete.Parameters.Add("@result", SqlDbType.NVarChar, -1).Value = (object?)result ?? DBNull.Value;
            if ((int)(await complete.ExecuteScalarAsync(cancellationToken))! != 1)
                throw new InvalidOperationException("The work receipt could not be completed.");
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
