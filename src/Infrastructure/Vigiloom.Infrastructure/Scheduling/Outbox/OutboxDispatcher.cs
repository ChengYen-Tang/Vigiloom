using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Vigiloom.Infrastructure.Scheduling.Outbox;

/// <summary>Claims bounded work with expiring SQL leases and commits each local effect with its acknowledgement.</summary>
public sealed class OutboxDispatcher(string connectionString, IEnumerable<IOutboxHandler> handlers, ILogger<OutboxDispatcher> logger, TimeSpan? handlerTimeout = null)
{
    private static readonly TimeSpan DispatchBudget = TimeSpan.FromSeconds(30);
    private const int MaxAttempts = 10;
    private const int LeaseSeconds = 120;
    private readonly Dictionary<string, IOutboxHandler> handlersByType = handlers.ToDictionary(handler => handler.MessageType, StringComparer.Ordinal);

    [Queue("web")]
    public Task DispatchAsync(CancellationToken cancellationToken = default) => DispatchCoreAsync(null, cancellationToken);

    public Task DispatchMessageTypeAsync(string messageType, CancellationToken cancellationToken = default)
    {
        if (!handlersByType.ContainsKey(messageType))
            throw new ArgumentException("The message type must have a registered handler.", nameof(messageType));
        return DispatchCoreAsync(messageType, cancellationToken);
    }

    private async Task DispatchCoreAsync(string? messageType, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        string? pausedType = null;
        while (Stopwatch.GetElapsedTime(started) < DispatchBudget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid leaseId = Guid.CreateVersion7();
            (OutboxMessage Message, int PreviousAttempts)? claim = await ClaimAsync(leaseId, messageType, pausedType, cancellationToken);
            if (claim is null) return;
            OutboxMessage? message = claim.Value.Message;
            if (!handlersByType.TryGetValue(message.MessageType, out IOutboxHandler? handler))
            {
                await FailAsync(message.MessageId, leaseId, "unknown_type", terminal: true, keepRetrying: false, cancellationToken);
                continue;
            }
            if (claim.Value.PreviousAttempts >= MaxAttempts && !handler.KeepRetrying)
            {
                await FailAsync(message.MessageId, leaseId, "attempts_exhausted", terminal: true, keepRetrying: false, cancellationToken);
                continue;
            }
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(handlerTimeout ?? TimeSpan.FromSeconds(90));
            try
            {
                await ProcessAsync(message, leaseId, handler, timeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                await FailAsync(message.MessageId, leaseId, "handler_timeout", terminal: false, handler.KeepRetrying, cancellationToken);
            }
            catch (Exception exception) when (handler.KeepRetrying && handler.IsTransportUnavailable(exception))
            {
                // Keep the original queue position. The next worker tick retries the transport once.
                await FailAsync(message.MessageId, leaseId, "transport_unavailable", terminal: false, keepRetrying: true, cancellationToken);
                if (messageType is not null || handlersByType.Count == 1) return;
                pausedType = message.MessageType;
            }
            catch (Exception exception)
            {
                // Exception messages and payloads can contain sensitive values. Retain only a safe code.
                logger.LogWarning("Outbox message {MessageId} failed with {ExceptionType}.", message.MessageId, exception.GetType().Name);
                await FailAsync(message.MessageId, leaseId, "handler_failed", terminal: false, handler.KeepRetrying, cancellationToken);
            }
        }
    }

    private async Task<(OutboxMessage Message, int PreviousAttempts)?> ClaimAsync(Guid leaseId, string? messageType, string? pausedType, CancellationToken token)
    {
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            ;WITH ready AS
            (
                SELECT TOP (1) RowId, AvailableAt FROM scheduling.Outbox WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                WHERE State = 0 AND AvailableAt <= TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                    AND (@pausedType IS NULL OR MessageType COLLATE Latin1_General_100_BIN2 <> @pausedType OR DATALENGTH(MessageType) <> DATALENGTH(@pausedType))
                    AND (@type IS NULL OR (MessageType COLLATE Latin1_General_100_BIN2 = @type AND DATALENGTH(MessageType) = DATALENGTH(@type)))
                ORDER BY AvailableAt, RowId
            ),
            expired AS
            (
                SELECT TOP (1) RowId, AvailableAt FROM scheduling.Outbox WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                WHERE State = 1 AND LeaseUntil <= TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                    AND (@pausedType IS NULL OR MessageType COLLATE Latin1_General_100_BIN2 <> @pausedType OR DATALENGTH(MessageType) <> DATALENGTH(@pausedType))
                    AND (@type IS NULL OR (MessageType COLLATE Latin1_General_100_BIN2 = @type AND DATALENGTH(MessageType) = DATALENGTH(@type)))
                ORDER BY AvailableAt, RowId
            ),
            candidate AS
            (
                SELECT TOP (1) RowId FROM
                (
                    SELECT RowId, AvailableAt FROM ready
                    UNION ALL
                    SELECT RowId, AvailableAt FROM expired
                ) AS available
                ORDER BY AvailableAt, RowId
            )
            UPDATE claimed SET State = 1, LeaseId = @lease,
                LeaseUntil = DATEADD(second, @seconds, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')),
                LastAttemptAt = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'),
                Attempts = CASE WHEN Attempts = 2147483647 THEN Attempts
                    WHEN Attempts >= @max AND MessageType COLLATE Latin1_General_100_BIN2 NOT IN
                        (SELECT [value] COLLATE Latin1_General_100_BIN2 FROM OPENJSON(@keepRetryingTypes)) THEN Attempts
                    ELSE Attempts + 1 END
            OUTPUT inserted.MessageId, inserted.MessageType, inserted.Payload, deleted.Attempts
            FROM scheduling.Outbox claimed INNER JOIN candidate ON candidate.RowId = claimed.RowId;
            """;
        command.Parameters.Add("@lease", SqlDbType.UniqueIdentifier).Value = leaseId;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 128).Value = (object?)messageType ?? DBNull.Value;
        command.Parameters.Add("@pausedType", SqlDbType.NVarChar, 128).Value = (object?)pausedType ?? DBNull.Value;
        command.Parameters.Add("@seconds", SqlDbType.Int).Value = LeaseSeconds;
        command.Parameters.Add("@max", SqlDbType.Int).Value = MaxAttempts;
        command.Parameters.Add("@keepRetryingTypes", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(handlersByType.Values.Where(handler => handler.KeepRetrying).Select(handler => handler.MessageType));
        await using SqlDataReader reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? (new OutboxMessage(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)), reader.GetInt32(3))
            : null;
    }

    private async Task ProcessAsync(OutboxMessage message, Guid leaseId, IOutboxHandler handler, CancellationToken token)
    {
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(token);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using (SqlCommand claim = connection.CreateCommand())
        {
            claim.Transaction = transaction;
            claim.CommandText = """
                SELECT 1 FROM scheduling.Outbox WITH (UPDLOCK, ROWLOCK)
                WHERE MessageId = @id AND State = 1 AND LeaseId = @lease
                  AND LeaseUntil > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                """;
            claim.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = message.MessageId;
            claim.Parameters.Add("@lease", SqlDbType.UniqueIdentifier).Value = leaseId;
            if (await claim.ExecuteScalarAsync(token) is null) return;
        }
        await handler.HandleAsync(message, connection, transaction, token);
        await using (SqlCommand complete = connection.CreateCommand())
        {
            complete.Transaction = transaction;
            complete.CommandText = """
                UPDATE scheduling.Outbox SET State = 2, CompletedAt = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'),
                    LeaseId = NULL, LeaseUntil = NULL, LastFailureCode = NULL,
                    Payload = CASE WHEN @clearPayload = 1 THEN N'{}' ELSE Payload END
                WHERE MessageId = @id AND State = 1 AND LeaseId = @lease
                  AND LeaseUntil > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                """;
            complete.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = message.MessageId;
            complete.Parameters.Add("@lease", SqlDbType.UniqueIdentifier).Value = leaseId;
            complete.Parameters.Add("@clearPayload", SqlDbType.Bit).Value = handler.ClearPayloadAfterCompletion;
            if (await complete.ExecuteNonQueryAsync(token) != 1) return;
        }
        await transaction.CommitAsync(token);
    }

    private async Task FailAsync(Guid messageId, Guid leaseId, string code, bool terminal, bool keepRetrying, CancellationToken token)
    {
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE scheduling.Outbox
            SET State = CASE WHEN @terminal = 1 OR (Attempts >= @max AND @keepRetrying = 0) THEN 3 ELSE 0 END,
                AvailableAt = CASE WHEN @code = N'transport_unavailable' THEN AvailableAt
                    ELSE DATEADD(second, CONVERT(int, CASE WHEN Attempts >= 10 THEN 3600
                    ELSE IIF(10 * POWER(CAST(2 AS float), Attempts - 1) > 3600, 3600,
                             10 * POWER(CAST(2 AS float), Attempts - 1)) END), TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) END,
                LeaseId = NULL, LeaseUntil = NULL, LastFailureCode = @code
            WHERE MessageId = @id AND State = 1 AND LeaseId = @lease
              AND LeaseUntil > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
            """;
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = messageId;
        command.Parameters.Add("@lease", SqlDbType.UniqueIdentifier).Value = leaseId;
        command.Parameters.Add("@terminal", SqlDbType.Bit).Value = terminal;
        command.Parameters.Add("@keepRetrying", SqlDbType.Bit).Value = keepRetrying;
        command.Parameters.Add("@max", SqlDbType.Int).Value = MaxAttempts;
        command.Parameters.Add("@code", SqlDbType.NVarChar, 128).Value = code;
        await command.ExecuteNonQueryAsync(token);
    }
}
