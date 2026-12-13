using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
public sealed class HostLogSourceTests
{
    [TestMethod]
    public void ChannelCatalog_ValidatesNativeNamesAndBounds()
    {
        Assert.IsTrue(new WindowsLogCatalog(["System", "Microsoft-Windows-Sysmon/Operational"]).IsValid());
        Assert.IsFalse(new WindowsLogCatalog(["invalid\nname"]).IsValid());
        Assert.IsFalse(new WindowsLogCatalog(new string[WindowsLogCatalog.Limit + 1]).IsValid());
    }

    [TestMethod]
    public void Change_CreatesNewGenerationAndRetirementPreventsIdentityReuse()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid actor = Guid.CreateVersion7();
        HostLogSource source = new(Guid.CreateVersion7(), AgentLogSourceKind.TextFile, "app", "/var/log/app.log", true,
            AgentTextLogMode.SingleLine, actor, now);
        AgentLogSourceSetting previous = source.ToSetting();
        Assert.IsFalse(source.Update("app", true, AgentTextLogMode.SingleLine, actor, now));
        Assert.AreEqual(previous.Generation, source.Generation);
        Assert.ThrowsExactly<ArgumentException>(() => source.Update("app", true, null, actor, now));
        Assert.AreEqual(previous, source.ToSetting());
        Assert.IsTrue(source.Update("app", false, AgentTextLogMode.IndentedContinuation, actor, now));
        Assert.AreNotEqual(previous.Generation, source.Generation);
        Assert.AreEqual(previous.SourceId, source.Id);
        Assert.AreEqual(previous.Target, source.Target);
        Assert.IsTrue(AgentLogSettingsSnapshot.Create([source.ToSetting()]).CanFollow(AgentLogSettingsSnapshot.Create([previous])));
        source.Retire(actor, now);
        Assert.IsNotNull(source.RetiredAt);
        Assert.IsFalse(source.Enabled);
        Assert.ThrowsExactly<InvalidOperationException>(() => source.Update("app", true, AgentTextLogMode.SingleLine, actor, now));
    }
}
