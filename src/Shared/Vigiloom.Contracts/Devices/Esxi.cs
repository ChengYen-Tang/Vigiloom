namespace Vigiloom.Contracts.Devices;

public sealed class EsxiLogin
{
    public required string Username { get; init; }
    public required string Password { get; init; }
    public bool IsValid() => !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrEmpty(Password);
}

public sealed record EsxiTarget(Guid DeviceId, string Address, byte[] Version, byte[] Credentials)
{
    public const int PageSize = 128;
}

public enum EsxiStorage { Unknown, Local, Remote, Shared }
public sealed record EsxiDatastore(string Name, EsxiStorage Storage, long? CapacityBytes, long? FreeBytes);
public sealed record EsxiService(string Key, string Label, bool? Running);
public sealed record EsxiTraffic(string Adapter, double? ReceivedBytesPerSecond, double? SentBytesPerSecond);

public sealed record EsxiInventory(string Name, string? Product, string? Vendor, string? Model, string? Processor,
    int? Cores, long? MemoryBytes, long? UptimeSeconds, NetworkAdapterInfo[] Physical, NetworkAdapterInfo[] Kernel,
    EsxiDatastore[] Datastores, EsxiService[]? Services, bool Partial);

public sealed record EsxiSample(DateTimeOffset Time, double? CpuPercent, long? MemoryUsedBytes, EsxiTraffic[] Traffic);
