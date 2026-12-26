using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Resources;
using Vigiloom.Operations.Persistence;
using Vigiloom.Otlp;
using OtlpLog = OpenTelemetry.Proto.Logs.V1.LogRecord;

namespace Vigiloom.Operations.Application.Timeline;

public sealed class TimelineReader(IDbContextFactory<OperationsDbContext> contexts, IDbContextFactory<CentralLogsDbContext> logs)
{
    private sealed record TimelineRow(EventTimelineEntry Entry, long? LocalLogRowId);
    private static readonly string[] Sources = ["host-log", "service-log", "service-trace", "service-health", "inventory", "integrity", "sigma", "vulnerability", "baseline", "ioc", "yara"];
    private static readonly string[] SecuritySources = ["integrity", "sigma", "vulnerability", "baseline", "ioc", "yara"];

    public static bool ValidSource(string? source) => source is not null && Sources.Contains(source, StringComparer.Ordinal);

    public static bool ValidSourceKind(string? source, string? kind) => ValidSource(source) &&
        (source is "service-log" or "service-trace" or "service-health" ? kind == "service" : kind == "device");

    public static bool Valid(EventTimelineQuery query) => query.Until > query.From && query.Until - query.From <= TimeSpan.FromDays(31) &&
        query.Page is >= 1 and <= 20 && query.GroupId is null or { Version: 7 } &&
        query.ResourceId is null or { Version: 7 } && query.Search?.Length is not > 100 &&
        (string.IsNullOrEmpty(query.Source) || ValidSource(query.Source));

    internal async Task<int> CountSecurityAsync(EventTimelineQuery query, GroupMembers? group, CancellationToken token)
    {
        if (!query.SecurityOnly) throw new ArgumentException("Expected a security query.", nameof(query));
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        // The overview shows 50+ as soon as there is another page.
        return await SelectEvents(db, query, group).Take(51).CountAsync(token);
    }

    private static IQueryable<Domain.TimelineRecord> SelectEvents(OperationsDbContext db, EventTimelineQuery query, GroupMembers? group)
    {
        if (!Valid(query) || query.GroupId is not null && group is null) throw new ArgumentException("Invalid timeline query.");
        DateTimeOffset from = query.From.ToUniversalTime();
        DateTimeOffset until = query.Until.ToUniversalTime();
        IQueryable<Domain.TimelineRecord> selected = db.TimelineRecords.AsNoTracking().Where(x => x.Time >= from && x.Time < until);
        if (!string.IsNullOrEmpty(query.Source)) selected = selected.Where(x => x.Source == query.Source);
        if (query.Recovered is bool recovered)
        {
            // The health receiver stores these two exact transition labels, including for migrated checks.
            selected = selected.Where(x => x.Source == "service-health" &&
                (recovered ? x.Summary == "服務健康檢查：Healthy" || x.Summary == "服務指標：Healthy"
                    : x.Summary != "服務健康檢查：Healthy" && x.Summary != "服務指標：Healthy" &&
                      x.Summary != "服務健康檢查：Unknown" && x.Summary != "服務指標：Unknown"));
        }
        if (query.SecurityOnly) selected = selected.Where(x => SecuritySources.Contains(x.Source));
        if (query.ResourceId is Guid resource) selected = selected.Where(x => x.ResourceId == resource);
        if (query.Search is { Length: > 0 } search) selected = selected.Where(x => x.Summary.Contains(search));
        // All security sources belong to devices. Avoid testing every row against unrelated service IDs.
        if (group is not null && query.SecurityOnly)
        {
            Guid[] devices = group.DeviceIds.ToArray();
            selected = selected.Where(x => x.ResourceKind == "device");
            selected = query.ExcludeSelf
                ? selected.Where(x => !devices.Contains(x.ResourceId))
                : selected.Where(x => devices.Contains(x.ResourceId));
        }
        else if (group is not null)
        {
            Guid[] devices = group.DeviceIds.ToArray();
            Guid[] services = group.ServiceIds.ToArray();
            selected = query.ExcludeSelf
                ? selected.Where(x => (x.ResourceKind != "device" || !devices.Contains(x.ResourceId)) &&
                    (x.ResourceKind != "service" || !services.Contains(x.ResourceId)))
                : selected.Where(x => x.ResourceKind == "device" && devices.Contains(x.ResourceId) ||
                    x.ResourceKind == "service" && services.Contains(x.ResourceId));
        }
        return selected;
    }

    public async Task<EventTimelinePage> GetAsync(EventTimelineQuery query, GroupMembers? group, CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        TimelineRow[] rows = await SelectEvents(db, query, group).OrderByDescending(x => x.Time).ThenBy(x => x.Source).ThenByDescending(x => x.RowId)
            .Skip((query.Page - 1) * 50).Take(51)
            .Select(x => new TimelineRow(new EventTimelineEntry(x.Source, x.Time, x.ResourceId, x.ResourceKind, x.Summary, x.Evidence, x.Link, x.RuleLink), x.LocalLogRowId))
            .ToArrayAsync(token);
        bool more = rows.Length > 50;
        ArraySegment<TimelineRow> page = new(rows, 0, Math.Min(50, rows.Length));
        long[] ids = page.Where(x => x.Entry.Source == "service-log" && x.LocalLogRowId is not null).Select(x => x.LocalLogRowId!.Value).ToArray();
        EventTimelineEntry[] items = page.Select(x => x.Entry).ToArray();
        long[] hostIds = page.Where(x => x.Entry.Source == "host-log" && x.Entry.Link.Length == 0 && x.LocalLogRowId.HasValue)
            .Select(x => x.LocalLogRowId!.Value).ToArray();
        if (hostIds.Length > 0)
        {
            await using CentralLogsDbContext logDb = await logs.CreateDbContextAsync(token);
            Dictionary<long, HostDetails> details = await logDb.HostLogs.AsNoTracking().Where(x => hostIds.Contains(x.RowId))
                .Select(x => new HostDetails(x.RowId, x.AgentId, x.MessageId, x.Summary))
                .ToDictionaryAsync(x => x.RowId, token);
            for (int i = 0; i < page.Count; i++)
            {
                EventTimelineEntry entry = items[i];
                if (entry.Source != "host-log" || entry.Link.Length != 0 || page[i].LocalLogRowId is not long id ||
                    !details.TryGetValue(id, out HostDetails? log)) continue;
                items[i] = entry with
                {
                    Evidence = entry.Evidence.Length == 0 ? log.Summary ?? "" : entry.Evidence,
                    Link = $"/devices/{entry.ResourceId:D}/host-logs/{log.AgentId:D}/{log.MessageId:D}"
                };
            }
        }
        if (ids.Length > 0)
        {
            await using CentralLogsDbContext logDb = await logs.CreateDbContextAsync(token);
            Dictionary<long, byte[]>? payloads = await logDb.LogRecords.AsNoTracking().Where(x => ids.Contains(x.RowId))
                .Select(x => new { x.RowId, x.RecordPayload }).ToDictionaryAsync(x => x.RowId, x => x.RecordPayload, token);
            for (int i = 0; i < page.Count; i++)
            {
                if (page[i].Entry.Source != "service-log" || page[i].LocalLogRowId is not { } id || !payloads.TryGetValue(id, out byte[]? payload)) continue;
                try
                {
                    (string body, bool truncated) = LogBodyFormatter.Format(OtlpLog.Parser.ParseFrom(payload).Body);
                    items[i] = items[i] with { Summary = $"應用程式日誌：{body}{(truncated ? "…" : "")}" };
                }
                catch (Google.Protobuf.InvalidProtocolBufferException) { }
            }
        }
        return new(items, query.Page, more && query.Page < 20, more && query.Page == 20);
    }

    private sealed record HostDetails(long RowId, Guid AgentId, Guid MessageId, string? Summary);
}
