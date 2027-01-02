using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Vigiloom.BuildingBlocks.Transport;
using Vigiloom.BuildingBlocks.Windows;
using Vigiloom.BuildingBlocks.Windows.Metrics;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Updates;

/// <summary>Hands an update to the Windows Updater service after verifying the pipe server process.</summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsUpdaterClient
{
    public const string PipeName = UpdateHandoff.WindowsPipeName;
    private const string ServiceName = "Vigiloom Updater";

    public static Task<UpdateHandoffStatus> SubmitAsync(UpdateHandoff request, CancellationToken token) =>
        SubmitAsync(PipeName, request, token);

    internal static async Task<UpdateHandoffStatus> SubmitAsync(string pipeName, UpdateHandoff request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.IsValid()) throw new ArgumentException("A valid update request is required.", nameof(request));
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using NamedPipeClientStream pipe = CreateClient(pipeName);
        await pipe.ConnectAsync(timeout.Token);
        VerifyServer(pipe.SafePipeHandle);
        await BoundedJsonFrame.WriteAsync(pipe, request, timeout.Token);
        UpdateHandoffResponse response = await BoundedJsonFrame.ReadAsync<UpdateHandoffResponse>(pipe, timeout.Token);
        if (!response.IsValid()) throw new InvalidDataException("The local Updater response is invalid.");
        return response.Status;
    }

    public static async Task<IReadOnlyList<VirtualMachine>> ReadMachinesAsync(CancellationToken token)
    {
        await using NamedPipeClientStream pipe = CreateClient(VmBatch.WindowsPipeName);
        await pipe.ConnectAsync(2000, token);
        VerifyServer(pipe.SafePipeHandle);
        VmBatch result = await BoundedJsonFrame.ReadAsync<VmBatch>(pipe, token, AgentBatchCodec.MaximumBytes);
        await pipe.WriteAsync(new byte[] { 1 }, token);
        return result.Status switch
        {
            VmCollection.Complete => result.Items,
            VmCollection.PermissionDenied => throw new UnauthorizedAccessException(),
            _ => throw new InvalidDataException("Hyper-V collection failed.")
        };
    }

    public static async Task<PerformanceSample?> ReadPerformanceAsync(TimeSpan maximumInterval, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await using NamedPipeClientStream pipe = CreateClient(PerformanceSample.PipeName);
            await pipe.ConnectAsync(2000, timeout.Token);
            VerifyServer(pipe.SafePipeHandle);
            await BoundedJsonFrame.WriteAsync(pipe, maximumInterval, timeout.Token);
            PerformanceSample sample = await BoundedJsonFrame.ReadAsync<PerformanceSample>(pipe, timeout.Token, PerformanceSample.MaximumBytes);
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            return sample;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or TimeoutException or Win32Exception or System.Text.Json.JsonException or InvalidDataException)
        {
            // A stopped or older Updater must not prevent the Agent from sampling locally.
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    public static async Task<WindowsUpdateScan> ReadWindowsUpdatesAsync(CancellationToken token)
    {
        WindowsUpdateScan local = await WindowsUpdateReader.ReadAsync(token);
        if (local.Status != WindowsScanStatus.PermissionDenied) return local;
        long started = Stopwatch.GetTimestamp();
        string stage = "UpdaterConnect";
        WindowsUpdateFailure Diagnostic(string reason, int? hResult = null) =>
            new(stage, reason, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, hResult);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            await using NamedPipeClientStream pipe = CreateClient(WindowsUpdateScan.PipeName);
            await pipe.ConnectAsync(2000, timeout.Token);
            stage = "UpdaterVerify";
            VerifyServer(pipe.SafePipeHandle);
            stage = "UpdaterRead";
            WindowsUpdateScan scan = await BoundedJsonFrame.ReadAsync<WindowsUpdateScan>(pipe, timeout.Token, WindowsUpdateScan.MaximumBytes);
            stage = "UpdaterReceipt";
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            if (scan.Status == WindowsScanStatus.Partial) return scan;
            stage = "UpdaterResult";
            return scan with { Failure = Diagnostic(scan.Status.ToString()) };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return local with { Failure = Diagnostic("Timeout") };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or TimeoutException or Win32Exception or System.Text.Json.JsonException or InvalidDataException)
        {
            // An older Updater may not have the inventory pipe.
            token.ThrowIfCancellationRequested();
            return local with { Failure = Diagnostic(error.GetType().Name, error.HResult) };
        }
    }

    private static NamedPipeClientStream CreateClient(string pipeName)
    {
        // GenericWrite also grants FILE_CREATE_PIPE_INSTANCE; request only client operations.
        const PipeAccessRights rights = PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes |
            PipeAccessRights.WriteAttributes | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;
        return new(".", pipeName, rights, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
    }

    private static void VerifyServer(SafePipeHandle pipe)
    {
        if (GetNamedPipeServerProcessId(pipe, out uint serverPid) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not identify the local Updater.");
        using SafeServiceHandle manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not access the service manager.");
        using SafeServiceHandle service = OpenService(manager, ServiceName, 4); // SERVICE_QUERY_STATUS
        if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not find the Updater service.");
        if (QueryServiceStatusEx(service, 0, out ServiceStatusProcess status, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not query the Updater service.");
        if (status.CurrentState != 4 || serverPid == 0 || status.ProcessId != serverPid)
            throw new UnauthorizedAccessException("The local pipe is not owned by the running Updater service.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode;
        public uint CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    private sealed class SafeServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeServiceHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle) != 0;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverPid);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial SafeServiceHandle OpenSCManager(string? machineName, string? databaseName, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial SafeServiceHandle OpenService(SafeServiceHandle manager, string serviceName, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int QueryServiceStatusEx(SafeServiceHandle service, int level, out ServiceStatusProcess status, uint size, out uint needed);

    [LibraryImport("advapi32.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int CloseServiceHandle(nint handle);
}
