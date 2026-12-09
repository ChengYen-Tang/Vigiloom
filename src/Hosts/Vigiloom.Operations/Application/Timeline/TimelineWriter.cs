using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Timeline;

/// <summary>Stores a source event summary in the caller's transaction.</summary>
public sealed class TimelineWriter
{
    /// <summary>Stores summaries for locally committed log records in the same transaction.</summary>
    public async Task AppendLocalAsync(IEnumerable<(EventTimelineEntry Entry, long LogRowId)> entries, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        DbContextOptions<OperationsDbContext> options = Options(connection);
        await using OperationsDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, token);
        foreach ((EventTimelineEntry Entry, long LogRowId)[]? batch in entries.Chunk(500))
        {
            foreach ((EventTimelineEntry entry, long logRowId) in batch)
                db.TimelineRecords.Add(new TimelineRecord { MessageId = Guid.CreateVersion7(), LocalLogRowId = logRowId, Source = entry.Source,
                    Time = entry.Time.ToUniversalTime(), ResourceId = entry.ResourceId, ResourceKind = entry.ResourceKind,
                    Summary = entry.Summary, Evidence = entry.Evidence, Link = entry.Link, RuleLink = entry.RuleLink });
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
        }
    }

    public async Task AppendAsync(EventTimelineDelivery delivery, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        EventTimelineEntry entry = delivery.Entry;
        if (delivery.MessageId.Version != 7 || entry is null || entry.ResourceId.Version != 7 || entry.Time == default ||
            !TimelineReader.ValidSourceKind(entry.Source, entry.ResourceKind) ||
            entry.Summary is null || entry.Evidence is null || entry.Link is null ||
            (delivery.InstanceId is Guid owner && (owner.Version != 7 || delivery.TraceId is null)) ||
            (delivery.TraceId is { } traceId && (entry.Source != "service-trace" || traceId.Length != 16 || traceId.AsSpan().IndexOfAnyExcept((byte)0) < 0)))
            throw new ArgumentException("Invalid timeline event.", nameof(delivery));
        await using OperationsDbContext db = new(Options(connection));
        await db.Database.UseTransactionAsync(transaction, token);
        if (delivery.InstanceId is Guid instanceId &&
            (await InstanceHistoryDeletion.FindDeletedAsync(db, [instanceId], token)).Length != 0) return;
        if (entry.ResourceKind == "device" && await DeviceHistoryDeletion.IsDeletedAsync(db, entry.ResourceId, token)) return;
        TimelineRecord? existing = await LockMessageAsync(db, delivery.MessageId, token);
        if (existing is not null)
        {
            EnsureSameMessage(existing, delivery);
            return;
        }
        if (delivery.TraceId is byte[] correlation)
        {
            // The filtered unique key keeps this range lock off ordinary, uncorrelated log rows.
            SqlParameter traceKey = new("@traceId", SqlDbType.Binary, 16) { Value = correlation };
            TimelineRecord? trace = await db.TimelineRecords.FromSql($"""
                SELECT * FROM [operations].[TimelineRecords] WITH (UPDLOCK, HOLDLOCK, INDEX(IX_TimelineRecords_ResourceId_TraceId), FORCESEEK)
                WHERE [ResourceId] = {entry.ResourceId} AND [TraceId] = {traceKey} AND [TraceId] IS NOT NULL
                """).SingleOrDefaultAsync(token);
            if (trace is not null)
            {
                // A writer from before the message lock was introduced may have committed while we waited.
                TimelineRecord? raced = trace.MessageId == delivery.MessageId ? trace : await db.TimelineRecords.FromSql($"""
                    SELECT * FROM [operations].[TimelineRecords] WITH (UPDLOCK, INDEX(IX_TimelineRecords_MessageId), FORCESEEK)
                    WHERE [MessageId] = {delivery.MessageId}
                    """).AsNoTracking().SingleOrDefaultAsync(token);
                if (raced is not null)
                {
                    EnsureSameMessage(raced, delivery);
                    return;
                }
                if (IsTraceUpgrade(trace.Summary, entry.Summary)) trace.Summary = entry.Summary;
                IQueryable<TraceFailureInstance> owners = db.Set<TraceFailureInstance>().Where(x => x.TimelineRowId == trace.RowId);
                // No owners means the trace includes unattributed or legacy evidence.
                if (delivery.InstanceId is not Guid contributor)
                    await owners.ExecuteDeleteAsync(token);
                else if (await owners.AnyAsync(token) && !await owners.AnyAsync(x => x.InstanceId == contributor, token))
                    db.Add(new TraceFailureInstance { TimelineRowId = trace.RowId, InstanceId = contributor });
                await db.SaveChangesAsync(token);
                return;
            }
        }
        TimelineRecord record = new() { MessageId = delivery.MessageId, Source = entry.Source, Time = entry.Time.ToUniversalTime(),
            ResourceId = entry.ResourceId, ResourceKind = entry.ResourceKind, Summary = entry.Summary, Evidence = entry.Evidence,
            Link = entry.Link, RuleLink = entry.RuleLink, TraceId = delivery.TraceId };
        db.TimelineRecords.Add(record);
        await db.SaveChangesAsync(token);
        if (delivery.InstanceId is Guid firstContributor)
        {
            db.Add(new TraceFailureInstance { TimelineRowId = record.RowId, InstanceId = firstContributor });
            await db.SaveChangesAsync(token);
        }
    }

    private static async Task<TimelineRecord?> LockMessageAsync(OperationsDbContext db, Guid messageId, CancellationToken token)
    {
        // A missing MessageId must not lock the index gap where unrelated local logs are inserted.
        string resource = $"Vigiloom.Timeline.MessageId:{messageId:D}";
        await using IAsyncEnumerator<TimelineRecord> rows = db.TimelineRecords.FromSql($"""
            SET NOCOUNT ON;
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 5000;
            IF @result < 0 THROW 51000, 'Timeline message is temporarily busy.', 1;
            SELECT * FROM [operations].[TimelineRecords] WITH (UPDLOCK, INDEX(IX_TimelineRecords_MessageId), FORCESEEK)
            WHERE [MessageId] = {messageId};
            """).AsNoTracking().AsAsyncEnumerable().GetAsyncEnumerator(token);
        return await rows.MoveNextAsync() ? rows.Current : null;
    }

    private static void EnsureSameMessage(TimelineRecord existing, EventTimelineDelivery delivery)
    {
        EventTimelineEntry entry = delivery.Entry;
        if (existing.Source != entry.Source || existing.Time != entry.Time || existing.ResourceId != entry.ResourceId ||
            existing.ResourceKind != entry.ResourceKind ||
            (existing.Summary != entry.Summary && !(delivery.TraceId is not null &&
                IsTraceUpgrade(entry.Summary, existing.Summary))) || existing.Evidence != entry.Evidence ||
            existing.Link != entry.Link || existing.RuleLink != entry.RuleLink || !existing.TraceId.AsSpan().SequenceEqual(delivery.TraceId))
            throw new InvalidOperationException("A different timeline event already uses this message ID.");
    }

    private static bool IsTraceUpgrade(string current, string incoming) =>
        current == TraceTimelineSummary.Slow && incoming == TraceTimelineSummary.Failed;

    private static DbContextOptions<OperationsDbContext> Options(DbConnection connection) => new DbContextOptionsBuilder<OperationsDbContext>()
        .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
            .MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
}
