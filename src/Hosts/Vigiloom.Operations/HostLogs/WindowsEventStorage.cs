using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.HostLogs;

internal static class WindowsEventStorage
{
    // Resolve once per distinct structure, within the caller's ingestion transaction.
    internal static async Task PackAsync(CentralLogsDbContext db, IEnumerable<HostLog> logs, CancellationToken token)
    {
        Dictionary<string, List<(HostLog Log, string Values)>> groups = new(StringComparer.Ordinal);
        foreach (HostLog log in logs)
        {
            if (log.Channel is null || !WindowsEventLayout.TrySplit(log.Content, out WindowsEventLayout split)) continue;
            if (!groups.TryGetValue(split.Pattern, out List<(HostLog, string)>? rows))
                groups.Add(split.Pattern, rows = []);
            rows.Add((log, split.Values));
        }
        if (groups.Count == 0) return;

        Dictionary<string, string> digests = groups.Keys.ToDictionary(pattern => pattern, EventLayout.Fingerprint);
        string keys = JsonSerializer.Serialize(digests.Values);
        Dictionary<string, EventLayout> existing = await db.EventLayouts.FromSql($"""
            SELECT l.* FROM logs.EventLayouts l WITH (REPEATABLEREAD)
            JOIN OPENJSON({keys}) WITH (Digest char(64) '$') k ON k.Digest=l.Digest
            """).AsTracking().ToDictionaryAsync(x => x.Digest, token);

        foreach ((string pattern, string digest) in digests.OrderBy(pair => pair.Value, StringComparer.Ordinal))
        {
            if (!existing.TryGetValue(digest, out EventLayout? layout))
            {
                // A different Agent may have discovered this layout concurrently.
                layout = await db.EventLayouts.FromSql($"""
                    SELECT * FROM logs.EventLayouts WITH (UPDLOCK, HOLDLOCK)
                    WHERE Digest=CONVERT(char(64),{digest})
                    """).AsTracking().SingleOrDefaultAsync(token);
                if (layout is null)
                    layout = db.EventLayouts.Add(new EventLayout { Digest = digest, Pattern = pattern }).Entity;
            }
            if (!string.Equals(layout.Pattern, pattern, StringComparison.Ordinal)) continue;
            foreach ((HostLog log, string values) in groups[pattern]) log.Pack(layout, values);
        }
    }

    internal static IQueryable<HostLog> Search(IQueryable<HostLog> query, string search)
    {
        // A match spanning a slot boundary must include an XML quote or angle bracket.
        if (search.AsSpan().ContainsAny("<>\"'\u001f"))
            return query.Where(x => (x.LayoutId == null ? x.Content :
                CentralLogsDbContext.ExpandWindowsEvent(x.Layout!.Pattern, x.EventValues!)).Contains(search)
                || x.Summary != null && x.Summary.Contains(search));

        return query.Where(x => x.Content.Contains(search) || x.Summary != null && x.Summary.Contains(search) ||
            x.LayoutId != null && (x.Layout!.Pattern.Contains(search) || Convert.ToString((object)x.EventValues!)!.Contains(search)));
    }
}
