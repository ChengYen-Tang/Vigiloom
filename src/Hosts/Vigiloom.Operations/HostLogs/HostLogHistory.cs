using System.Buffers.Binary;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.HostLogs;

/// <summary>Queries retained host Logs using their device association in the local timeline.</summary>
public sealed class HostLogHistory(IDbContextFactory<CentralLogsDbContext> contexts)
{
    public async Task<HostLogEvidenceView?> GetEvidenceAsync(Guid deviceId, Guid agentId, Guid messageId, CancellationToken token)
    {
        if (deviceId.Version != 7 || agentId.Version != 7 || messageId.Version != 7) return null;
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        HostLog? row = await ForDevice(db, deviceId).Include(x => x.Layout)
            .FirstOrDefaultAsync(x => x.AgentId == agentId && x.MessageId == messageId, token);
        if (row is null) return null;
        List<HostLogField> fields = [];
        string content = row.OriginalContent;
        LogDescription description = LogDescription.Read(row.SourceKind, content, row.Provider, row.EventId, fields);
        return new(row.SourceName, row.ParserVersion, row.ReceivedAt, content,
            row.GapReason?.ToString() ?? description.Summary, fields);
    }

    public async Task<HostLogPage> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until,
        string? cursor, Guid? sourceId, CancellationToken token, HostLogFilter? filter = null, bool summaryOnly = false)
    {
        try { return await ReadPageAsync(deviceId, from, until, cursor, sourceId, token, filter, summaryOnly); }
        catch (SqlException exception) when (exception.Number == 1205)
        {
            // A live reader can be selected as the deadlock victim during ingestion.
            // Retry the entire read once with a fresh context, including the facets.
            await Task.Delay(100, token);
            return await ReadPageAsync(deviceId, from, until, cursor, sourceId, token, filter, summaryOnly);
        }
    }

    private async Task<HostLogPage> ReadPageAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until,
        string? cursor, Guid? sourceId, CancellationToken token, HostLogFilter? filter, bool summaryOnly)
    {
        from = from.ToUniversalTime(); until = until.ToUniversalTime();
        if (deviceId.Version != 7 || until <= from || until - from > TimeSpan.FromDays(31) ||
            sourceId is { Version: not 7 } || filter?.IsValid() == false || !TryReadCursor(cursor, from, until, out (DateTimeOffset Time, long RowId)? position))
            throw new ArgumentException("Invalid host Log query.");
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<HostLog> query = ForDevice(db, deviceId).Where(x => x.ReceivedAt >= from && x.ReceivedAt < until);
        LogCategory[] categories = filter?.IncludeFacets == true
            ? await query.GroupBy(x => new
                {
                    x.SourceKind,
                    Channel = x.SourceKind == AgentLogSourceKind.Journal ? x.Channel ?? x.Provider : x.Channel,
                    FileId = x.SourceKind == AgentLogSourceKind.TextFile ? (Guid?)x.SourceId : null
                })
                .OrderByDescending(g => g.LongCount()).ThenBy(g => g.Key.Channel).Take(1024)
                .Select(g => new LogCategory(g.Key.SourceKind, g.Key.Channel, g.Key.FileId,
                    g.Key.FileId == null ? null : g.Max(x => x.SourceName), g.LongCount()))
                .ToArrayAsync(token)
            : [];
        if (sourceId is { } source) query = query.Where(x => x.SourceId == source);
        if (filter?.SourceKind is { } sourceKind) query = query.Where(x => x.SourceKind == sourceKind);
        if (filter?.EventId is long eventId) query = query.Where(x => x.EventId == eventId);
        if (filter?.Channel is { Length: > 0 } channel)
            query = filter.Exact
                ? query.Where(x => x.Channel == channel || (x.SourceKind == AgentLogSourceKind.Journal && x.Channel == null && x.Provider == channel))
                : query.Where(x => x.Channel != null && x.Channel.Contains(channel));
        string[] providers = filter?.IncludeFacets == true
            ? await query.Where(x => x.Provider != null).Select(x => x.Provider!).Distinct().OrderBy(x => x).Take(512).ToArrayAsync(token)
            : [];
        if (filter?.Provider is { Length: > 0 } provider)
            query = filter.Exact ? query.Where(x => x.Provider == provider) : query.Where(x => x.Provider != null && x.Provider.Contains(provider));
        if (filter?.User is { Length: > 0 } user)
            query = query.Where(x => x.User == user || x.EventUser != null && x.EventUser.Contains(user));
        if (filter?.Process is { Length: > 0 } process)
            query = query.Where(x => x.Process == process || x.EventProcess != null && x.EventProcess.Contains(process));
        if (filter?.Search is { Length: > 0 } search) query = HostLogStorage.Search(query, search);
        HostLogFacets? facets = null;
        if (filter?.IncludeFacets == true)
        {
            LogCount[] counts = await query.GroupBy(x => new { x.SourceKind, x.Level })
                .Select(g => new LogCount(HostLogLevels.Display(g.Key.SourceKind, g.Key.Level), g.LongCount()))
                .ToArrayAsync(token);
            facets = new(categories, counts.GroupBy(x => x.Level, StringComparer.OrdinalIgnoreCase)
                .Select(g => new LogCount(g.Key, g.Sum(x => x.Count))).ToArray(), providers);
        }
        if (filter?.Level is { Length: > 0 } level)
        {
            string[] windows = HostLogLevels.Codes(AgentLogSourceKind.WindowsEvent, level);
            string[] journal = HostLogLevels.Codes(AgentLogSourceKind.Journal, level);
            string[] file = HostLogLevels.Codes(AgentLogSourceKind.TextFile, level);
            query = query.Where(x => x.Level != null &&
                (x.SourceKind == AgentLogSourceKind.WindowsEvent && windows.Contains(x.Level) ||
                 x.SourceKind == AgentLogSourceKind.Journal && journal.Contains(x.Level) ||
                 x.SourceKind == AgentLogSourceKind.TextFile && file.Contains(x.Level)));
        }
        if (position is { } last) query = query.Where(x => x.ReceivedAt < last.Time || x.ReceivedAt == last.Time && x.RowId < last.RowId);
        const int size = HostLogPage.PageSize;
        query = query.OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.RowId);
        // Sequential browsing seeks by cursor. Only direct jumps need an offset.
        if (position is null && filter is { Page: > 1 }) query = query.Skip((filter.Page - 1) * size);
        PageRow[] rows = await query.Take(size + 1).Select(x => new PageRow(x.RowId, new HostLogEntry(x.AgentId, x.MessageId, x.SourceId, x.SourceKind,
                x.SourceName, x.ParserVersion, x.OccurredAt, x.ReceivedAt, summaryOnly && x.Summary != null ? "" : x.Content, x.Provider,
                x.EventId, x.Level, x.User, x.Process, x.GapReason == null ? null : new AgentLogGap(x.GapReason.Value, x.GapAffectedCount),
                x.Channel, x.EventUser, x.EventProcess, x.Summary),
                summaryOnly && x.Summary != null ? null : x.Layout!.Pattern,
                summaryOnly && x.Summary != null ? null : x.EventValues)).ToArrayAsync(token);
        string? next = rows.Length > size ? WriteCursor(rows[size - 1].Entry.ReceivedAt, rows[size - 1].Id) : null;
        return new(rows.Take(size).Select(x => WithSummary(x.Restore(), summaryOnly)).ToArray(), next, Facets: facets);
    }

    // Old instances may still write during a rolling upgrade.
    private static HostLogEntry WithSummary(HostLogEntry entry, bool summaryOnly)
    {
        if (entry.Summary is not null) return entry;
        LogDescription description = LogDescription.Read(entry.SourceKind, entry.Content, entry.Provider, entry.EventId);
        return entry with { Summary = description.Summary, Content = summaryOnly ? "" : entry.Content,
            Channel = description.Channel, EventUser = description.User, EventProcess = description.Process };
    }

    private sealed record PageRow(long Id, HostLogEntry Entry, string? Pattern, string? Values)
    {
        public HostLogEntry Restore() => Values is null ? Entry :
            Entry with { Content = HostLog.Restore(Entry.SourceKind, Entry.Content, Pattern, Values) };
    }

    private static IQueryable<HostLog> ForDevice(CentralLogsDbContext db, Guid deviceId) =>
        db.HostLogs.FromSql($"""
            SELECT h.* FROM logs.HostLogs AS h WHERE EXISTS
            (SELECT 1 FROM operations.TimelineRecords AS t WHERE t.Source = 'host-log'
             AND t.LocalLogRowId = h.RowId AND t.ResourceId = {deviceId})
            """).AsNoTracking();

    private static string WriteCursor(DateTimeOffset time, long rowId)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(bytes, time.UtcTicks);
        BinaryPrimitives.WriteInt64BigEndian(bytes[8..], rowId);
        return Convert.ToBase64String(bytes);
    }

    private static bool TryReadCursor(string? cursor, DateTimeOffset from, DateTimeOffset until, out (DateTimeOffset Time, long RowId)? position)
    {
        position = null;
        if (cursor is null) return true;
        Span<byte> bytes = stackalloc byte[16];
        if (cursor.Length != 24 || !Convert.TryFromBase64String(cursor, bytes, out int length) || length != bytes.Length) return false;
        long ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
        long rowId = BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
        if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks || rowId <= 0) return false;
        DateTimeOffset time = new(ticks, TimeSpan.Zero);
        if (time < from || time >= until) return false;
        position = (time, rowId);
        return true;
    }
}
