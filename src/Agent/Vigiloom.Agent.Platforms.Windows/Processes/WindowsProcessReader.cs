using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Contracts;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Platforms.Windows.Processes;

[SupportedOSPlatform("windows")]
public static class WindowsProcessReader
{
    // Win32_Process supplies the base snapshot even when the service cannot open a process handle.
    public static InventoryReadResult<ProcessObservation> Read(CancellationToken token, bool includeExecutablePath)
    {
        List<ProcessObservation> result = [];
        InventoryPartialReason reasons = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            System.Management.EnumerationOptions options = new() { ReturnImmediately = true, Rewindable = false, Timeout = TimeSpan.FromSeconds(30) };
            using ManagementObjectSearcher searcher = new(new ManagementScope(@"root\cimv2"),
                new ObjectQuery("SELECT ProcessId, Name, ParentProcessId, CreationDate FROM Win32_Process"), options);
            using ManagementObjectCollection collection = searcher.Get();
            using ManagementObjectCollection.ManagementObjectEnumerator iterator = collection.GetEnumerator();
            while (iterator.MoveNext())
            {
                token.ThrowIfCancellationRequested();
                using ManagementObject row = (ManagementObject)iterator.Current;
                if (result.Count == ProcessReader.MaximumProcesses) { reasons |= InventoryPartialReason.Truncated; break; }
                if (row["ProcessId"] is not uint id || id > int.MaxValue ||
                    row["Name"] is not string name || string.IsNullOrWhiteSpace(name) || name.Length > 2048 || TextValidation.ContainsControl(name) ||
                    row["CreationDate"] is not string raw || !TryParseCreation(raw, out long creation))
                {
                    reasons |= InventoryPartialReason.Other;
                    continue;
                }

                int? parent = row["ParentProcessId"] is uint parentId and <= int.MaxValue ? (int)parentId : null;
                if (parent is null) reasons |= InventoryPartialReason.Other;
                if (name.Length > 4 && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                DateTimeOffset started = new(creation * 10, TimeSpan.Zero);
                ProcessObservation process = new((int)id, started, name, $"windows:{id}:{started.UtcTicks}", parent);
                try
                {
                    ProcessIdentityReader.Details details = ProcessIdentityReader.Read(process, includeExecutablePath);
                    process = process with { RunAs = details.Account, ExecutablePath = details.ExecutablePath };
                    reasons |= details.PartialReason ?? 0;
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or Win32Exception or ArgumentException)
                {
                    reasons |= ex is UnauthorizedAccessException or System.Security.SecurityException or Win32Exception { NativeErrorCode: 5 }
                        ? InventoryPartialReason.AccessDenied : InventoryPartialReason.Other;
                }
                result.Add(process);
            }
            return reasons == 0 ? new(InventoryReadStatus.Complete, result) : new(InventoryReadStatus.Partial, result, reasons);
        }
        catch (UnauthorizedAccessException) { return new(InventoryReadStatus.PermissionDenied, []); }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AccessDenied) { return new(InventoryReadStatus.PermissionDenied, []); }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { return new(InventoryReadStatus.PermissionDenied, []); }
        catch (Exception ex) when (ex is ManagementException or COMException) { return new(InventoryReadStatus.Error, []); }
    }

    internal static bool TryParseCreation(string raw, out long utcMicroseconds)
    {
        utcMicroseconds = 0;
        if (raw.Length != 25 || raw[21] is not ('+' or '-') ||
            !DateTime.TryParseExact(raw.AsSpan(0, 21), "yyyyMMddHHmmss.ffffff", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTime local) ||
            !int.TryParse(raw.AsSpan(22, 3), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int minutes) || minutes > 840)
            return false;
        try
        {
            TimeSpan offset = TimeSpan.FromMinutes(raw[21] == '-' ? -minutes : minutes);
            utcMicroseconds = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset).UtcTicks / 10;
            return true;
        }
        catch (ArgumentException) { return false; }
    }
}
