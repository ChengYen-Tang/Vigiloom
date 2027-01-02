namespace Vigiloom.Contracts.Agent.Diagnostics;

public sealed record WatchdogView(Guid AgentId, DateTimeOffset ReceivedAt, string Version, ServiceSample Sample,
    Guid? CommandId, DateTimeOffset? RequestedAt, bool Restart, bool? Succeeded, IncidentView[] History, bool More);

public sealed record IncidentView(Guid Id, DateTimeOffset FirstAt, DateTimeOffset LastAt,
    AgentCondition Condition, bool Manual, int Occurrences, int AffectedDevices, int PackageBytes, bool SummaryOnly);

public interface IWatchdogReader
{
    Task<WatchdogView?> ReadAsync(Guid deviceId, int page, CancellationToken token);
}
