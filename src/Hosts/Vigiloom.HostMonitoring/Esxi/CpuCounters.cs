using System.Globalization;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.HostMonitoring.Esxi;

// ESXTOP reports host-specific column order in CounterInfo. Only read Server and
// VCPU rows from the counter section, never the topology or group totals.
internal sealed class CpuCounters
{
    private readonly int timestamp, interval, id, name, valid, used, uptime;
    private readonly int fields;
    internal readonly record struct World(string Name, long Used, long Uptime);
    internal sealed record Sample(long Timestamp, long IntervalUsec, Dictionary<long, World> Worlds);

    private CpuCounters(string[] server, string[] cpu)
    {
        timestamp = Column(server, "TimeStampInUsec");
        interval = Column(server, "MinFetchIntervalInUsec");
        id = Column(cpu, "VCPUID");
        name = Column(cpu, "WorldName");
        valid = Column(cpu, "IsValid");
        used = Column(cpu, "UsedTimeInUsec");
        uptime = Column(cpu, "UpTimeInUsec");
        fields = Math.Max(server.Length, cpu.Length);

        static int Column(string[] columns, string key)
        {
            int index = Array.FindIndex(columns, field => field.StartsWith(key + ",", StringComparison.OrdinalIgnoreCase));
            return index >= 0 ? index : throw new HostException(HostFault.InvalidResponse);
        }
    }

    internal static CpuCounters Discover(string info)
    {
        string[] server = [], cpu = [];
        foreach (ReadOnlySpan<char> line in info.AsSpan().EnumerateLines())
        {
            if (line.StartsWith("|Server|")) server = line.ToString().Split('|');
            if (line.StartsWith("|VCPU|")) cpu = line.ToString().Split('|');
        }
        return new(server, cpu);
    }

    internal Sample Parse(string data, CancellationToken token)
    {
        bool values = false;
        long time = 0, minimum = 0;
        Range[] columns = new Range[fields + 1];
        Dictionary<long, World> worlds = [];
        foreach (ReadOnlySpan<char> line in data.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            if (!values)
            {
                values = line.SequenceEqual("==COUNTER-VALUE==");
                continue;
            }
            if (line.StartsWith("|Server|"))
            {
                int count = line.Split(columns, '|');
                if (time != 0 || count <= Math.Max(timestamp, interval) ||
                    !Number(line[columns[timestamp]], out time) || !Number(line[columns[interval]], out minimum))
                    throw new HostException(HostFault.InvalidResponse);
                continue;
            }
            if (!line.StartsWith("|VCPU|")) continue;
            int length = line.Split(columns, '|');
            if (length <= id || !Number(line[columns[id]], out long worldId) || worldId == 0) continue;
            if (length <= Math.Max(Math.Max(name, valid), Math.Max(used, uptime)) ||
                !line[columns[valid]].SequenceEqual("1") || line[columns[name]].IsEmpty ||
                !Number(line[columns[used]], out long busy) || !Number(line[columns[uptime]], out long up) ||
                !worlds.TryAdd(worldId, new(line[columns[name]].ToString(), busy, up)))
                worlds[worldId] = default; // Invalid or ambiguous IDs cannot be paired.
        }
        if (time <= 0 || minimum <= 0) throw new HostException(HostFault.InvalidResponse);
        return new(time, minimum, worlds);

        static bool Number(ReadOnlySpan<char> value, out long number) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    internal static EsxiStatus Apply(EsxiProcess[] processes, Sample first, Sample second, TimeSpan age)
    {
        long elapsed = second.Timestamp - first.Timestamp;
        if (elapsed <= 0) return EsxiStatus.InvalidResponse;
        int matched = 0;
        for (int i = 0; i < processes.Length; i++)
        {
            EsxiProcess process = processes[i];
            if (!first.Worlds.TryGetValue(process.WorldId, out World before) ||
                !second.Worlds.TryGetValue(process.WorldId, out World after) ||
                before.Name != process.Name || after.Name != process.Name ||
                before.Uptime <= age.TotalMicroseconds || after.Uptime <= elapsed ||
                after.Uptime <= before.Uptime || after.Used < before.Used) continue;
            // ESXTOP %USED is relative to a single CPU, not total host capacity.
            double percent = 100d * (after.Used - before.Used) / elapsed;
            processes[i] = process with { CpuPercent = Math.Round(percent, 2) };
            matched++;
        }
        return matched == processes.Length ? EsxiStatus.Connected : EsxiStatus.Partial;
    }
}
