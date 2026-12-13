using System.Buffers.Binary;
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
        HostLog? row = await ForDevice(db, deviceId)
            .FirstOrDefaultAsync(x => x.AgentId == agentId && x.MessageId == messageId, token);
        if (row is null) return null;
        List<HostLogField> fields = [];
        LogDescription description = LogDescription.Read(row.SourceKind, row.Content, row.Provider, row.EventId, fields);
        return new(row.SourceName, row.ParserVersion, row.ReceivedAt, row.Content,
            row.GapReason?.ToString() ?? description.Summary, fields);
    }

    public async Task<HostLogPage> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until,
        string? cursor, Guid? sourceId, CancellationToken token, HostLogFilter? filter = null, bool summaryOnly = false)
    {
        from = from.ToUniversalTime(); until = until.ToUniversalTime();
        if (deviceId.Version != 7 || until <= from || until - from > TimeSpan.FromDays(31) ||
            sourceId is { Version: not 7 } || filter?.IsValid() == false || !TryReadCursor(cursor, from, until, out (DateTimeOffset Time, long RowId)? position))
            throw new ArgumentException("Invalid host Log query.");
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<HostLog> query = ForDevice(db, deviceId).Where(x => x.ReceivedAt >= from && x.ReceivedAt < until);
        if (sourceId is { } source) query = query.Where(x => x.SourceId == source);
        if (filter?.SourceKind is { } sourceKind) query = query.Where(x => x.SourceKind == sourceKind);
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
        if (filter?.EventId is long eventId) query = query.Where(x => x.EventId == eventId);
        if (filter?.Channel is { Length: > 0 } channel) query = query.Where(x => x.Channel != null && x.Channel.Contains(channel));
        if (filter?.Provider is { Length: > 0 } provider) query = query.Where(x => x.Provider != null && x.Provider.Contains(provider));
        if (filter?.User is { Length: > 0 } user)
            query = query.Where(x => x.User == user || x.EventUser != null && x.EventUser.Contains(user));
        if (filter?.Process is { Length: > 0 } process)
            query = query.Where(x => x.Process == process || x.EventProcess != null && x.EventProcess.Contains(process));
        if (filter?.Search is { Length: > 0 } search) query = query.Where(x => x.Content.Contains(search) || x.Summary != null && x.Summary.Contains(search));
        if (position is { } last) query = query.Where(x => x.ReceivedAt < last.Time || x.ReceivedAt == last.Time && x.RowId < last.RowId);
        PageRow[] rows = await query.OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.RowId)
            .Take(26).Select(x => new PageRow(x.RowId, new HostLogEntry(x.AgentId, x.MessageId, x.SourceId, x.SourceKind,
                x.SourceName, x.ParserVersion, x.OccurredAt, x.ReceivedAt, summaryOnly && x.Summary != null ? "" : x.Content, x.Provider,
                x.EventId, x.Level, x.User, x.Process, x.GapReason == null ? null : new AgentLogGap(x.GapReason.Value, x.GapAffectedCount),
                x.Channel, x.EventUser, x.EventProcess, x.Summary))).ToArrayAsync(token);
        string? next = rows.Length > 25 ? WriteCursor(rows[24].Entry.ReceivedAt, rows[24].Id) : null;
        return new(rows.Take(25).Select(x => WithSummary(x.Entry, summaryOnly)).ToArray(), next);
    }

    // Old instances may still write during a rolling upgrade.
    private static HostLogEntry WithSummary(HostLogEntry entry, bool summaryOnly)
    {
        if (entry.Summary is not null) return entry;
        LogDescription description = LogDescription.Read(entry.SourceKind, entry.Content, entry.Provider, entry.EventId);
        return entry with { Summary = description.Summary, Content = summaryOnly ? "" : entry.Content,
            Channel = description.Channel, EventUser = description.User, EventProcess = description.Process };
    }

    private sealed record PageRow(long Id, HostLogEntry Entry);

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
