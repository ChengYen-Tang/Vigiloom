using Google.Protobuf;
using StackExchange.Redis;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal enum DiagnosticSignal : byte { Trace = 1, Log = 2, Metric = 3 }

internal sealed record DiagnosticBatch(DiagnosticSignal Signal, Guid? InstanceId, byte[] Payload)
{
    internal DateTimeOffset? ReceivedAt { get; init; }
}

internal sealed record DiagnosticMinute(IReadOnlyList<DiagnosticBatch> Batches, bool Incomplete);

/// <summary>Shares recent diagnostic batches between Observability replicas.</summary>
internal sealed class DiagnosticBuffer(IConnectionMultiplexer connection, StabilityOptions options,
    ILogger<DiagnosticBuffer>? logger = null)
{
    private const int HeaderSize = 17;
    private const int MaximumBatchBytes = 256 * 1024;
    private const int MaximumMembersPerWrite = 64;
    internal StabilityOptions Options => options;

    internal static DiagnosticBatch Capture(DiagnosticSignal signal, Guid? instanceId, IMessage message)
    {
        int size = message.CalculateSize();
        // Pack records an empty payload as a missing-data marker, separate from adjacent fragments.
        if (size > MaximumBatchBytes) return new(signal, instanceId, []);
        byte[] payload = new byte[size];
        message.WriteTo(payload.AsSpan());
        return new(signal, instanceId, payload);
    }

    internal async Task AppendExportAsync(
        IReadOnlyList<(Guid ServiceId, DiagnosticBatch Batch)> batches, DateTimeOffset receivedAt,
        StabilityOptions? policy, CancellationToken token)
    {
        try
        {
            HashSet<(Guid ServiceId, DiagnosticSignal Signal)> reception = [];
            List<SortedSetEntry> entries = new(Math.Min(batches.Count, MaximumMembersPerWrite));
            int bytes = 0;
            Guid currentService = default;
            for (int index = 0; index < batches.Count;)
            {
                token.ThrowIfCancellationRequested();
                (Guid serviceId, DiagnosticBatch batch) = batches[index];
                byte[] member = Pack(batches, ref index);
                // Keep each transaction on one minute key and bound both the payload and command size.
                if (entries.Count > 0 && (currentService != serviceId || entries.Count == MaximumMembersPerWrite ||
                    bytes + member.Length > MaximumBatchBytes + HeaderSize))
                {
                    await AppendAsync(currentService, receivedAt, entries, token, policy ?? options);
                    entries.Clear();
                    bytes = 0;
                }
                currentService = serviceId;
                entries.Add(new(member, receivedAt.ToUnixTimeMilliseconds()));
                bytes += member.Length;
                reception.Add((serviceId, batch.Signal));
            }
            if (entries.Count == 0) return;
            await AppendAsync(currentService, receivedAt, entries, token, policy ?? options);
            await MarkReceivedAsync(reception, receivedAt, token);
        }
        catch (RedisException error) when (!token.IsCancellationRequested)
        {
            // SQL has already accepted the export. Retrying the entire request could duplicate persisted data.
            logger?.LogWarning("Recent diagnostic data was not buffered: {ErrorType}", error.GetType().Name);
        }
    }

    private async Task MarkReceivedAsync(IReadOnlyCollection<(Guid ServiceId, DiagnosticSignal Signal)> reception, DateTimeOffset receivedAt,
        CancellationToken token)
    {
        IBatch batch = connection.GetDatabase().CreateBatch();
        List<Task> commands = new(reception.Count * 3);
        long timestamp = receivedAt.ToUnixTimeMilliseconds();
        foreach ((Guid serviceId, DiagnosticSignal signal) in reception)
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
        token.ThrowIfCancellationRequested();
        // Reception overviews already have persisted times. Avoid queueing three optional
        // reads per service while disconnected, without changing the write backlog policy.
        if (!connection.IsConnected) return null;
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

    // Each OTLP export request contains a repeated resource field. Concatenating its encoded
    // fragments reconstructs a single protobuf request, without parsing or copying it again.
    private static byte[] Pack(IReadOnlyList<(Guid ServiceId, DiagnosticBatch Batch)> batches, ref int index)
    {
        int start = index;
        (Guid service, DiagnosticBatch first) = batches[index++];
        int size = first.Payload.Length;
        while (size is > 0 and < MaximumBatchBytes && index < batches.Count)
        {
            (Guid nextService, DiagnosticBatch next) = batches[index];
            if (service != nextService || first.Signal != next.Signal || first.InstanceId != next.InstanceId ||
                next.Payload.Length == 0 || next.Payload.Length > MaximumBatchBytes - size) break;
            size += next.Payload.Length;
            index++;
        }

        // Oversized fragments keep their own header-only missing-data marker.
        if (size > MaximumBatchBytes) size = 0;
        byte[] member = new byte[HeaderSize + size];
        member[0] = (byte)first.Signal;
        first.InstanceId.GetValueOrDefault().TryWriteBytes(member.AsSpan(1, 16));
        int offset = HeaderSize;
        for (int i = start; size > 0 && i < index; i++)
        {
            byte[] payload = batches[i].Batch.Payload;
            payload.CopyTo(member, offset);
            offset += payload.Length;
        }
        return member;
    }

    private async Task AppendAsync(Guid serviceId, DateTimeOffset receivedAt, List<SortedSetEntry> entries,
        CancellationToken token, StabilityOptions current)
    {
        long minute = Minute(receivedAt);
        RedisKey key = Key(serviceId, minute, 2);
        DateTime expires = DateTimeOffset.FromUnixTimeSeconds((minute + 1) * 60)
            .AddMinutes(current.BufferMinutes).UtcDateTime;
        ITransaction transaction = connection.GetDatabase().CreateTransaction();
        Task added = entries.Count == 1
            ? transaction.SortedSetAddAsync(key, entries[0].Element, entries[0].Score, When.NotExists)
            : transaction.SortedSetAddAsync(key, entries.ToArray(), When.NotExists);
        // Retain a single extra entry as proof of overflow. Only the first limit entries are archived.
        Task<long> trimmed = transaction.SortedSetRemoveRangeByRankAsync(key, options.BatchesPerMinute + 1, -1);
        Task<bool> expiry = transaction.KeyExpireAsync(key, expires);
        if (!await transaction.ExecuteAsync().WaitAsync(token))
            throw new InvalidOperationException("The diagnostic buffer did not commit the batch.");
        await added.WaitAsync(token);
        await trimmed.WaitAsync(token);
        await expiry.WaitAsync(token);
    }

    internal async Task<DiagnosticMinute> ReadMinuteAsync(Guid serviceId, DateTimeOffset at, CancellationToken token)
    {
        int limit = options.BatchesPerMinute;
        // v1 trimmed at the limit. Keep those short-lived entries readable during an upgrade.
        IDatabase db = connection.GetDatabase();
        long minute = Minute(at);
        Task<SortedSetEntry[]> current = db.SortedSetRangeByRankWithScoresAsync(Key(serviceId, minute, 2), 0, limit);
        Task<SortedSetEntry[]> legacy = db.SortedSetRangeByRankWithScoresAsync(Key(serviceId, minute, 1), 0, limit - 1);
        await Task.WhenAll(current, legacy).WaitAsync(token);
        SortedSetEntry[] values = await current;
        SortedSetEntry[] earlier = await legacy;
        if (earlier.Length > 0)
            values = earlier.Concat(values).OrderBy(entry => entry.Score).DistinctBy(entry => entry.Element).ToArray();
        int count = Math.Min(values.Length, limit);
        bool incomplete = count == 0 || values.Length > limit || earlier.Length >= limit;
        List<DiagnosticBatch> batches = new(count);
        for (int i = 0; i < count; i++)
        {
            SortedSetEntry value = values[i];
            byte[] bytes = (byte[])value.Element!;
            if (bytes.Length <= HeaderSize)
            {
                incomplete = true;
                continue;
            }
            Guid instanceId = new(bytes.AsSpan(1, 16));
            batches.Add(new((DiagnosticSignal)bytes[0], instanceId == Guid.Empty ? null : instanceId,
                bytes.AsSpan(HeaderSize).ToArray())
            {
                ReceivedAt = value.Score == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)value.Score)
            });
        }
        return new(batches, incomplete);
    }

    private static long Minute(DateTimeOffset value) => value.ToUnixTimeSeconds() / 60;

    private static RedisKey Key(Guid serviceId, long minute, int version) =>
        FormattableString.Invariant($"vigiloom:observation:diagnostics:v{version}:{serviceId:N}:{minute}");
}
