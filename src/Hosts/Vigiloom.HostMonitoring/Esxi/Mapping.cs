using System.Globalization;
using System.Xml.Linq;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Esxi;

internal sealed record HostSnapshot(EsxiInventory Inventory, EsxiSample Sample, VirtualMachine[]? Machines)
{
    public EsxiRuntime? Runtime { get; init; }
}

internal static class Mapping
{
    private const long MiB = 1024 * 1024;

    internal static HostSnapshot Snapshot(IReadOnlyList<InventoryObject> rows, DateTimeOffset time)
    {
        InventoryObject[] hosts = rows.Where(row => row.Type == "HostSystem").ToArray();
        if (hosts is not [InventoryObject host] || Text(host["name"]) is not string name)
            throw new HostException(HostFault.InvalidResponse);
        XElement? hardware = host["summary.hardware"];
        XElement? stats = host["summary.quickStats"];
        int? cores = Positive(hardware, "numCpuCores");
        int? mhz = Positive(hardware, "cpuMhz");
        long? capacity = Number(hardware, "memorySize");
        long? used = Megabytes(stats, "overallMemoryUsage");
        if (used > capacity) used = null;
        VirtualMachine[]? machines = Machines(host, rows, mhz);
        EsxiDatastore[] datastores = rows.Where(row => row.Type == "Datastore")
            .DistinctBy(row => row.Id).Select(Store).OfType<EsxiDatastore>().ToArray();
        EsxiService[]? services = host["config.service.service"]?.Elements()
            .Where(item => Text(item, "key") is not null)
            .Select(item => new EsxiService(Text(item, "key")!, Text(item, "label") ?? Text(item, "key")!,
                Flag(item, "running"))).ToArray();
        EsxiInventory inventory = new(name, Text(host["summary.config.product"], "fullName"),
            Text(hardware, "vendor"), Text(hardware, "model"), Text(hardware, "cpuModel"), cores,
            capacity, Number(stats, "uptime"), Adapters(host["config.network.pnic"], false),
            Adapters(host["config.network.vnic"], true), datastores, services,
            machines is null || rows.Any(row => row.Missing.Count != 0));
        return new(inventory, new(time, Cpu(stats, mhz, cores), used, []), machines);
    }

    private static NetworkAdapterInfo[] Adapters(XElement? list, bool kernel)
    {
        List<NetworkAdapterInfo> adapters = [];
        foreach (XElement nic in list?.Elements() ?? [])
        {
            if (Text(nic, "device") is not string id) continue;
            XElement? spec = kernel ? nic.Element(Vim + "spec") : nic;
            string[] addresses = spec?.Element(Vim + "ip")?.Descendants(Vim + "ipAddress")
                .Select(item => Text(item)).OfType<string>().Distinct().ToArray() ?? [];
            adapters.Add(new(id, id, Text(spec, "mac"), addresses));
        }
        return adapters.ToArray();
    }

    private static EsxiDatastore? Store(InventoryObject row)
    {
        XElement? summary = row["summary"];
        if (Text(summary, "name") is not string name) return null;
        bool accessible = Flag(summary, "accessible") == true;
        long? capacity = accessible ? Number(summary, "capacity") : null;
        long? free = accessible ? Number(summary, "freeSpace") : null;
        // HostAgent cannot generally confirm whether another host also mounts this datastore.
        EsxiStorage storage = Flag(summary, "multipleHostAccess") == true ? EsxiStorage.Shared :
            Flag(row["info"]?.Element(Vim + "vmfs"), "local") switch
            {
                true => EsxiStorage.Local,
                false => EsxiStorage.Remote,
                null when Text(summary, "type") is "NFS" or "NFS41" or "vsan" => EsxiStorage.Remote,
                _ => EsxiStorage.Unknown
            };
        return new(name, storage, capacity, free > capacity ? null : free);
    }

    // A missing or inconsistent view can happen mid-migration. Do not turn it into a successful empty report.
    private static VirtualMachine[]? Machines(InventoryObject host, IReadOnlyList<InventoryObject> rows, int? mhz)
    {
        if (host.Missing.Contains("vm")) return null;
        HashSet<string> expected = host["vm"]?.Elements().Select(item => item.Value).ToHashSet(StringComparer.Ordinal) ?? [];
        HashSet<Guid> seen = [];
        List<VirtualMachine> machines = [];
        foreach (InventoryObject guest in rows.Where(item => item.Type == "VirtualMachine"))
        {
            if (guest["runtime.host"] is XElement owner && owner.Value != host.Id) continue;
            if (!expected.Remove(guest.Id)) return null;
            XElement? config = guest["summary.config"];
            if (Flag(config, "template") == true) continue;
            if (GuestId(guest) is not Guid uuid || !seen.Add(uuid) || Text(guest["name"]) is not string name) return null;
            VmPower power = Text(guest["runtime.powerState"]) switch
            {
                "poweredOn" => VmPower.Running,
                "poweredOff" => VmPower.Off,
                "suspended" => VmPower.Saved,
                _ => VmPower.Unknown
            };
            XElement? stats = power == VmPower.Running ? guest["summary.quickStats"] : null;
            int? processors = Positive(config, "numCpu");
            machines.Add(new(uuid, name, power, Text(guest["guest.guestFullName"]) ?? Text(config, "guestFullName"),
                Number(stats, "uptimeSeconds"), processors, Cpu(stats, mhz, processors),
                Megabytes(config, "memorySizeMB"), DiskCapacity(guest["config.hardware.device"])));
        }
        return expected.Count == 0 ? machines.ToArray() : null;
    }

    internal static Guid? GuestId(InventoryObject guest)
    {
        XElement? config = guest["summary.config"];
        if (Guid.TryParse(Text(config, "instanceUuid"), out Guid instance) && instance != Guid.Empty) return instance;
        return Guid.TryParse(Text(config, "uuid"), out Guid uuid) && uuid != Guid.Empty ? uuid : null;
    }

    private static long? DiskCapacity(XElement? devices)
    {
        if (devices is null) return null;
        long total = 0;
        foreach (XElement item in devices.Elements())
        {
            if (item.Attribute(Xsi + "type")?.Value.Split(':')[^1] != "VirtualDisk") continue;
            long? bytes = Number(item, "capacityInBytes");
            if (bytes is null && Number(item, "capacityInKB") is long kb && kb <= long.MaxValue / 1024) bytes = kb * 1024;
            if (bytes is null || bytes > long.MaxValue - total) return null;
            total += bytes.Value;
        }
        return total;
    }

    private static double? Cpu(XElement? stats, int? mhz, int? cores) =>
        mhz is > 0 && cores is > 0 && Number(stats, "overallCpuUsage") is long used
            ? Math.Min(100, 100d * used / mhz.Value / cores.Value) : null;

    private static string? Text(XElement? value) => value?.Value.Trim() is { Length: > 0 } text ? text : null;
    private static string? Text(XElement? element, string key) => Text(element?.Element(Vim + key));
    private static bool? Flag(XElement? element, string key) => Text(element, key) switch
    {
        "true" or "1" => true, "false" or "0" => false, _ => null
    };

    private static long? Number(XElement? element, string key) =>
        long.TryParse(Text(element, key), NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;

    private static int? Positive(XElement? element, string key) =>
        Number(element, key) is long value and > 0 and <= int.MaxValue ? (int)value : null;

    private static long? Megabytes(XElement? element, string key) =>
        Number(element, key) is long mb and <= long.MaxValue / MiB ? mb * MiB : null;
}
