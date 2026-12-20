using Vigiloom.Contracts.Publishing;
using Vigiloom.Resources.Domain;

namespace Vigiloom.Resources.Tests;

[TestClass]
public sealed class DevicePublicationPeriodTests
{
    [TestMethod]
    public void PublicationPeriod_TracksRevocationAndExplicitRestart()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        Device device = new("Router", "router.example", false, start);
        device.SetPublication(true, PublicationPolicy.BaselineVersion, start);
        Assert.AreEqual(Device.PendingPublicSince, device.PublicSince);
        device.ConfirmPublicSince(start);
        Assert.AreEqual(start, device.PublicSince);
        device.SetPublication(true, PublicationPolicy.BaselineVersion, start.AddMinutes(2));
        Assert.AreEqual(start, device.PublicSince);
        device.SetPublication(true, PublicationPolicy.BaselineVersion, start.AddMinutes(3), restartPublicPeriod: true);
        Assert.AreEqual(Device.PendingPublicSince, device.PublicSince);
        device.ConfirmPublicSince(start.AddMinutes(3));
        Assert.AreEqual(start.AddMinutes(3), device.PublicSince);
        device.SetPublication(false, null, start.AddMinutes(4));
        Assert.IsNull(device.PublicSince);
        device.SetPublication(true, PublicationPolicy.BaselineVersion, start.AddMinutes(5));
        Assert.AreEqual(Device.PendingPublicSince, device.PublicSince);
        device.ConfirmPublicSince(start.AddMinutes(5));
        Assert.AreEqual(start.AddMinutes(5), device.PublicSince);
        device.Archive(start.AddMinutes(6));
        Assert.IsFalse(device.IsPublic);
        Assert.IsNull(device.PublicSince);
    }
}
