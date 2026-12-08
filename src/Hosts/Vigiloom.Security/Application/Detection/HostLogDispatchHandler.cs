using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Security.Application.Intelligence.Sigma;
using Vigiloom.Security.Application.Detection.Correlation;
using Vigiloom.Security.Domain.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

/// <summary>Evaluates committed Agent events and stores results within the Outbox acknowledgement transaction.</summary>
internal sealed class HostLogDispatchHandler(IDbContextFactory<SecurityAnalysisDbContext> contexts, SigmaEnabledRules enabledRules,
    SigmaCatalog catalog, IHostLogReader logs, TimeProvider clock, INotificationWriter? notifications = null, IDetectionTimelineWriter? timeline = null) : IOutboxHandler
{
    public string MessageType => HostLogDispatch.MessageType;

    public async Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        HostLogDispatch? dispatch = JsonSerializer.Deserialize<HostLogDispatch>(message.Payload);
        if (dispatch is null || dispatch.AgentId.Version != 7 || dispatch.DeviceId.Version != 7 || dispatch.DeviceGeneration < 0 ||
            dispatch.MessageIds is not { Count: > 0 and <= AgentLogBatchCodec.MaximumItems } ||
            dispatch.MessageIds.Any(x => x.Version != 7) || dispatch.MessageIds.Distinct().Count() != dispatch.MessageIds.Count)
            throw new InvalidDataException("Invalid host log dispatch.");
        if (await DeviceHistoryDeletion.IsDeletedAsync(connection, transaction, dispatch.DeviceId, cancellationToken)) return;

        SigmaEnabledRuleSet? selection = await enabledRules.LoadAsync(cancellationToken);
        if (selection.Rules.Snapshot.Availability != SigmaAvailability.Ready)
        {
            await using SecurityAnalysisDbContext lookup = await contexts.CreateDbContextAsync(cancellationToken);
            if (await lookup.SigmaRuleActivations.AsNoTracking().AnyAsync(x => x.Enabled, cancellationToken))
                throw new InvalidOperationException("The active rule source is unavailable.");
            return;
        }
        IReadOnlyList<HostLogEntry> events = await logs.ReadAsync(dispatch.AgentId, dispatch.MessageIds, cancellationToken);
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
            .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        await using SecurityAnalysisDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, cancellationToken);
        if (!await SigmaEnabledRules.StillCurrentAsync(db, catalog, selection, cancellationToken))
            throw new InvalidOperationException("The rule selection changed during evaluation.");

        Guid[] eventIds = dispatch.MessageIds.ToArray();
        Guid[] testIds = selection.Versions.Select(x => x.TestId).ToArray();
        HashSet<(Guid MessageId, Guid TestId, string Version)>? existing = (await db.SigmaDetectionResults.AsNoTracking()
            .Where(x => x.AgentId == dispatch.AgentId && eventIds.Contains(x.MessageId) && testIds.Contains(x.TestId))
            .Select(x => new { x.MessageId, x.TestId, x.ActivationVersion }).ToArrayAsync(cancellationToken))
            .Select(x => (x.MessageId, x.TestId, Version: Convert.ToBase64String(x.ActivationVersion))).ToHashSet();
        HashSet<(Guid MessageId, int Kind)>? existingGaps = (await db.SigmaEventGaps.AsNoTracking()
            .Where(x => x.AgentId == dispatch.AgentId && eventIds.Contains(x.MessageId))
            .Select(x => new { x.MessageId, x.Kind }).ToArrayAsync(cancellationToken))
            .Select(x => (x.MessageId, x.Kind)).ToHashSet();
        Dictionary<string, (SigmaEnabledRuleVersion Rule, string Encoded)> versions = selection.Versions.ToDictionary(x => x.Path, x => (Rule: x, Encoded: Convert.ToBase64String(x.Version)), StringComparer.Ordinal);
        Dictionary<string, IReadOnlyList<SigmaRuleException>> exceptions = selection.Versions.ToDictionary(x => x.Path, x => x.Exceptions, StringComparer.Ordinal);
        HashSet<Guid>? present = events.Select(x => x.MessageId).ToHashSet();
        DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
        int pending = 0;
        List<NotificationRequest> pendingNotifications = new();
        List<EventTimelineEntry> pendingTimeline = new();
        foreach (Guid missing in eventIds.Where(x => !present.Contains(x) && !existingGaps.Contains((x, 1))))
        {
            db.SigmaEventGaps.Add(new SigmaEventGap { AgentId = dispatch.AgentId, DeviceId = dispatch.DeviceId,
                DeviceGeneration = dispatch.DeviceGeneration, MessageId = missing, Kind = 1, RecordedAt = now });
            await FlushIfFullAsync();
        }
        foreach (HostLogEntry? log in events)
        {
            if (selection.UnavailablePaths.Count != 0 && existingGaps.Add((log.MessageId, 2)))
            {
                db.SigmaEventGaps.Add(new SigmaEventGap { AgentId = dispatch.AgentId, DeviceId = dispatch.DeviceId,
                    DeviceGeneration = dispatch.DeviceGeneration, MessageId = log.MessageId, Kind = 2, RecordedAt = now });
                await FlushIfFullAsync();
            }
            SigmaEventEvaluation evaluation = SigmaEvaluator.Evaluate(selection.Rules, log, cancellationToken, exceptions);
            foreach (SigmaRuleObservation? rule in evaluation.Rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rule.Result == SigmaMatch.No) continue;
                (SigmaEnabledRuleVersion version, string encoded) = versions[rule.Source.Path];
                if (!existing.Add((log.MessageId, version.TestId, encoded))) continue;
                db.SigmaDetectionResults.Add(new SigmaDetectionResult { AgentId = dispatch.AgentId, DeviceId = dispatch.DeviceId,
                    DeviceGeneration = dispatch.DeviceGeneration, MessageId = log.MessageId, ActivationId = version.Id,
                    TestId = version.TestId, ActivationVersion = version.Version, Result = (int)rule.Result, OccurredAt = log.OccurredAt,
                    ReceivedAt = log.ReceivedAt, EvaluatedAt = now });
                if (timeline is not null)
                    pendingTimeline.Add(new("sigma", log.ReceivedAt, dispatch.DeviceId, "device",
                        rule.Result == SigmaMatch.Yes ? $"行為規則命中：{rule.Source.Path}" : $"行為規則未評估：{rule.Source.Path}",
                        $"版本 {selection.Rules.Snapshot.RevisionId:D}；事件 {dispatch.AgentId:D}/{log.MessageId:D}",
                        $"/devices/{dispatch.DeviceId:D}/host-logs/{dispatch.AgentId:D}/{log.MessageId:D}", $"/events/rules/{version.TestId:D}"));
                if (notifications is not null && rule.Result == SigmaMatch.Yes)
                    pendingNotifications.Add(SigmaNotification.Create(dispatch.DeviceId, log, rule.Source, version));
                await FlushIfFullAsync();
            }
        }
        await FlushAsync();
        foreach (SigmaCorrelationEntry? rule in selection.Rules.Correlations)
            await new CorrelationDispatch(logs, notifications, timeline).HandleAsync(db, rule, versions[rule.Source.Path].Rule,
                selection.Rules.Snapshot.RevisionId, dispatch, events, now, cancellationToken);

        async Task FlushIfFullAsync()
        {
            if (++pending < 200) return;
            await FlushAsync();
        }

        async Task FlushAsync()
        {
            await db.SaveChangesAsync(cancellationToken);
            if (notifications is not null && pendingNotifications.Count != 0)
                await notifications.WriteBatchAsync(pendingNotifications, connection, transaction, cancellationToken);
            if (timeline is not null && pendingTimeline.Count != 0)
                await timeline.WriteAsync(db, pendingTimeline, cancellationToken);
            pendingNotifications.Clear();
            pendingTimeline.Clear();
            db.ChangeTracker.Clear();
            pending = 0;
        }
    }
}
