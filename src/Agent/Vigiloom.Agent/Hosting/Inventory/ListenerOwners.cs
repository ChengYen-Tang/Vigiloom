using System.ComponentModel;
using System.Diagnostics;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Hosting.Inventory;

internal static class ListenerOwners
{
    internal static InventoryReadResult<InventoryEntry> Map(InventoryReadResult<ListenerObservation> listeners,
        DateTimeOffset beforeRead, CancellationToken token, Func<int, DateTimeOffset?>? readStart = null)
    {
        Dictionary<int, DateTimeOffset?> owners = [];
        List<InventoryEntry> entries = new(listeners.Items.Count);
        InventoryPartialReason reasons = listeners.PartialReason ?? 0;
        foreach (ListenerObservation item in listeners.Items.Distinct())
        {
            token.ThrowIfCancellationRequested();
            DateTimeOffset? started = null;
            if (item.OwningProcessId is int pid && pid > 0 && !owners.TryGetValue(pid, out started))
            {
                // A PID created after the socket scan began may be a replacement process.
                started = (readStart ?? ReadStart)(pid);
                if (started >= beforeRead) started = null;
                owners.Add(pid, started);
            }
            if (started is null) reasons |= InventoryPartialReason.OwnerUnavailable;
            entries.Add(new($"listener:{item.Protocol}:{item.Address.Length}:{item.Address}:{item.Port}:{item.OwningProcessId?.ToString() ?? "unknown"}",
                $"{item.Protocol.ToUpperInvariant()} {item.Port}", Address: item.Address, Protocol: item.Protocol, Port: item.Port,
                OwningProcessId: item.OwningProcessId, OwningProcessStartedAt: started));
        }
        InventoryReadStatus status = listeners.Status == InventoryReadStatus.Complete && reasons != 0
            ? InventoryReadStatus.Partial : listeners.Status;
        return new(status, entries, status == InventoryReadStatus.Partial
            ? reasons == 0 ? InventoryPartialReason.Other : reasons : null);
    }

    private static DateTimeOffset? ReadStart(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            long ticks = process.StartTime.ToUniversalTime().Ticks;
            // The Windows inventory uses WMI creation dates with microsecond precision.
            return new DateTimeOffset(OperatingSystem.IsWindows() ? ticks - ticks % 10 : ticks, TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or
            NotSupportedException or UnauthorizedAccessException or IOException) { return null; }
    }
}
