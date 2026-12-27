using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Updater.Core.Virtualization;

internal static class HyperVReader
{
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<VirtualMachine> Read(CancellationToken token)
    {
        try
        {
            return ReadLocal(token);
        }
        catch (Exception ex) when (ex is ManagementException { ErrorCode: ManagementStatus.AccessDenied } ||
            ex is COMException { HResult: unchecked((int)0x80070005) or unchecked((int)0x80041003) })
        {
            throw new UnauthorizedAccessException("Cannot query Hyper-V.", ex);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<VirtualMachine> ReadLocal(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ManagementScope scope = new(@"root\virtualization\v2");
        using ManagementObjectSearcher query = new(scope, new ObjectQuery("SELECT * FROM Msvm_VirtualSystemManagementService"),
            new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(10) });
        using ManagementObjectCollection results = query.Get();
        using ManagementObjectCollection.ManagementObjectEnumerator iterator = results.GetEnumerator();
        if (!iterator.MoveNext()) throw new InvalidDataException("Missing Hyper-V management service.");
        using ManagementObject service = (ManagementObject)iterator.Current;
        using ManagementBaseObject request = service.GetMethodParameters("GetSummaryInformation");
        request["RequestedInformation"] = new uint[] { 0, 1, 4, 100, 101, 103, 105, 106 };
        using ManagementBaseObject response = service.InvokeMethod("GetSummaryInformation", request,
            new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(15) });
        if (response["ReturnValue"] is 32769u) throw new UnauthorizedAccessException();
        if (response["ReturnValue"] is not 0u) throw new InvalidDataException("Hyper-V summary failed.");
        ManagementBaseObject[] rows = (ManagementBaseObject[]?)response["SummaryInformation"] ?? [];
        List<VirtualMachine> guests = new(rows.Length);
        try
        {
            foreach (ManagementBaseObject row in rows)
            {
                token.ThrowIfCancellationRequested();
                guests.Add(Describe(Guid.Parse((string)row["Name"]), (string)row["ElementName"], row["EnabledState"] as ushort?,
                    row["GuestOperatingSystem"] as string, row["UpTime"] as ulong?, row["NumberOfProcessors"] as ushort?,
                    row["ProcessorLoad"] as ushort?, row["MemoryUsage"] as ulong?));
            }
        }
        finally
        {
            foreach (ManagementBaseObject row in rows) row.Dispose();
        }
        if (guests.Count != 0) HyperVResources.Enrich(scope, guests, token);
        return guests;
    }

    // Counter names include the display name, VM UUID and adapter UUID.
    internal static Guid? CounterOwner(string name, HashSet<Guid> known)
    {
        Guid? found = null;
        for (int i = 0; i <= name.Length - 36; i++)
        {
            if (name[i + 8] != '-' || !Guid.TryParseExact(name.AsSpan(i, 36), "D", out Guid id) || !known.Contains(id)) continue;
            if (found.HasValue && found != id) return null;
            found = id;
            i += 35;
        }
        return found;
    }

    internal static VirtualMachine Describe(Guid id, string name, ushort? state, string? os, ulong? uptimeMs,
        ushort? processors, ushort? cpu, ulong? memoryMiB)
    {
        VmPower power = state switch
        {
            2 => VmPower.Running, 3 => VmPower.Off, 6 => VmPower.Saved, 9 or 32768 => VmPower.Paused,
            32769 => VmPower.Saved, _ => VmPower.Unknown
        };
        return new(id, name, power, string.IsNullOrWhiteSpace(os) ? null : os,
            power == VmPower.Running && uptimeMs.HasValue ? (long)(uptimeMs.Value / 1000) : null,
            processors > 0 ? processors : null, power == VmPower.Running && cpu <= 100 ? cpu : null,
            memoryMiB is > 0 and <= (ulong)long.MaxValue / 1048576 ? (long)memoryMiB * 1048576 : null);
    }
}
