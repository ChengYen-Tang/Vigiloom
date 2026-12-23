namespace Vigiloom.Contracts.Operations;

public sealed record ScheduleInfo(string Id, string Cron, string TimeZone, string? Queue, DateTime? NextRunUtc,
    string? LastJobId, string? LastState);

public sealed record ScheduledRun(string JobId, string State, DateTime CreatedUtc);

public enum ScheduleAction { Trigger, Remove, Requeue, Delete }

public sealed record ScheduleCommand(ScheduleAction Action, string Id, Guid ActorId);

public sealed record ScheduleResult(bool Accepted, string? JobId);
