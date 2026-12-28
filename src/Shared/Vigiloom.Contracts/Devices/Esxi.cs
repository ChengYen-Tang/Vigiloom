using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Devices;

public sealed record EsxiDatastore(string Name, bool? Shared, long? CapacityBytes, long? FreeBytes);
public sealed record EsxiService(string Key, string Label, bool? Running);
public sealed record EsxiTraffic(string Adapter, double? ReceivedBytesPerSecond, double? SentBytesPerSecond);

public sealed record EsxiInventory(string Name, string? Product, string? Vendor, string? Model, string? Processor,
    int? Cores, long? MemoryBytes, long? UptimeSeconds, NetworkAdapterInfo[] Physical, NetworkAdapterInfo[] Kernel,
    EsxiDatastore[] Datastores, EsxiService[]? Services, bool Partial);

public sealed record EsxiSample(DateTimeOffset Time, double? CpuPercent, long? MemoryUsedBytes, EsxiTraffic[] Traffic);
