using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using Vigiloom.BuildingBlocks.Transport;
using Vigiloom.BuildingBlocks.Windows;

namespace Vigiloom.Updater.Core.Transport;

/// <summary>Only reads the local WUA cache. Clients cannot supply search criteria or install updates.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsInventoryListener
{
    public static async Task RunAsync(SecurityIdentifier agentSid, CancellationToken token)
    {
        await using NamedPipeServerStream pipe = NamedPipeServerStreamAcl.Create(WindowsUpdateScan.PipeName,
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
                WindowsUpdateScan scan = await WindowsUpdateReader.ReadAsync(deadline.Token);
                await BoundedJsonFrame.WriteAsync(pipe, scan, deadline.Token, WindowsUpdateScan.MaximumBytes);
                // Disconnect discards unread bytes. Wait for the reader before releasing this instance.
                await pipe.ReadExactlyAsync(receipt, deadline.Token);
            }
            catch (IOException) { /* Agent disconnected. */ }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally { pipe.Disconnect(); }
        }
    }
}
