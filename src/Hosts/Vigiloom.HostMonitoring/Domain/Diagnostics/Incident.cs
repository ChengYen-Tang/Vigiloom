using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.HostMonitoring.Domain.Diagnostics;

internal sealed class Incident
{
    public Guid Id { get; init; }
    public long RowId { get; private set; }
    public Guid AgentId { get; init; }
    public Guid DeviceId { get; init; }
    public DateTimeOffset FirstAt { get; init; }
    public DateTimeOffset LastAt { get; set; }
    public AgentCondition Condition { get; init; }
    public required string Fingerprint { get; init; }
    public bool Manual { get; init; }
    public int Occurrences { get; set; }
    public DateTimeOffset? StoredAt { get; set; }
    public int PackageBytes { get; set; }
    public bool SummaryOnly { get; set; }
}
