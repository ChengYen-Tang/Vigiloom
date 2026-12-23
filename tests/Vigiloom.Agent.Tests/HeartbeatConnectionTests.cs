using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Agent.Hosting;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class HeartbeatConnectionTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(10000, CooperativeCancellation = true)]
    public async Task ServerTimeoutDuringInvocation_ReturnsHttpFallbackSignal(bool readSettings)
    {
        CancellationToken token = context.CancellationToken;
        Uri address = new("https://localhost/");
        Pipe inbound = new();
        Pipe outbound = new();
        IHubConnectionBuilder builder = new HubConnectionBuilder().WithUrl(address);
        builder.Services.AddSingleton<IConnectionFactory>(new TestConnection(inbound.Reader, outbound.Writer));
        await using HubConnection hub = builder.Build();
        // Acknowledge the SignalR handshake, then fail the connection during a pending call.
        await inbound.Writer.WriteAsync("{}\u001e"u8.ToArray(), token);
        await hub.StartAsync(token);
        outbound.Reader.AdvanceTo((await outbound.Reader.ReadAsync(token)).Buffer.End);
        AgentHeartbeatConnection connection = new();
        connection.Set(hub, address, "test");

        async Task<object?> InvokeAsync() => readSettings
            ? await connection.ReadSettingsAsync(address, "test", token)
            : await connection.SendAsync(address, "test", null, token);
        Task<object?> pending = InvokeAsync();
        outbound.Reader.AdvanceTo((await outbound.Reader.ReadAsync(token)).Buffer.End);
        await inbound.Writer.CompleteAsync(new TimeoutException("Server timeout"));
        Assert.IsNull(await pending);
        await outbound.Reader.CompleteAsync();
    }

    private sealed record TestConnection(PipeReader Input, PipeWriter Output) : IConnectionFactory, IDuplexPipe
    {
        public ValueTask<ConnectionContext> ConnectAsync(EndPoint endpoint, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ConnectionContext>(new DefaultConnectionContext { Transport = this });
    }
}
