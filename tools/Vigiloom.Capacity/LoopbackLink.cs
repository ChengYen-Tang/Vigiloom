using System.Net;
using System.Net.Sockets;

namespace Vigiloom.Capacity;

/// <summary>Interrupts only the probe's own TCP streams. The container keeps its data and port.</summary>
internal sealed class LoopbackLink : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationTokenSource firstConnections = new();
    private readonly Task loop;
    private volatile bool offline;

    public LoopbackLink(int destination)
    {
        listener.Start();
        loop = AcceptAsync(destination);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public void Disconnect()
    {
        offline = true;
        firstConnections.Cancel();
    }

    public void Restore() => offline = false;

    private async Task AcceptAsync(int destination)
    {
        List<Task> streams = [];
        try
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                CancellationToken lifetime = firstConnections.IsCancellationRequested ? stop.Token : firstConnections.Token;
                if (offline) client.Dispose();
                else streams.Add(ForwardAsync(client, destination, lifetime));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(streams);
        }
    }

    private static async Task ForwardAsync(TcpClient client, int destination, CancellationToken lifetime)
    {
        using TcpClient incoming = client;
        using TcpClient outgoing = new();
        using CancellationTokenSource pair = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        try
        {
            await outgoing.ConnectAsync(IPAddress.Loopback, destination, pair.Token);
            NetworkStream left = incoming.GetStream();
            NetworkStream right = outgoing.GetStream();
            Task requests = left.CopyToAsync(right, pair.Token);
            Task replies = right.CopyToAsync(left, pair.Token);
            await Task.WhenAny(requests, replies);
            pair.Cancel();
            await Task.WhenAll(requests, replies);
        }
        catch (OperationCanceledException) when (pair.IsCancellationRequested) { }
        catch (IOException) { } // Closed by a client or server.
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        firstConnections.Cancel();
        try { await loop; }
        finally
        {
            listener.Dispose();
            firstConnections.Dispose();
            stop.Dispose();
        }
    }
}
