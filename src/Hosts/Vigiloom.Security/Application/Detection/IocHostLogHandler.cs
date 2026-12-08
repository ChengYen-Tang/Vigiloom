using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Security.Application.Intelligence.SignatureBase;
using Vigiloom.Security.Domain.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

/// <summary>Matches received host events against the selected IOC source.</summary>
internal sealed class IocHostLogHandler(IIocSource source, IHostLogReader logs, TimeProvider clock,
    ILogger<IocHostLogHandler> logger, INotificationWriter? notifications = null, IDetectionTimelineWriter? timeline = null) : IOutboxHandler
{
    public string MessageType => HostLogDispatch.IocMessageType;

    public async Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        HostLogDispatch? dispatch = JsonSerializer.Deserialize<HostLogDispatch>(message.Payload);
        if (dispatch is null || dispatch.AgentId.Version != 7 || dispatch.DeviceId.Version != 7 ||
            dispatch.MessageIds is not { Count: > 0 and <= AgentLogBatchCodec.MaximumItems } ||
            dispatch.MessageIds.Any(x => x.Version != 7)) throw new InvalidDataException("Invalid host log dispatch.");
        if (await DeviceHistoryDeletion.IsDeletedAsync(connection, transaction, dispatch.DeviceId, cancellationToken)) return;

        IocSourceSnapshot selection = await source.GetActiveAsync(cancellationToken);
        if (selection.Availability == IocSourceAvailability.Disabled) return;
        if (selection.Availability != IocSourceAvailability.Ready || selection.SourceId is not { } sourceId ||
            selection.RevisionId is not { } revisionId || selection.ActivationVersion is null)
        {
            if (!await IsEnabledAsync()) return;
            logger.LogWarning("IOC source is unavailable: {Status}.", selection.Availability);
            throw new InvalidOperationException("The active IOC source is unavailable.");
        }
        IocSourceFile hashes = await source.ReadFileAsync(selection, IocSourceEligibility.HashPath, cancellationToken);
        IocSourceFile addresses = await source.ReadFileAsync(selection, IocSourceEligibility.C2Path, cancellationToken);
        if (hashes.Availability != IocSourceAvailability.Ready || addresses.Availability != IocSourceAvailability.Ready ||
            hashes.Content is null || addresses.Content is null)
        {
            if (!await IsEnabledAsync()) return;
            logger.LogWarning("IOC source changed or became unavailable while reading its files.");
            throw new InvalidOperationException("The IOC source changed or became unavailable.");
        }
        IReadOnlyList<HostLogEntry> events = await logs.ReadAsync(dispatch.AgentId, dispatch.MessageIds, cancellationToken);
        IocMatcher matcher = new(hashes.Content, addresses.Content);
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
            .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        await using SecurityAnalysisDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, cancellationToken);
        Domain.Intelligence.IntelligenceSource? current = await db.IntelligenceSources.FromSqlInterpolated($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceId}")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        Domain.Intelligence.IntelligenceActivation? active = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == sourceId, cancellationToken);
        if (current is null || !current.Enabled || !current.IocDetectionEnabled) return;
        if (active is null || active.RevisionId != revisionId || Convert.ToBase64String(active.Version) != selection.ActivationVersion)
            throw new InvalidOperationException("The active IOC source changed during evaluation.");
        Guid[] messageIds = dispatch.MessageIds.ToArray();
        HashSet<(Guid MessageId, string Kind, int SourceLine, string Field)>? existing = (await db.IocDetections.AsNoTracking()
            .Where(x => x.AgentId == dispatch.AgentId && x.RevisionId == revisionId && messageIds.Contains(x.MessageId))
            .Select(x => new { x.MessageId, x.Kind, x.SourceLine, x.Field }).ToArrayAsync(cancellationToken))
            .Select(x => (x.MessageId, x.Kind, x.SourceLine, x.Field)).ToHashSet();
        DateTimeOffset now = clock.GetUtcNow();
        List<NotificationRequest> notices = new();
        List<EventTimelineEntry> timelineEntries = new();
        foreach (HostLogEntry? log in events)
        {
            foreach (IocMatch? match in matcher.Match(HostEventDecoder.Decode(log)).Distinct())
            {
                if (!existing.Add((log.MessageId, match.Kind, match.SourceLine, match.Field))) continue;
                db.IocDetections.Add(new IocDetection
                {
                    AgentId = dispatch.AgentId, DeviceId = dispatch.DeviceId, MessageId = log.MessageId,
                    SourceId = sourceId, RevisionId = revisionId, Kind = match.Kind, Value = match.Value,
                    Field = match.Field, SourceLine = match.SourceLine, OccurredAt = log.OccurredAt,
                    ReceivedAt = log.ReceivedAt, EvaluatedAt = now
                });
                if (timeline is not null)
                {
                    timelineEntries.Add(new("ioc", log.ReceivedAt, dispatch.DeviceId, "device",
                        $"IOC 比對線索：{match.Kind} {match.Value}", $"版本 {revisionId:D}；事件 {dispatch.AgentId:D}/{log.MessageId:D}",
                        $"/devices/{dispatch.DeviceId:D}"));
                    if (timelineEntries.Count == 8)
                    {
                        await timeline.WriteAsync(db, timelineEntries, cancellationToken);
                        timelineEntries.Clear();
                    }
                }
                if (notifications is not null)
                    notices.Add(new(Guid.CreateVersion7(), "ioc", log.OccurredAt ?? log.ReceivedAt, "IOC match",
                        $"{match.Kind}: {match.Value}; Field: {match.Field}; Intelligence version: {revisionId:D}; Event: {log.AgentId:D}/{log.MessageId:D}. Further investigation is required.",
                        ResourceId: dispatch.DeviceId, EvidenceOwnerId: log.AgentId, EvidenceId: log.MessageId));
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        if (timeline is not null && timelineEntries.Count > 0)
            await timeline.WriteAsync(db, timelineEntries, cancellationToken);
        if (notifications is not null && notices.Count > 0)
            foreach (NotificationRequest[]? batch in notices.Chunk(200)) await notifications.WriteBatchAsync(batch, connection, transaction, cancellationToken);

        async Task<bool> IsEnabledAsync()
        {
            await using SqlCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT TOP (1) 1 FROM [security].[IntelligenceSources] WHERE [Key] = 'signature-base' AND [Enabled] = 1 AND [IocDetectionEnabled] = 1";
            return await command.ExecuteScalarAsync(cancellationToken) is not null;
        }
    }
}
