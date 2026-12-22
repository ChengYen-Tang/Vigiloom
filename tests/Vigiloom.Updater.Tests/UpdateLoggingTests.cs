using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vigiloom.Updater.Core.Updates;
using Vigiloom.Updater.Hosting;

namespace Vigiloom.Updater.Tests;

[TestClass]
public sealed class UpdateLoggingTests
{
    [TestMethod]
    public void LogUpdatePhase_RepeatedPollsPreserveDistinctUpdatesAndFailures()
    {
        using IHost host = UpdaterHost.CreateBuilder([]).Build();
        UpdateLogger logger = new();
        using RecoveryWorker worker = ActivatorUtilities.CreateInstance<RecoveryWorker>(host.Services, logger);
        Guid first = Guid.CreateVersion7();
        Guid second = Guid.CreateVersion7();

        worker.LogUpdatePhase(first, UpdatePhase.Succeeded);
        worker.LogUpdatePhase(first, UpdatePhase.Succeeded);
        worker.LogUpdatePhase(second, UpdatePhase.Succeeded);
        worker.LogUpdatePhase(second, UpdatePhase.RollbackFailed);
        worker.LogUpdatePhase(second, UpdatePhase.RollbackFailed);

        Assert.HasCount(3, logger.Levels);
        Assert.AreEqual(LogLevel.Information, logger.Levels[0]);
        Assert.AreEqual(LogLevel.Information, logger.Levels[1]);
        Assert.AreEqual(LogLevel.Warning, logger.Levels[2]);
    }

    private sealed class UpdateLogger : ILogger<RecoveryWorker>
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(level);
    }
}
