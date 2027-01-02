using Vigiloom.Contracts.Services;

namespace Vigiloom.Contracts.Workspace;

public sealed record HostLoad(Guid DeviceId, double? Cpu, DateTimeOffset? CpuAt, double? Memory, DateTimeOffset? MemoryAt,
    double? Disk, DateTimeOffset? DiskAt, string? Volume, double? FreeBytes, string Name = "");

public sealed record ServiceStability(Guid Id, ServiceHealthState[] Cells, TimeSpan Affected, TimeSpan Observed, string Name = "");

public sealed record ServiceSummary(MonitoringChange[] Changes, ServiceStability[]? Stability);

public sealed record OverviewInsights(DateTimeOffset From, DateTimeOffset Until, int RegisteredHosts,
    IReadOnlyList<HostLoad>? Hosts, IReadOnlyList<ServiceStability>? Services);
