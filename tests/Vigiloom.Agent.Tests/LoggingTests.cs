using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vigiloom.Agent.Hosting;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class LoggingTests
{
    [TestMethod]
    public void AgentHost_QuietHttpLoggingPreservesWarningsAndLifecycleEvents()
    {
        using IHost host = AgentHost.CreateBuilder([]).Build();
        ILoggerFactory factory = host.Services.GetRequiredService<ILoggerFactory>();
        foreach (string category in new[] { "AgentBatchClient.LogicalHandler", "InventoryStatusClient.ClientHandler" })
        {
            ILogger http = factory.CreateLogger($"System.Net.Http.HttpClient.{category}");
            Assert.IsFalse(http.IsEnabled(LogLevel.Information));
            Assert.IsTrue(http.IsEnabled(LogLevel.Warning));
        }
        Assert.IsTrue(factory.CreateLogger("Microsoft.Hosting.Lifetime").IsEnabled(LogLevel.Information));
        Assert.IsTrue(factory.CreateLogger<BatchWorker>().IsEnabled(LogLevel.Warning));
    }
}
