using System.Data;
using System.Data.Common;
using System.Text.Json;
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
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        // RowId breaks ties between equal timestamps. Keep the order within each log batch.
        command.CommandText = """
            INSERT [operations].[TimelineRecords]
                ([MessageId], [LocalLogRowId], [Source], [Time], [ResourceId], [ResourceKind], [Summary], [Evidence], [Link], [RuleLink])
            SELECT [MessageId], [LocalLogRowId], [Source], [Time], [ResourceId], [ResourceKind], [Summary], [Evidence], [Link], [RuleLink]
            FROM OPENJSON(@rows) WITH (
                [Ordinal] int, [MessageId] uniqueidentifier, [LocalLogRowId] bigint, [Source] nvarchar(max), [Time] datetimeoffset(7),
                [ResourceId] uniqueidentifier, [ResourceKind] nvarchar(max), [Summary] nvarchar(max),
                [Evidence] nvarchar(max), [Link] nvarchar(max), [RuleLink] nvarchar(max))
            ORDER BY [Ordinal];
            """;
        SqlParameter rows = new("@rows", SqlDbType.NVarChar, -1);
        command.Parameters.Add(rows);
        foreach ((EventTimelineEntry Entry, long LogRowId)[] batch in entries.Chunk(500))
        {
            token.ThrowIfCancellationRequested();
            rows.Value = JsonSerializer.Serialize(batch.Select(static (item, ordinal) => new
            {
                Ordinal = ordinal, MessageId = Guid.CreateVersion7(), LocalLogRowId = item.LogRowId, item.Entry.Source,
                Time = item.Entry.Time.ToUniversalTime(), item.Entry.ResourceId, item.Entry.ResourceKind,
                item.Entry.Summary, item.Entry.Evidence, item.Entry.Link, item.Entry.RuleLink
            }));
            try { await command.ExecuteNonQueryAsync(token); }
            catch (SqlException exception)
            {
                token.ThrowIfCancellationRequested();
                throw new DbUpdateException("Failed to append local log timeline records.", exception);
            }
        }
    }

    public async Task AppendAsync(EventTimelineDelivery delivery, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        ValidateDelivery(delivery);
        await using OperationsDbContext db = new(Options(connection));
        await db.Database.UseTransactionAsync(transaction, token);
        if (delivery.TraceId is not null) await LockTraceWritesAsync(db, token);
        if (delivery.Entry.ResourceKind == "service" &&
            (await ApplicationHistoryDeletion.FindDeletedAsync(db, [delivery.Entry.ResourceId], token)).Length != 0) return;
        await AppendCoreAsync(db, delivery, token);
    }

    internal async Task AppendBatchAsync(EventTimelineDelivery[] deliveries, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        if (deliveries.Length == 0) return;
        await using OperationsDbContext db = new(Options(connection));
        await db.Database.UseTransactionAsync(transaction, token);
        if (Array.Exists(deliveries, static delivery => delivery?.TraceId is not null)) await LockTraceWritesAsync(db, token);
        foreach (EventTimelineDelivery delivery in deliveries) ValidateDelivery(delivery);
        Guid[] services = deliveries.Where(x => x.Entry.ResourceKind == "service").Select(x => x.Entry.ResourceId).Distinct().ToArray();
        HashSet<Guid> deleted = services.Length == 0 ? [] : (await ApplicationHistoryDeletion.FindDeletedAsync(db, services, token)).ToHashSet();
        foreach (EventTimelineDelivery delivery in deliveries)
        {
            if (deleted.Contains(delivery.Entry.ResourceId)) continue;
            await AppendCoreAsync(db, delivery, token);
            db.ChangeTracker.Clear();
        }
    }

    // Trace batches hold correlation-index ranges until commit. Take this lock before any timeline row locks
    // so trace writers cannot hold one index range while waiting for another across batches or service replicas.
    private static Task<int> LockTraceWritesAsync(OperationsDbContext db, CancellationToken token) => db.Database.ExecuteSqlRawAsync("""
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.Timeline.TraceWrites', @LockMode = 'Exclusive',
            @LockOwner = 'Transaction', @LockTimeout = 5000;
        IF @result < 0 THROW 51000, 'Trace timeline writes are temporarily busy.', 1;
        """, token);

    private static void ValidateDelivery(EventTimelineDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        EventTimelineEntry entry = delivery.Entry;
        if (delivery.MessageId.Version != 7 || entry is null || entry.ResourceId.Version != 7 || entry.Time == default ||
            !TimelineReader.ValidSourceKind(entry.Source, entry.ResourceKind) ||
            entry.Summary is null || entry.Evidence is null || entry.Link is null ||
            (delivery.InstanceId is Guid owner && (owner.Version != 7 || delivery.TraceId is null)) ||
            (delivery.TraceId is { } traceId && (entry.Source != "service-trace" || traceId.Length != 16 || traceId.AsSpan().IndexOfAnyExcept((byte)0) < 0)))
            throw new ArgumentException("Invalid timeline event.", nameof(delivery));
    }

    private static async Task AppendCoreAsync(OperationsDbContext db, EventTimelineDelivery delivery, CancellationToken token)
    {
        EventTimelineEntry entry = delivery.Entry;
        if (delivery.TraceId is byte[] correlation)
        {
            await AppendTraceAsync(db, delivery, correlation, token);
            return;
        }
        if (entry.ResourceKind == "device" && await DeviceHistoryDeletion.IsDeletedAsync(db, entry.ResourceId, token)) return;
        TimelineRecord? existing = await LockMessageAsync(db, delivery.MessageId, token);
        if (existing is not null)
        {
            EnsureSameMessage(existing, delivery);
            return;
        }
        TimelineRecord record = new() { MessageId = delivery.MessageId, Source = entry.Source, Time = entry.Time.ToUniversalTime(),
            ResourceId = entry.ResourceId, ResourceKind = entry.ResourceKind, Summary = entry.Summary, Evidence = entry.Evidence,
            Link = entry.Link, RuleLink = entry.RuleLink };
        db.TimelineRecords.Add(record);
        await db.SaveChangesAsync(token);
    }

    private static async Task AppendTraceAsync(OperationsDbContext db, EventTimelineDelivery delivery, byte[] correlation, CancellationToken token)
    {
        TimelineRecord? trace = await InsertTraceOrReadExistingAsync(db, delivery, correlation, token);
        if (trace is null) return;

        // A previous-version writer might have committed this message while we waited for its trace key.
        TimelineRecord? replay = trace.MessageId == delivery.MessageId ? trace : await db.TimelineRecords.FromSql($"""
            SELECT * FROM [operations].[TimelineRecords] WITH (UPDLOCK, INDEX(IX_TimelineRecords_MessageId), FORCESEEK)
            WHERE [MessageId] = {delivery.MessageId}
            """).AsNoTracking().SingleOrDefaultAsync(token);
        if (replay is not null)
        {
            EnsureSameMessage(replay, delivery);
            return;
        }
        if (IsTraceUpgrade(trace.Summary, delivery.Entry.Summary)) trace.Summary = delivery.Entry.Summary;
        IQueryable<TraceFailureInstance> owners = db.Set<TraceFailureInstance>().Where(x => x.TimelineRowId == trace.RowId);
        // No owners means the trace includes unattributed or legacy evidence.
        if (delivery.InstanceId is not Guid contributor)
            await owners.ExecuteDeleteAsync(token);
        else if (await owners.AnyAsync(token) && !await owners.AnyAsync(x => x.InstanceId == contributor, token))
            db.Add(new TraceFailureInstance { TimelineRowId = trace.RowId, InstanceId = contributor });
        await db.SaveChangesAsync(token);
    }

    private static async Task<TimelineRecord?> InsertTraceOrReadExistingAsync(OperationsDbContext db, EventTimelineDelivery delivery,
        byte[] correlation, CancellationToken token)
    {
        EventTimelineEntry entry = delivery.Entry;
        SqlParameter traceKey = new("@traceId", SqlDbType.Binary, 16) { Value = correlation };
        SqlParameter instanceKey = new("@instanceId", SqlDbType.UniqueIdentifier) { Value = (object?)delivery.InstanceId ?? DBNull.Value };
        // Hold the deletion fence, message lock and filtered trace key in the caller's transaction.
        await using IAsyncEnumerator<TimelineRecord> rows = db.TimelineRecords.FromSql($"""
            SET NOCOUNT ON;
            DECLARE @existing bigint;
            DECLARE @instance uniqueidentifier = {instanceKey}, @message uniqueidentifier = {delivery.MessageId},
                @service uniqueidentifier = {entry.ResourceId}, @trace binary(16) = {traceKey};
            IF @instance IS NULL OR NOT EXISTS
                (SELECT 1 FROM [operations].[DeletedServiceInstances] WITH (HOLDLOCK) WHERE [InstanceId] = @instance)
            BEGIN
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = {MessageLock(delivery.MessageId)}, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 5000;
                IF @result < 0 THROW 51000, 'Timeline message is temporarily busy.', 1;

                SELECT @existing = [RowId] FROM [operations].[TimelineRecords]
                    WITH (UPDLOCK, INDEX(IX_TimelineRecords_MessageId), FORCESEEK) WHERE [MessageId] = @message;
                IF @existing IS NULL
                    SELECT @existing = [RowId] FROM [operations].[TimelineRecords]
                        WITH (UPDLOCK, HOLDLOCK, INDEX(IX_TimelineRecords_ResourceId_TraceId), FORCESEEK)
                        WHERE [ResourceId] = @service AND [TraceId] = @trace AND [TraceId] IS NOT NULL;
                IF @existing IS NULL
                BEGIN
                    INSERT [operations].[TimelineRecords]
                        ([MessageId], [Source], [Time], [ResourceId], [ResourceKind], [Summary], [Evidence], [Link], [RuleLink], [TraceId])
                    VALUES (@message, {entry.Source}, {entry.Time.ToUniversalTime()}, @service, {entry.ResourceKind},
                        {entry.Summary}, {entry.Evidence}, {entry.Link}, {entry.RuleLink}, @trace);
                    IF @instance IS NOT NULL
                        INSERT [operations].[TraceFailureInstances] ([TimelineRowId], [InstanceId])
                        VALUES (CONVERT(bigint, SCOPE_IDENTITY()), @instance);
                END
            END;
            SELECT * FROM [operations].[TimelineRecords] WITH (UPDLOCK) WHERE [RowId] = @existing;
            """).AsAsyncEnumerable().GetAsyncEnumerator(token);
        return await rows.MoveNextAsync() ? rows.Current : null;
    }

    private static async Task<TimelineRecord?> LockMessageAsync(OperationsDbContext db, Guid messageId, CancellationToken token)
    {
        // A missing MessageId must not lock the index gap where unrelated local logs are inserted.
        await using IAsyncEnumerator<TimelineRecord> rows = db.TimelineRecords.FromSql($"""
            SET NOCOUNT ON;
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = {MessageLock(messageId)}, @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 5000;
            IF @result < 0 THROW 51000, 'Timeline message is temporarily busy.', 1;
            SELECT * FROM [operations].[TimelineRecords] WITH (UPDLOCK, INDEX(IX_TimelineRecords_MessageId), FORCESEEK)
            WHERE [MessageId] = {messageId};
            """).AsNoTracking().AsAsyncEnumerable().GetAsyncEnumerator(token);
        return await rows.MoveNextAsync() ? rows.Current : null;
    }

    private static string MessageLock(Guid messageId) => $"Vigiloom.Timeline.MessageId:{messageId:D}";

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
