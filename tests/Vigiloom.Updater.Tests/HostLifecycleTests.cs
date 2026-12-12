using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Vigiloom.Updater.Hosting;
using Vigiloom.Updater.Core.Updates;

namespace Vigiloom.Updater.Tests;

[TestClass]
public sealed class HostLifecycleTests(TestContext testContext)
{
    [TestMethod]
    [Timeout(10000, CooperativeCancellation = true)]
    public async Task HostWithoutProductConfigurationStops()
    {
        HostApplicationBuilder builder = UpdaterHost.CreateBuilder([]);
        using IHost host = builder.Build();
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());

        await host.StartAsync(testContext.CancellationToken);
        await stopping.Task.WaitAsync(testContext.CancellationToken);

        await host.StopAsync(testContext.CancellationToken);
        Assert.IsTrue(lifetime.ApplicationStopped.IsCancellationRequested);
    }

    [TestMethod]
    [Timeout(10000, CooperativeCancellation = true)]
    public async Task HostDoesNotRecoverWhileAnotherUpdaterOwnsTheInstallation()
    {
        string root = Path.Combine(testContext.TestRunDirectory!, $"ownership-{Guid.NewGuid():N}");
        string stateDirectory = Path.Combine(root, "state");
        Directory.CreateDirectory(root);
        try
        {
            UpdateJournal journal = new(stateDirectory);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string prepared = Path.Combine(root, "staging", Guid.CreateVersion7().ToString("N"));
            await journal.WriteAsync(new UpdateState(Guid.CreateVersion7(), Path.Combine(root, "old"), prepared,
                UpdatePhase.Prepared, now, [new(UpdatePhase.Prepared, now, null)]), testContext.CancellationToken);
            await using FileStream owner = new(Path.Combine(root, "updater.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HostApplicationBuilder builder = UpdaterHost.CreateBuilder([]);
            builder.Logging.AddProvider(new OwnershipLogProvider(signal));
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Vigiloom:Updater:InstallationRoot"] = root,
                ["Vigiloom:Updater:StateDirectory"] = stateDirectory
            });
            using IHost host = builder.Build();
            IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            await host.StartAsync(testContext.CancellationToken);
            await signal.Task.WaitAsync(testContext.CancellationToken);
            TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
            await stopping.Task.WaitAsync(testContext.CancellationToken);
            Assert.AreEqual(UpdatePhase.Prepared, (await journal.ReadAsync(testContext.CancellationToken))?.Phase);
            await host.StopAsync(testContext.CancellationToken);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [Timeout(10000, CooperativeCancellation = true)]
    public async Task HostStopsWhenInstalledConfigurationCannotAcceptHandoffs()
    {
        string root = Path.Combine(testContext.TestRunDirectory!, $"incomplete-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            HostApplicationBuilder builder = UpdaterHost.CreateBuilder([]);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Vigiloom:Updater:InstallationRoot"] = root,
                ["Vigiloom:Updater:StateDirectory"] = Path.Combine(root, "state")
            });
            using IHost host = builder.Build();
            IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
            await host.StartAsync(testContext.CancellationToken);
            await stopping.Task.WaitAsync(testContext.CancellationToken);
            await host.StopAsync(testContext.CancellationToken);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [Timeout(10000, CooperativeCancellation = true)]
    public async Task HostStopsWhenInstalledStatePathIsInvalid()
    {
        HostApplicationBuilder builder = UpdaterHost.CreateBuilder([]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vigiloom:Updater:InstallationRoot"] = Path.Combine(testContext.TestRunDirectory!, "installation"),
            ["Vigiloom:Updater:StateDirectory"] = "relative-state"
        });
        using IHost host = builder.Build();
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
        await host.StartAsync(testContext.CancellationToken);
        await stopping.Task.WaitAsync(testContext.CancellationToken);
        await host.StopAsync(testContext.CancellationToken);
    }

    private sealed class OwnershipLogProvider(TaskCompletionSource signal) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new OwnershipLogger(signal);
        public void Dispose() { }
    }

    private sealed class OwnershipLogger(TaskCompletionSource signal) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Updater cannot acquire installation ownership", StringComparison.Ordinal))
                signal.TrySetResult();
        }
    }
}
