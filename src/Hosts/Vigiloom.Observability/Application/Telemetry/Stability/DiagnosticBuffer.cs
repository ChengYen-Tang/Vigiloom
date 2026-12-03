using StackExchange.Redis;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal enum DiagnosticSignal : byte { Trace = 1, Log = 2, Metric = 3 }

internal sealed record DiagnosticBatch(DiagnosticSignal Signal, Guid? InstanceId, byte[] Payload)
{
    internal DateTimeOffset? ReceivedAt { get; init; }
}

/// <summary>Shares recent diagnostic batches between Observability replicas.</summary>
internal sealed class DiagnosticBuffer(IConnectionMultiplexer connection, StabilityOptions options,
    ILogger<DiagnosticBuffer>? logger = null)
{
    private const int HeaderSize = 17;
    private const int MaximumBatchBytes = 256 * 1024;
    internal StabilityOptions Options => options;

    internal async Task AppendExportAsync(
        IReadOnlyList<(Guid ServiceId, DiagnosticBatch Batch)> batches, DateTimeOffset receivedAt,
        StabilityOptions? policy, CancellationToken token)
    {
        try
        {
            foreach ((Guid serviceId, DiagnosticBatch batch) in batches)
                await AppendAsync(serviceId, receivedAt, batch, token, policy);
            foreach (Guid serviceId in batches.Select(batch => batch.ServiceId).Distinct())
            {
                DiagnosticSignal[] signals = batches.Where(batch => batch.ServiceId == serviceId)
                    .Select(batch => batch.Batch.Signal).Distinct().ToArray();
                await MarkReceivedAsync(serviceId, receivedAt, signals, token);
            }
        }
        catch (RedisException error) when (!token.IsCancellationRequested)
        {
            // SQL has already accepted the export. Retrying the entire request would charge the quota again.
            logger?.LogWarning("Recent diagnostic data was not buffered: {ErrorType}", error.GetType().Name);
        }
    }

    private async Task MarkReceivedAsync(Guid serviceId, DateTimeOffset receivedAt, DiagnosticSignal[] signals,
        CancellationToken token)
    {
        IBatch batch = connection.GetDatabase().CreateBatch();
        List<Task> commands = [];
        long timestamp = receivedAt.ToUnixTimeMilliseconds();
        foreach (DiagnosticSignal signal in signals)
        {
            RedisKey key = ReceptionKey(serviceId, signal);
            commands.Add(batch.SortedSetAddAsync(key, timestamp, timestamp));
            commands.Add(batch.SortedSetRemoveRangeByRankAsync(key, 0, -2));
            commands.Add(batch.KeyExpireAsync(key, TimeSpan.FromDays(1)));
        }
        batch.Execute();
        await Task.WhenAll(commands).WaitAsync(token);
    }

    internal async Task<DateTimeOffset?> LastReceivedAsync(Guid serviceId, DiagnosticSignal signal, CancellationToken token)
    {
        try
        {
            RedisValue[] values = await connection.GetDatabase()
                .SortedSetRangeByRankAsync(ReceptionKey(serviceId, signal), -1, -1).WaitAsync(token);
            return values.Length == 1 && values[0].TryParse(out long milliseconds)
                ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
        }
        catch (RedisConnectionException) when (!token.IsCancellationRequested) { return null; }
        catch (RedisTimeoutException) when (!token.IsCancellationRequested) { return null; }
    }

    private static RedisKey ReceptionKey(Guid serviceId, DiagnosticSignal signal) =>
        FormattableString.Invariant($"vigiloom:observation:last-received:v1:{serviceId:N}:{(byte)signal}");

    internal async Task AppendAsync(Guid serviceId, DateTimeOffset receivedAt, DiagnosticBatch batch,
        CancellationToken token, StabilityOptions? current = null)
    {
        current ??= options;
        bool oversized = batch.Payload.Length > MaximumBatchBytes;
        byte[] member = new byte[HeaderSize + (oversized ? 0 : batch.Payload.Length)];
        member[0] = (byte)batch.Signal;
        batch.InstanceId.GetValueOrDefault().TryWriteBytes(member.AsSpan(1, 16));
        if (!oversized) batch.Payload.CopyTo(member, HeaderSize);

        long minute = Minute(receivedAt);
        RedisKey key = Key(serviceId, minute);
        DateTime expires = DateTimeOffset.FromUnixTimeSeconds((minute + 1) * 60)
            .AddMinutes(current.BufferMinutes).UtcDateTime;
        ITransaction transaction = connection.GetDatabase().CreateTransaction();
        Task<bool> added = transaction.SortedSetAddAsync(key, member, receivedAt.ToUnixTimeMilliseconds(), When.NotExists);
        // Identical exports occupy the same entry. Rank keeps memory bounded even if all writers hit one key.
        Task<long> trimmed = transaction.SortedSetRemoveRangeByRankAsync(key, options.BatchesPerMinute, -1);
        Task<bool> expiry = transaction.KeyExpireAsync(key, expires);
        if (!await transaction.ExecuteAsync().WaitAsync(token))
            throw new InvalidOperationException("The diagnostic buffer did not commit the batch.");
        await added.WaitAsync(token);
        await trimmed.WaitAsync(token);
        await expiry.WaitAsync(token);
    }

    internal async Task<IReadOnlyList<DiagnosticBatch>> ReadMinuteAsync(Guid serviceId, DateTimeOffset at,
        CancellationToken token)
    {
        SortedSetEntry[] values = await connection.GetDatabase()
            .SortedSetRangeByRankWithScoresAsync(Key(serviceId, Minute(at)), 0, options.BatchesPerMinute - 1)
            .WaitAsync(token);
        List<DiagnosticBatch> batches = new(values.Length);
        foreach (SortedSetEntry value in values)
        {
            byte[] bytes = (byte[])value.Element!;
            if (bytes.Length < HeaderSize) continue;
            Guid instanceId = new(bytes.AsSpan(1, 16));
            batches.Add(new((DiagnosticSignal)bytes[0], instanceId == Guid.Empty ? null : instanceId,
                bytes.AsSpan(HeaderSize).ToArray())
            {
                ReceivedAt = value.Score == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)value.Score)
            });
        }
        return batches;
    }

    private static long Minute(DateTimeOffset value) => value.ToUnixTimeSeconds() / 60;

    private static RedisKey Key(Guid serviceId, long minute) =>
        FormattableString.Invariant($"vigiloom:observation:diagnostics:v1:{serviceId:N}:{minute}");
}
