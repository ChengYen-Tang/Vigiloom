using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vigiloom.Contracts.Agent;

public enum Hypervisor { None, HyperV, Kvm }
public enum VmCollection { Complete, PermissionDenied, Failed }
public enum VmPower { Unknown, Running, Off, Paused, Saved, Error }

public sealed record VirtualMachine(Guid Id, string Name, VmPower Power, string? OperatingSystem = null,
    long? UptimeSeconds = null, int? Processors = null, double? CpuPercent = null,
    long? MemoryBytes = null, long? DiskCapacityBytes = null, double? ReceiveBytesPerSecond = null,
    double? SendBytesPerSecond = null);

public sealed record VmPerformance(DateTimeOffset At, double? CpuPercent, long? MemoryBytes,
    double? ReceiveBytesPerSecond, double? SendBytesPerSecond);

public sealed record VmOverview(VmBatch Snapshot, bool Stale, IReadOnlyList<VmPerformance> History);

public interface IVirtualMachineReader
{
    Task<VmOverview?> ReadAsync(Guid deviceId, Guid? vmId, int hours, CancellationToken token);
}

// One atomic host snapshot. Hypervisor UUIDs are opaque and scoped to the reporting Agent.
public sealed record VmBatch(int SchemaVersion, Guid BatchId, DateTimeOffset EnqueuedAt,
    [property: JsonRequired] Hypervisor Provider, [property: JsonRequired] VmCollection Status,
    IReadOnlyList<VirtualMachine> Items)
{
    public const int Version = 15;
    public const int IntervalSeconds = 60;
    private static readonly JsonSerializerOptions Options = AgentBatchJson.CreateOptions<VirtualMachine>();

    public byte[] Encode()
    {
        if (!Valid()) throw new ArgumentException("Invalid virtual machine snapshot.");
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(this, Options);
        return data.Length <= AgentBatchCodec.MaximumBytes ? data : throw new ArgumentException("Snapshot exceeds batch capacity.");
    }

    public static bool TryRead(ReadOnlySpan<byte> data, [NotNullWhen(true)] out VmBatch? batch)
    {
        batch = null;
        if (data.Length is 0 or > AgentBatchCodec.MaximumBytes) return false;
        try
        {
            VmBatch? value = JsonSerializer.Deserialize<VmBatch>(data, Options);
            if (value?.Valid() != true) return false;
            batch = value;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private bool Valid()
    {
        if (SchemaVersion != Version || BatchId.Version != 7 || EnqueuedAt == default || EnqueuedAt.Offset != TimeSpan.Zero ||
            !Enum.IsDefined(Provider) || !Enum.IsDefined(Status) || Items is null or { Count: > AgentBatchCodec.MaximumItems } ||
            Provider == Hypervisor.None && Status != VmCollection.Complete ||
            (Status != VmCollection.Complete || Provider == Hypervisor.None) && Items.Count != 0) return false;
        HashSet<Guid> ids = [];
        foreach (VirtualMachine vm in Items)
            if (vm is null || vm.Id == Guid.Empty || !ids.Add(vm.Id) || !Enum.IsDefined(vm.Power) ||
                !Label(vm.Name) || vm.OperatingSystem is not null && !Label(vm.OperatingSystem) ||
                vm.UptimeSeconds is < 0 || vm.Processors is <= 0 || vm.MemoryBytes is < 0 || vm.DiskCapacityBytes is < 0 ||
                !Rate(vm.CpuPercent) || vm.CpuPercent is > 100 || !Rate(vm.ReceiveBytesPerSecond) || !Rate(vm.SendBytesPerSecond))
                return false;
        return true;
    }

    private static bool Label(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);
    private static bool Rate(double? value) => value is null or >= 0 and <= double.MaxValue;
}
