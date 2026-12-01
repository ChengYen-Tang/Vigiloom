using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vigiloom.Infrastructure.Telemetry;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
public sealed class SelfTelemetryIdentityTests
{
    [TestMethod]
    public void ConfiguredIdentityIsStableAcrossRestarts()
    {
        var first = CreateIdentity("network-slot-1", false);
        var second = CreateIdentity("network-slot-1", false);
        Assert.AreEqual(first.InstanceId, second.InstanceId);
        Assert.AreEqual("network-slot-1", first.InstanceId);
    }

    [TestMethod]
    public void ContainerIdentityIsStableAndUnconfiguredProcessIsNotReused()
    {
        Assert.AreEqual(CreateIdentity(null, true).InstanceId, CreateIdentity(null, true).InstanceId);
        Assert.AreNotEqual(CreateIdentity(null, false).InstanceId, CreateIdentity(null, false).InstanceId);
    }

    private static SelfTelemetryIdentity CreateIdentity(string? instance, bool container)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vigiloom:SelfTelemetry:InstanceId"] = instance,
            ["Vigiloom:SelfTelemetry:Enabled"] = "true",
            ["DOTNET_RUNNING_IN_CONTAINER"] = container.ToString()
        });
        builder.AddVigiloomSelfTelemetry("Vigiloom.Network");
        using var services = builder.Services.BuildServiceProvider();
        return services.GetRequiredService<SelfTelemetryIdentity>();
    }
}
