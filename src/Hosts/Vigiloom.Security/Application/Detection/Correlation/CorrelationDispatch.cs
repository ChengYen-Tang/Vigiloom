using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Events;
using Vigiloom.Security.Domain.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection.Correlation;

/// <summary>Persists correlation state and results inside the caller's fenced Outbox transaction.</summary>
internal sealed class CorrelationDispatch(IHostLogReader logs, INotificationWriter? notifications = null, IDetectionTimelineWriter? timeline = null)
{
    internal async Task HandleAsync(SecurityAnalysisDbContext db, SigmaCorrelationEntry rule, SigmaEnabledRuleVersion version,
        Guid? revisionId, HostLogDispatch dispatch, IReadOnlyList<HostLogEntry> incoming, DateTimeOffset now, CancellationToken token)
    {
        CorrelationEventSet captured = await new CorrelationEventStore(logs).CaptureAsync(db, version, dispatch, incoming, now, rule.Plan.Rule.Window, token);
        IReadOnlyList<CorrelationObservation> observations;
        IReadOnlyDictionary<(Guid Agent, Guid Message), (Guid Device, long Generation)> devices;
        if (captured.CapacityExceeded)
        {
            Dictionary<Guid, HostLogEntry>? byId = incoming.ToDictionary(x => x.MessageId);
            observations = dispatch.MessageIds.Select(id =>
            {
                if (!byId.TryGetValue(id, out HostLogEntry? log))
                    log = new(dispatch.AgentId, id, Guid.Empty, AgentLogSourceKind.WindowsEvent, "", 1, null, now, "",
                        null, null, null, null, null, new(AgentLogGapReason.SourceUnavailable, null));
                return new CorrelationObservation(log, SigmaMatch.Unknown, null);
            }).ToArray();
            devices = dispatch.MessageIds.ToDictionary(id => (dispatch.AgentId, id), _ => (dispatch.DeviceId, dispatch.DeviceGeneration));
        }
        else
        {
            CorrelationEvaluationResult evaluated = CorrelationEvaluation.Evaluate(rule.Plan, captured.Events, CorrelationEventStore.MaximumLateness,
                CorrelationEventStore.MaximumFutureSkew, CorrelationEventStore.MaximumEvents, token, version.Exceptions);
            observations = CorrelationEvaluation.ApplyCoverage(evaluated, rule.Plan.Rule.Window,
                captured.CompleteSince, captured.IncompleteUntil).Observations;
            devices = captured.References.ToDictionary(x => (x.AgentId, x.MessageId), x => (x.DeviceId, x.DeviceGeneration));
        }

        Dictionary<(Guid Agent, Guid Message), SigmaDetectionResult> existing = new();
        List<NotificationRequest> pendingNotifications = new();
        List<EventTimelineEntry> pendingTimeline = new();
        foreach (IGrouping<Guid, CorrelationObservation>? group in observations.GroupBy(x => x.Event.AgentId))
        {
            foreach (Guid[]? chunk in group.Select(x => x.Event.MessageId).Chunk(AgentLogBatchCodec.MaximumItems))
            {
                SigmaDetectionResult[] rows = await db.SigmaDetectionResults.Where(x => x.AgentId == group.Key && chunk.Contains(x.MessageId) &&
                    x.TestId == version.TestId && x.ActivationVersion == version.Version).ToArrayAsync(token);
                foreach (SigmaDetectionResult? row in rows) existing.Add((row.AgentId, row.MessageId), row);
            }
        }
        // A correlation can also update findings belonging to earlier events from another device.
        Dictionary<Guid, bool> deletedDevices = new() { [dispatch.DeviceId] = false };
        foreach (CorrelationObservation observation in observations)
        {
            token.ThrowIfCancellationRequested();
            if (observation.Result == SigmaMatch.No) continue;
            HostLogEntry log = observation.Event;
            (Guid AgentId, Guid MessageId) key = (log.AgentId, log.MessageId);
            (Guid Device, long Generation) device = devices[key];
            if (!deletedDevices.TryGetValue(device.Device, out bool deleted))
            {
                deleted = await DeviceHistoryDeletion.IsDeletedAsync(db, device.Device, token);
                deletedDevices.Add(device.Device, deleted);
            }
            if (deleted) continue;
            if (existing.TryGetValue(key, out SigmaDetectionResult? previous))
            {
                if (previous.Result == (int)SigmaMatch.Unknown && observation.Result == SigmaMatch.Yes)
                {
                    previous.Result = (int)SigmaMatch.Yes;
                    previous.EvaluatedAt = now;
                    previous.CorrelationCount = observation.Match!.Count;
                    previous.CorrelationFirstAt = observation.Match.FirstEventAt;
                    previous.CorrelationLastAt = observation.Match.LastEventAt;
                    if (timeline is not null)
                        await AddTimelineAsync(log, previous.DeviceId, SigmaMatch.Yes, true);
                    if (notifications is not null)
                        pendingNotifications.Add(SigmaNotification.Create(previous.DeviceId, log, rule.Source, version));
                }
                continue;
            }
            db.SigmaDetectionResults.Add(new SigmaDetectionResult { AgentId = log.AgentId, MessageId = log.MessageId,
                DeviceId = device.Device, DeviceGeneration = device.Generation, ActivationId = version.Id, TestId = version.TestId,
                ActivationVersion = version.Version, Result = (int)observation.Result, OccurredAt = log.OccurredAt,
                ReceivedAt = log.ReceivedAt, EvaluatedAt = now, CorrelationCount = observation.Match?.Count,
                CorrelationFirstAt = observation.Match?.FirstEventAt, CorrelationLastAt = observation.Match?.LastEventAt });
            if (timeline is not null) await AddTimelineAsync(log, device.Device, observation.Result, false);
            if (notifications is not null && observation.Result == SigmaMatch.Yes)
                pendingNotifications.Add(SigmaNotification.Create(device.Device, log, rule.Source, version));
        }
        await db.SaveChangesAsync(token);
        if (timeline is not null && pendingTimeline.Count != 0) await timeline.WriteAsync(db, pendingTimeline, token);
        if (notifications is not null && pendingNotifications.Count != 0)
            foreach (NotificationRequest[]? batch in pendingNotifications.Chunk(200))
                await notifications.WriteBatchAsync(batch, db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(), token);
        db.ChangeTracker.Clear();

        async Task AddTimelineAsync(HostLogEntry log, Guid deviceId, SigmaMatch result, bool updated)
        {
            string title = updated ? "行為規則後續命中" : result == SigmaMatch.Yes ? "行為規則命中" : "行為規則未評估";
            string evidence = $"{(updated ? "先前未評估；" : "")}版本 {revisionId:D}；事件 {log.AgentId:D}/{log.MessageId:D}";
            pendingTimeline.Add(new("sigma", updated ? now : log.ReceivedAt, deviceId, "device", $"{title}：{rule.Source.Path}", evidence,
                $"/devices/{deviceId:D}/host-logs/{log.AgentId:D}/{log.MessageId:D}", $"/events/rules/{version.TestId:D}"));
            if (pendingTimeline.Count < 128) return;
            await timeline!.WriteAsync(db, pendingTimeline, token);
            pendingTimeline.Clear();
        }
    }
}
