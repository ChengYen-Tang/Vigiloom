using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Web.Workspace;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class WorkspaceChangesTests
{
    [TestMethod]
    [DataRow("/devices/host", "?tab=logs", "Resources, HostLogs")]
    [DataRow("/devices/host", "?tab=logs&logPage=2", null)]
    [DataRow("/devices/host", "?tab=logs&until=2026-01-01", null)]
    [DataRow("/devices/host", "?tab=logs&entry=selected", null)]
    [DataRow("/settings/ping", "", "PingSettings")]
    [DataRow("/speed-tests", "?hours=1", "Speed, SpeedSettings")]
    [DataRow("/account/reset-password", "", null)]
    public void OnlyLiveWindowsWatchRelevantChanges(string path, string query, string? expected)
    {
        HttpRequest request = new DefaultHttpContext().Request;
        request.Method = HttpMethods.Get;
        request.Path = path;
        request.QueryString = new(query);
        Assert.AreEqual(expected, WorkspaceChanges.WatchedAreas(request));
        request.Method = HttpMethods.Post;
        Assert.IsNull(WorkspaceChanges.WatchedAreas(request));
    }

    [TestMethod]
    public async Task SlowStreamKeepsAllVisibleAreasAndCancelsWhileIdle()
    {
        ServiceCollection registrations = new();
        registrations.AddLogging();
        registrations.AddChangeSignals(new ConfigurationBuilder().Build());
        await using ServiceProvider services = registrations.BuildServiceProvider();
        ChangeSignals signals = services.GetRequiredService<ChangeSignals>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using CancellationTokenSource disconnect = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using IAsyncEnumerator<string> reader = WorkspaceChanges.Watch(signals, false, disconnect.Token).GetAsyncEnumerator(disconnect.Token);
        Assert.IsTrue(await reader.MoveNextAsync());
        Assert.AreEqual("ready", reader.Current);

        // Leave the reader paused while the relay delivers three distinct notifications.
        TaskCompletionSource delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Next(ChangeArea area)
        {
            if (area == ChangeArea.Settings) signals.Mark(ChangeArea.Events);
            else if (area == ChangeArea.Events) signals.Mark(ChangeArea.HostLogs);
            else if (area == ChangeArea.HostLogs) delivered.TrySetResult();
        }
        signals.Received += Next;
        signals.Mark(ChangeArea.Settings);
        IHostedService relay = services.GetRequiredService<IHostedService>();
        await relay.StartAsync(timeout.Token);
        try
        {
            await delivered.Task.WaitAsync(timeout.Token);
            Assert.IsTrue(await reader.MoveNextAsync());
            Assert.AreEqual("Events, HostLogs", reader.Current);
            Task<bool> idle = reader.MoveNextAsync().AsTask();
            await disconnect.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => idle);
        }
        finally
        {
            signals.Received -= Next;
            await relay.StopAsync(timeout.Token);
        }
    }

    [TestMethod]
    public async Task ReadOnlyStreamsCoalesceDataWithoutAdminTopics()
    {
        ServiceCollection registrations = new();
        registrations.AddLogging();
        registrations.AddChangeSignals(new ConfigurationBuilder().Build(), listen: true);
        await using ServiceProvider services = registrations.BuildServiceProvider();
        ChangeSignals signals = services.GetRequiredService<ChangeSignals>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<string> reader = WorkspaceChanges.Watch(signals, false, timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.IsTrue(await reader.MoveNextAsync());
        Assert.AreEqual("ready", reader.Current);
        signals.Mark(ChangeArea.Host | ChangeArea.SpeedSettings);
        signals.Mark(ChangeArea.Host | ChangeArea.Ping);
        IHostedService relay = services.GetRequiredService<IHostedService>();
        await relay.StartAsync(timeout.Token);
        try
        {
            Assert.IsTrue(await reader.MoveNextAsync());
            Assert.AreEqual("Ping, Host", reader.Current);
        }
        finally { await relay.StopAsync(timeout.Token); }
    }
}
