using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using Vigiloom.BuildingBlocks.Transport;
using Vigiloom.BuildingBlocks.Windows;
using Vigiloom.Contracts.Agent;
using Vigiloom.Updater.Core.Virtualization;

namespace Vigiloom.Updater.Core.Transport;

/// <summary>Fixed local inventory requests only. The Agent supplies no commands, paths or query text.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsInventoryListener
{
    public static Task RunAsync(SecurityIdentifier agentSid, CancellationToken token) =>
        ListenAsync(agentSid, WindowsUpdateScan.PipeName, WindowsUpdateScan.MaximumBytes, WindowsUpdateReader.ReadAsync, token);

    public static Task RunHyperVAsync(SecurityIdentifier agentSid, CancellationToken token) =>
        ListenAsync(agentSid, VmBatch.WindowsPipeName, AgentBatchCodec.MaximumBytes, ReadMachinesAsync, token);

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
        Func<CancellationToken, Task<T>> read, CancellationToken token)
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
                T scan = await read(deadline.Token);
                await BoundedJsonFrame.WriteAsync(pipe, scan, deadline.Token, maxBytes);
                // Disconnect discards unread bytes. Wait for the reader before releasing this instance.
                await pipe.ReadExactlyAsync(receipt, deadline.Token);
            }
            catch (InvalidDataException) { /* Snapshot exceeded the bounded frame. */ }
            catch (IOException) { /* Agent disconnected. */ }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally { pipe.Disconnect(); }
        }
    }
}
