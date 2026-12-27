using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Xml;
using System.Xml.Linq;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Updater.Core.Virtualization;

[SupportedOSPlatform("windows")]
internal static class HyperVResources
{
    // Optional providers can be absent or inaccessible under the Agent service account.
    internal static void Enrich(ManagementScope scope, List<VirtualMachine> guests, CancellationToken token)
    {
        Dictionary<Guid, (double Rx, double Tx)> rates = [];
        Dictionary<Guid, long?> disks = [];
        try
        {
            ManagementScope counters = new(@"root\cimv2");
            HashSet<Guid> known = guests.Select(vm => vm.Id).ToHashSet();
            ReadRows(counters, "SELECT * FROM meta_class WHERE __CLASS LIKE 'Win32_PerfFormattedData%HyperVVirtualNetworkAdapter'",
                token, provider =>
                {
                    string type = (string)provider["__CLASS"];
                    if (!type.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) return;
                    ReadRows(counters, $"SELECT Name,BytesReceivedPersec,BytesSentPersec FROM {type}", token, row =>
                    {
                        if (row["Name"] is not string name || HyperVReader.CounterOwner(name, known) is not Guid id ||
                            row["BytesReceivedPersec"] is not ulong rx || row["BytesSentPersec"] is not ulong tx) return;
                        (double received, double sent) = rates.GetValueOrDefault(id);
                        rates[id] = (received + rx, sent + tx);
                    });
                });
        }
        catch (Exception ex) when (OptionalFailure(ex)) { rates.Clear(); }

        try
        {
            Stopwatch budget = Stopwatch.StartNew();
            HashSet<Guid> owners = guests.Select(vm => vm.Id).ToHashSet();
            ReadRows(scope, "SELECT * FROM Msvm_ImageManagementService", token, instance =>
            {
                ManagementObject service = (ManagementObject)instance;
                ReadRows(scope, "SELECT InstanceID, HostResource FROM Msvm_StorageAllocationSettingData WHERE ResourceSubType = 'Microsoft:Hyper-V:Virtual Hard Disk'",
                    token, row =>
                    {
                        if (row["InstanceID"] is not string key || !TryOwner(key, out Guid id) || !owners.Contains(id)) return;
                        if (budget.Elapsed >= TimeSpan.FromSeconds(8) || row["HostResource"] is not string[] { Length: 1 } paths)
                        {
                            disks[id] = null;
                            return;
                        }
                        using ManagementBaseObject input = service.GetMethodParameters("GetVirtualHardDiskSettingData");
                        input["Path"] = paths[0];
                        using ManagementBaseObject result = service.InvokeMethod("GetVirtualHardDiskSettingData", input,
                            new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(2) });
                        long? size = result["ReturnValue"] is 0u && result["SettingData"] is string xml ? Capacity(xml) : null;
                        disks[id] = checked(disks.GetValueOrDefault(id, 0L) + size);
                    });
            });
        }
        catch (Exception ex) when (OptionalFailure(ex)) { disks.Clear(); }

        for (int i = 0; i < guests.Count; i++)
        {
            VirtualMachine vm = guests[i];
            bool available = rates.TryGetValue(vm.Id, out (double Rx, double Tx) rate);
            guests[i] = vm with { DiskCapacityBytes = disks.GetValueOrDefault(vm.Id),
                ReceiveBytesPerSecond = available ? rate.Rx : null, SendBytesPerSecond = available ? rate.Tx : null };
        }
    }

    private static bool TryOwner(string name, out Guid id)
    {
        ReadOnlySpan<char> value = name.AsSpan();
        if (value.StartsWith("Microsoft:", StringComparison.OrdinalIgnoreCase)) value = value[10..];
        value = value.TrimStart('{');
        id = default;
        return value.Length >= 36 && Guid.TryParseExact(value[..36], "D", out id);
    }

    private static long? Capacity(string xml)
    {
        using StringReader text = new(xml);
        using XmlReader reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1048576 });
        string? size = XElement.Load(reader).Descendants("PROPERTY").FirstOrDefault(p => (string?)p.Attribute("NAME") == "MaxInternalSize")?.Element("VALUE")?.Value;
        return long.TryParse(size, out long bytes) && bytes > 0 ? bytes : null;
    }

    private static bool OptionalFailure(Exception ex) => ex is ManagementException or COMException or UnauthorizedAccessException
        or ArgumentException or XmlException or OverflowException or TimeoutException;

    private static void ReadRows(ManagementScope scope, string query, CancellationToken token, Action<ManagementBaseObject> read)
    {
        using ManagementObjectSearcher searcher = new(scope, new ObjectQuery(query),
            new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(5), Rewindable = false });
        using ManagementObjectCollection rows = searcher.Get();
        using ManagementObjectCollection.ManagementObjectEnumerator iterator = rows.GetEnumerator();
        while (iterator.MoveNext())
        {
            using ManagementBaseObject row = iterator.Current;
            token.ThrowIfCancellationRequested();
            read(row);
        }
    }
}
