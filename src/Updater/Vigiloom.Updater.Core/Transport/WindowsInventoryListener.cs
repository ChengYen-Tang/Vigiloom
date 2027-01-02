using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using Vigiloom.BuildingBlocks.Transport;
using Vigiloom.BuildingBlocks.Windows;
using Vigiloom.BuildingBlocks.Windows.Metrics;
using Vigiloom.Contracts.Agent;
using Vigiloom.Updater.Core.Virtualization;

namespace Vigiloom.Updater.Core.Transport;

/// <summary>Fixed local inventory requests only. The Agent supplies no commands, paths or query text.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsInventoryListener
{
    public static Task RunAsync(SecurityIdentifier agentSid, CancellationToken token, Action<WindowsUpdateFailure> report) =>
        ListenAsync<WindowsUpdateScan>(agentSid, WindowsUpdateScan.PipeName, WindowsUpdateScan.MaximumBytes, async (_, ct) =>
        {
            WindowsUpdateScan scan = await WindowsUpdateReader.ReadAsync(ct);
            if (scan.Failure is { } failure) report(failure);
            return scan;
        }, token);

    public static Task RunHyperVAsync(SecurityIdentifier agentSid, CancellationToken token) =>
        ListenAsync(agentSid, VmBatch.WindowsPipeName, AgentBatchCodec.MaximumBytes, (_, ct) => ReadMachinesAsync(ct), token);

    public static Task RunPerformanceAsync(SecurityIdentifier agentSid, CancellationToken token) =>
        PerformanceSampler.IsDomainController()
            ? ListenPerformanceAsync(agentSid, PerformanceSample.PipeName, token)
            : Task.CompletedTask;

    internal static async Task ListenPerformanceAsync(SecurityIdentifier agentSid, string pipeName, CancellationToken token)
    {
        using PerformanceSampler sampler = new(TimeProvider.System);
        await ListenAsync<PerformanceSample>(agentSid, pipeName, PerformanceSample.MaximumBytes, async (pipe, ct) =>
        {
            // Only the sampling gap is supplied by the Agent. Counter paths are fixed locally.
            TimeSpan maximumInterval = await BoundedJsonFrame.ReadAsync<TimeSpan>(pipe, ct);
            if (maximumInterval <= TimeSpan.Zero || maximumInterval > TimeSpan.FromHours(2))
                throw new InvalidDataException("Invalid performance sampling interval.");
            return sampler.Read(maximumInterval);
        }, token);
    }

    private static Task<VmBatch> ReadMachinesAsync(CancellationToken token)
    {
        VmBatch batch = new(VmBatch.Version, Guid.CreateVersion7(), DateTimeOffset.UtcNow, Hypervisor.HyperV, VmCollection.Complete, []);
        try { batch = batch with { Items = HyperVReader.Read(token) }; }
        catch (UnauthorizedAccessException) { batch = batch with { Status = VmCollection.PermissionDenied }; }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        { batch = batch with { Status = VmCollection.Failed }; }
        return Task.FromResult(batch);
    }

    private static async Task ListenAsync<T>(SecurityIdentifier agentSid, string name, int maxBytes,
        Func<Stream, CancellationToken, Task<T>> read, CancellationToken token)
    {
        await using NamedPipeServerStream pipe = NamedPipeServerStreamAcl.Create(name,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            4096, 4096, WindowsUpdateListener.CreateSecurity(agentSid));
        byte[] receipt = new byte[1];
        while (!token.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(token);
            try
            {
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(40));
                T scan = await read(pipe, deadline.Token);
                await BoundedJsonFrame.WriteAsync(pipe, scan, deadline.Token, maxBytes);
                // Disconnect discards unread bytes. Wait for the reader before releasing this instance.
                await pipe.ReadExactlyAsync(receipt, deadline.Token);
            }
            catch (InvalidDataException) { /* Invalid request or oversized snapshot. */ }
            catch (System.Text.Json.JsonException) { /* Malformed request. */ }
            catch (IOException) { /* Agent disconnected. */ }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally { pipe.Disconnect(); }
        }
    }
}
