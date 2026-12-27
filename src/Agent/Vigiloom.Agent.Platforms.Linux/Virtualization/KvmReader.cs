using System.Globalization;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Platforms.Linux.Processes;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Platforms.Linux.Virtualization;

public sealed class KvmReader
{
    private sealed record Counters(long? Cpu, int? Cores, long? Rx, long? Tx);
    private Dictionary<Guid, Counters> previous = [];
    private DateTimeOffset previousAt;

    public static bool Installed => File.Exists("/run/libvirt/virtqemud-sock-ro") || File.Exists("/run/libvirt/libvirt-sock-ro") ||
        File.Exists("/run/libvirt/virtqemud-sock") || File.Exists("/run/libvirt/libvirt-sock") ||
        File.Exists("/usr/sbin/virtqemud") || File.Exists("/usr/sbin/libvirtd");

    public async Task<IReadOnlyList<VirtualMachine>> ReadAsync(DateTimeOffset now, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            string list = await QueryAsync(["list", "--all", "--uuid", "--name"], token);
            string stats = string.IsNullOrWhiteSpace(list) ? "" :
                await QueryAsync(["domstats", "--raw", "--state", "--cpu-total", "--balloon", "--vcpu", "--interface", "--block"], token);
            try { return Parse(list, stats, now); }
            // A guest may migrate between commands. Retry the pair once, never publish a partial list.
            catch (InvalidDataException) when (attempt == 0 && !token.IsCancellationRequested) { }
        }
    }

    private static async Task<string> QueryAsync(string[] arguments, CancellationToken token)
    {
        (InventoryReadStatus status, string output) = await CommandReader.ReadAsync("/usr/bin/virsh",
            ["--readonly", "--connect", "qemu:///system", .. arguments], token, classifyAccess: true);
        return status switch
        {
            InventoryReadStatus.Complete => output,
            InventoryReadStatus.PermissionDenied => throw new UnauthorizedAccessException(),
            _ => throw new InvalidDataException("Cannot read libvirt domain statistics.")
        };
    }

    internal IReadOnlyList<VirtualMachine> Parse(string list, string stats, DateTimeOffset now)
    {
        Dictionary<string, Guid> ids = new(StringComparer.Ordinal);
        foreach (string line in list.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Length < 38 || !Guid.TryParseExact(line.AsSpan(0, 36), "D", out Guid id) ||
                !ids.TryAdd(line[36..].Trim(), id)) throw new InvalidDataException("Invalid libvirt identity.");
        }

        List<VirtualMachine> machines = new(ids.Count);
        Dictionary<Guid, Counters> current = new(ids.Count);
        double elapsed = (now - previousAt).TotalSeconds;
        using StringReader reader = new(stats);
        while (reader.ReadLine() is string header)
        {
            if (string.IsNullOrWhiteSpace(header)) continue;
            if (!header.StartsWith("Domain: '", StringComparison.Ordinal) || !header.EndsWith('\'') ||
                !ids.Remove(header[9..^1], out Guid id)) throw new InvalidDataException("Domain list changed during collection.");
            string name = header[9..^1];
            Dictionary<string, long> fields = new(StringComparer.Ordinal);
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                int split = line.IndexOf('=');
                if (split > 0 && long.TryParse(line.AsSpan(split + 1), CultureInfo.InvariantCulture, out long value) && value >= 0)
                    fields[line[..split].Trim()] = value;
            }
            long? Field(string key) => fields.TryGetValue(key, out long result) ? result : null;
            long? Sum(string kind, string field)
            {
                if (Field($"{kind}.count") is not long count || count == 0 || count > fields.Count) return null;
                long total = 0;
                for (int i = 0; i < count; i++)
                {
                    if (Field($"{kind}.{i}.{field}") is not long number) return null;
                    total = checked(total + number);
                }
                return total;
            }

            VmPower power = Field("state.state") switch
            {
                1 or 2 => VmPower.Running, 3 or 7 => VmPower.Paused, 5 => VmPower.Off, 6 => VmPower.Error, _ => VmPower.Unknown
            };
            int? cores = Field("vcpu.current") is > 0 and <= int.MaxValue ? (int?)Field("vcpu.current") : null;
            Counters counters = new(Field("cpu.time"), cores, Sum("net", "rx.bytes"), Sum("net", "tx.bytes"));
            previous.TryGetValue(id, out Counters? last);
            if (power == VmPower.Running) current.Add(id, counters);
            double? Rate(long? before, long? after) =>
                elapsed is > 0 and <= 3 * VmBatch.IntervalSeconds && power == VmPower.Running && after >= before
                    ? (after - before) / elapsed : null;
            double? cpu = cores == last?.Cores ? Rate(last?.Cpu, counters.Cpu) / (cores * 10_000_000d) : null;
            machines.Add(new(id, name, power, Processors: cores, CpuPercent: cpu > 100 ? 100 : cpu,
                MemoryBytes: checked(Field("balloon.current") * 1024), DiskCapacityBytes: Sum("block", "capacity"),
                ReceiveBytesPerSecond: Rate(last?.Rx, counters.Rx), SendBytesPerSecond: Rate(last?.Tx, counters.Tx)));
        }
        if (ids.Count != 0) throw new InvalidDataException("Incomplete libvirt snapshot.");
        previous = current;
        previousAt = now;
        return machines;
    }
}
