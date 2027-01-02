using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Mcp.Tools.Virtualization;

internal sealed record GuestList(string Provider, string Status, DateTimeOffset? ObservedAt, bool Stale, Page<VirtualMachine>? Guests);
internal sealed record EsxiCheck(EsxiStatus Status, DateTimeOffset? CheckedAt, DateTimeOffset? ObservedAt, bool Stale);
internal sealed record EsxiHost(EsxiCheck Check, HostInventory? Inventory);
internal sealed record HostInventory(string Name, string? Product, string? Vendor, string? Model, string? Processor,
    int? Cores, long? MemoryBytes, long? UptimeSeconds, bool Partial, Page<NetworkAdapterInfo> Physical,
    Page<NetworkAdapterInfo> Kernel, Page<EsxiDatastore> Datastores, Page<EsxiService>? Services);
internal sealed record EsxiReading(DateTimeOffset Time, double? CpuPercent, long? MemoryUsedBytes, EsxiTraffic? Traffic);
internal sealed record EsxiActivity(EsxiCheck Check, EsxiStatus? ProcessStatus, EsxiStatus? CpuStatus,
    EsxiStatus? ListenerStatus, Page<EsxiProcess>? Processes, Page<EsxiListener>? Listeners);
internal sealed record EsxiLine(string Source, string Text);
internal sealed record EsxiLogTail(EsxiCheck Check, EsxiStatus? LogStatus, Page<EsxiLine>? Lines);
