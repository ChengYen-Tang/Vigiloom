using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Telemetry;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
public sealed class SelfTelemetryIdentityTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void SelfTelemetry_FrameworkErrorsAreEnabledWithoutExporterFeedback()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration["Vigiloom:SelfTelemetry:Enabled"] = "true";
        builder.AddVigiloomSelfTelemetry("Vigiloom.Web");
        using ServiceProvider services = builder.Services.BuildServiceProvider();
        ILoggerFactory logs = services.GetRequiredService<ILoggerFactory>();
        Assert.IsTrue(logs.CreateLogger("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware").IsEnabled(LogLevel.Error));
        Assert.IsTrue(logs.CreateLogger("System.Net.Http.HttpClient").IsEnabled(LogLevel.Warning));
        Assert.IsFalse(logs.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").IsEnabled(LogLevel.Information));
        Assert.IsFalse(logs.CreateLogger("OpenTelemetry.Exporter").IsEnabled(LogLevel.Error));
    }

    [TestMethod]
    public async Task ReporterSendsItsOwnReadinessAndInstanceIdentity()
    {
        TaskCompletionSource<SelfHealthReport> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vigiloom:SelfTelemetry:Enabled"] = "true",
            ["Vigiloom:SelfTelemetry:InstanceId"] = "network-slot-1",
            ["Services:Observability:Url"] = "http://localhost:5057"
        });
        builder.AddVigiloomSelfTelemetry("Vigiloom.Network");
        builder.Services.AddHealthChecks()
            .AddCheck("database", () => HealthCheckResult.Unhealthy())
            .AddCheck("garnet", () => HealthCheckResult.Degraded("internal address", new TimeoutException()))
            .AddCheck("rabbitmq", () => HealthCheckResult.Healthy())
            .AddCheck("other", () => HealthCheckResult.Healthy());
        builder.Services.AddHttpClient("Vigiloom.SelfHealth").ConfigurePrimaryHttpMessageHandler(() => new ReportHandler(received));
        using IHost host = builder.Build();
        await host.StartAsync(TestContext.CancellationToken);
        try
        {
            SelfHealthReport report = await received.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
            Assert.AreEqual("Vigiloom.Network", report.ServiceName);
            Assert.AreEqual("network-slot-1", report.InstanceId);
            Assert.AreEqual(HealthCheckObservationKind.Unhealthy, report.State);
            Assert.IsNotNull(report.Dependencies);
            Assert.HasCount(3, report.Dependencies);
            Assert.IsTrue(report.Dependencies.Single(item => item.Dependency == ServiceDependency.Garnet).TimedOut);
            Assert.IsFalse(report.Dependencies.Single(item => item.Dependency == ServiceDependency.Database).Available);
            Assert.IsTrue(report.Dependencies.Single(item => item.Dependency == ServiceDependency.RabbitMQ).Available);
            Assert.AreEqual(7, report.ReportId.Version);
        }
        finally { await host.StopAsync(TestContext.CancellationToken); }
    }
    [TestMethod]
    public void ConfiguredIdentityIsStableAcrossRestarts()
    {
        SelfTelemetryIdentity first = CreateIdentity("network-slot-1", false);
        SelfTelemetryIdentity second = CreateIdentity("network-slot-1", false);
        Assert.AreEqual(first.InstanceId, second.InstanceId);
        Assert.AreEqual("network-slot-1", first.InstanceId);
    }

    [TestMethod]
    public void SharedIisSiteConfigurationExpandsTheNodeAndDistinguishesSites()
    {
        SelfTelemetryIdentity site = CreateIdentity("orders/{MachineName}", false);
        Assert.AreEqual($"orders/{Environment.MachineName}", site.InstanceId);
        Assert.AreEqual(site.InstanceId, CreateIdentity("orders/{MachineName}", false).InstanceId);
        Assert.AreNotEqual(site.InstanceId, CreateIdentity("internal/{MachineName}", false).InstanceId);
    }

    [TestMethod]
    public void ContainerIdentityIsStableAndUnconfiguredProcessIsNotReused()
    {
        Assert.AreEqual(CreateIdentity(null, true).InstanceId, CreateIdentity(null, true).InstanceId);
        Assert.AreNotEqual(CreateIdentity(null, false).InstanceId, CreateIdentity(null, false).InstanceId);
    }

    private static SelfTelemetryIdentity CreateIdentity(string? instance, bool container)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vigiloom:SelfTelemetry:InstanceId"] = instance,
            ["Vigiloom:SelfTelemetry:Enabled"] = "true",
            ["DOTNET_RUNNING_IN_CONTAINER"] = container.ToString()
        });
        builder.AddVigiloomSelfTelemetry("Vigiloom.Network");
        using ServiceProvider services = builder.Services.BuildServiceProvider();
        return services.GetRequiredService<SelfTelemetryIdentity>();
    }

    private sealed class ReportHandler(TaskCompletionSource<SelfHealthReport> received) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            SelfHealthReport? report = await request.Content!.ReadFromJsonAsync<SelfHealthReport>(cancellationToken: token);
            received.TrySetResult(report!);
            return new(HttpStatusCode.NoContent);
        }
    }
}
