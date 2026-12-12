using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.HostLogs;

/// <summary>Reads committed source events for internal security processing.</summary>
public sealed class HostLogReader(IDbContextFactory<CentralLogsDbContext> contexts) : IHostLogReader
{
    public async Task<IReadOnlyList<HostLogEntry>> ReadAsync(Guid agentId, IReadOnlyCollection<Guid> messageIds, CancellationToken token)
    {
        if (agentId.Version != 7 || messageIds.Count > AgentLogBatchCodec.MaximumItems)
            throw new ArgumentException("Invalid Agent or event batch.");
        if (messageIds.Count == 0) return [];
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        var rows = await db.HostLogs.AsNoTracking().Where(x => x.AgentId == agentId && messageIds.Contains(x.MessageId))
            .Select(x => new { x.AgentId, x.MessageId, x.SourceId, x.SourceKind, x.SourceName, x.ParserVersion,
                x.OccurredAt, x.ReceivedAt, x.Content, x.Provider, x.EventId, x.Level, x.User, x.Process, x.GapReason, x.GapAffectedCount })
            .ToArrayAsync(token);
        return rows.Select(x => new HostLogEntry(x.AgentId, x.MessageId, x.SourceId, x.SourceKind, x.SourceName, x.ParserVersion,
            x.OccurredAt, x.ReceivedAt, x.Content, x.Provider, x.EventId, x.Level, x.User, x.Process,
            x.GapReason is { } reason ? new(reason, x.GapAffectedCount) : null)).ToArray();
    }
}
