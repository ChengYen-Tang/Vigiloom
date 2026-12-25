using System.ComponentModel;
using System.Security.Cryptography;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Logs;

public enum LogSourceCycleStatus { End, Queued, Full, Unsupported, Unavailable, Conflict, SettingsChanged, PermissionDenied }
public sealed record LogSourceCycleResult(Guid SourceId, LogSourceCycleStatus Status, int QueuedCount, bool MayHaveMore = false,
    DateTimeOffset? ObservedAt = null, long? Timestamp = null);

/// <summary>Runs bounded, rotating source passes. The caller owns the producer lease for this cycle's lifetime.</summary>
public sealed class LogCollectionCycle(AgentSettingsOwner owner, DurableBatchQueue queue, TimeProvider clock,
    Func<AgentLogSourceSetting, ILogSourceReader?> createReader)
{
    private const int MaximumPerSource = AgentLogBatchCodec.MaximumItems;
    private const int MaximumPerCycle = 400;
    private int nextStart;

    public async Task<IReadOnlyList<LogSourceCycleResult>> RunAsync(AgentLogSettingsSnapshot snapshot, Guid settingsSaveToken,
        Func<bool> stillCurrent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(stillCurrent);
        if (!snapshot.IsValid() || settingsSaveToken.Version != 7) throw new ArgumentException("Invalid log source snapshot or save token.", nameof(snapshot));
        AgentLogSourceSetting[] sources = snapshot.Sources.Where(source => source.Enabled).ToArray();
        if (sources.Length == 0) return [];
        int first = nextStart % sources.Length;
        nextStart = (first + 1) % sources.Length;
        List<LogSourceCycleResult> results = new(sources.Length);
        LogCollector collector = new(queue, clock);
        int totalQueued = 0;
        for (int index = 0; index < sources.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            AgentLogSourceSetting? setting = sources[(first + index) % sources.Length];
            if (!stillCurrent()) { results.Add(Observed(setting.SourceId, LogSourceCycleStatus.SettingsChanged, 0)); break; }
            int queued = 0;
            try
            {
                ILogSourceReader? reader = createReader(setting);
                if (reader is null) { results.Add(Observed(setting.SourceId, LogSourceCycleStatus.Unsupported, 0)); continue; }
                LogCursor? cursor = await queue.ReadLogCursorAsync(owner, setting.SourceId, token);
                // A previous build may have bound the source before a permission failure.
                string? initial = cursor?.Position is null ? reader.InitialCursor(token) : null;
                if (cursor?.Generation != setting.Generation || initial is not null)
                {
                    if (!await queue.BindLogSourceAsync(owner, setting.SourceId, cursor?.Generation, setting.Generation, false, token, initial))
                    {
                        results.Add(Observed(setting.SourceId, LogSourceCycleStatus.Conflict, 0));
                        continue;
                    }
                    // Re-read after binding. Otherwise reuse this pass's position, still checked at enqueue.
                    cursor = null;
                }
                LogSource source = new(setting.SourceId, setting.Generation, setting.Kind, setting.Name, setting.ParserVersion);
                LogCollectBatchResult outcome = await collector.CollectBatchAsync(owner, source, reader,
                    Math.Min(Math.Min(MaximumPerSource, snapshot.MaxBatchRecords), MaximumPerCycle - totalQueued), stillCurrent, settingsSaveToken, cursor, token);
                queued = outcome.Count;
                totalQueued += queued;
                LogSourceCycleStatus status = outcome.Status switch
                    {
                        LogCollectStatus.End => LogSourceCycleStatus.End,
                        LogCollectStatus.Queued => LogSourceCycleStatus.Queued,
                        LogCollectStatus.Full or LogCollectStatus.ExceedsCapacity => LogSourceCycleStatus.Full,
                        LogCollectStatus.SettingsChanged => LogSourceCycleStatus.SettingsChanged,
                        _ => LogSourceCycleStatus.Conflict
                    };
                results.Add(Observed(setting.SourceId, status, queued, outcome.MayHaveMore));
                if (status is LogSourceCycleStatus.Full or LogSourceCycleStatus.SettingsChanged || totalQueued >= MaximumPerCycle) break;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (UnauthorizedAccessException) { results.Add(Observed(setting.SourceId, LogSourceCycleStatus.PermissionDenied, queued)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or
                Win32Exception or CryptographicException or System.Data.Common.DbException or PlatformNotSupportedException)
            {
                results.Add(Observed(setting.SourceId, LogSourceCycleStatus.Unavailable, queued));
            }
        }
        return results;
    }

    private LogSourceCycleResult Observed(Guid sourceId, LogSourceCycleStatus status, int count, bool mayHaveMore = false) =>
        new(sourceId, status, count, mayHaveMore, clock.GetUtcNow(), clock.GetTimestamp());
}
