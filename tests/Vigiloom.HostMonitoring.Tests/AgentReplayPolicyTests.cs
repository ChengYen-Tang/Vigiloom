using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Application;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
public sealed class AgentReplayPolicyTests
{
    [TestMethod]
    public void ReplayWindow_UsesInclusiveBoundaries()
    {
        DateTimeOffset now = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        Assert.IsNull(AgentReplayWindow.Classify(now.AddHours(-24), now));
        Assert.AreEqual(BatchReceiptStatus.Expired, AgentReplayWindow.Classify(now.AddHours(-24).AddTicks(-1), now));
        Assert.IsNull(AgentReplayWindow.Classify(now.AddMinutes(5), now));
        Assert.AreEqual(BatchReceiptStatus.TimestampAhead, AgentReplayWindow.Classify(now.AddMinutes(5).AddTicks(1), now));
    }

    [TestMethod]
    public void ReplayWindow_ShorteningPreservesEarlierObligationsThroughDeadline()
    {
        DateTimeOffset changed = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        TimeSpan sevenDays = TimeSpan.FromDays(7);
        TimeSpan oneDay = TimeSpan.FromDays(1);
        TimeSpan skew = TimeSpan.FromMinutes(5);
        DateTimeOffset deadline = AgentReplayWindow.TransitionDeadline(changed, sevenDays, skew);
        ReplayWindowObligation[] obligations = [new ReplayWindowObligation(sevenDays, deadline)];
        DateTimeOffset futureDated = changed.Add(skew);

        foreach (DateTimeOffset now in new[] { deadline.AddTicks(-1), deadline })
        {
            TimeSpan effective = AgentReplayWindow.EffectiveWindow(oneDay, now, obligations);
            Assert.AreEqual(sevenDays, effective);
            Assert.IsNull(AgentReplayWindow.Classify(futureDated, now, effective, skew, null));
        }
        DateTimeOffset after = deadline.AddTicks(1);
        Assert.AreEqual(oneDay, AgentReplayWindow.EffectiveWindow(oneDay, after, obligations));
        Assert.AreEqual(BatchReceiptStatus.Expired,
            AgentReplayWindow.Classify(futureDated, after, oneDay, skew, null));
    }

    [TestMethod]
    public void ReplayWindow_OverlappingGenerationsAndCleanupFenceRemainIndependent()
    {
        DateTimeOffset now = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        ReplayWindowObligation[] obligations =
        [
            new ReplayWindowObligation(TimeSpan.FromDays(7), now.AddTicks(-1)),
            new ReplayWindowObligation(TimeSpan.FromDays(3), now),
            new ReplayWindowObligation(TimeSpan.FromDays(2), now.AddHours(1))
        ];
        TimeSpan effective = AgentReplayWindow.EffectiveWindow(TimeSpan.FromDays(1), now, obligations);
        Assert.AreEqual(TimeSpan.FromDays(3), effective);
        DateTimeOffset fence = now.AddDays(-2);
        Assert.IsNull(AgentReplayWindow.Classify(fence, now, effective, TimeSpan.FromMinutes(5), fence));
        Assert.AreEqual(BatchReceiptStatus.Expired,
            AgentReplayWindow.Classify(fence.AddTicks(-1), now, effective, TimeSpan.FromMinutes(5), fence));
        Assert.AreEqual(TimeSpan.FromDays(2), AgentReplayWindow.EffectiveWindow(TimeSpan.FromDays(1), now.AddTicks(1), obligations));
    }

    [TestMethod]
    public void InboxSettings_RequireCutoverPreservePriorWindowAndRejectClockRollback()
    {
        DateTimeOffset start = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        AgentReplayPolicy policy = new();
        Assert.IsFalse(policy.BeginCleanupCutover(start));
        Assert.IsTrue(policy.InitializeFresh(start));
        Assert.IsFalse(policy.BeginCleanupCutover(start.AddTicks(-1)));
        Assert.IsTrue(policy.BeginCleanupCutover(start));
        Assert.AreEqual(start.AddDays(7), policy.LegacyReceiptsRetainUntil);
        Assert.IsFalse(policy.BeginCleanupCutover(start.AddHours(1)));
        AgentReplayGeneration? prior = policy.ChangeInboxSettings(3600, 7, start.AddMinutes(1));
        Assert.IsNotNull(prior);
        Assert.AreEqual(86400, prior.WindowSeconds);
        Assert.AreEqual(start.AddMinutes(1).AddHours(24).AddMinutes(5), prior.ValidThrough);
        AgentReplayGeneration? second = policy.ChangeInboxSettings(600, 7, start.AddMinutes(2));
        Assert.IsNotNull(second);
        Assert.AreEqual(3600, second.WindowSeconds);
        Assert.AreEqual(start.AddMinutes(2).AddHours(1).AddMinutes(5), second.ValidThrough);
        Assert.Throws<InvalidOperationException>(() => policy.ChangeInboxSettings(1200, 7, start.AddMinutes(1)));
        Assert.AreEqual(600, policy.ReplayWindowSeconds);
        Assert.AreEqual(start.AddDays(7), policy.LegacyReceiptsRetainUntil);
        Assert.AreEqual(start.AddMinutes(2), policy.InboxSettingsChangedAt);
        Assert.Throws<ArgumentException>(() => policy.ChangeInboxSettings(86400, 1, start.AddMinutes(3)));
    }

    [TestMethod]
    public void InboxSettings_RetentionCoversReplayWindowAndClockSkew()
    {
        Assert.IsTrue(AgentInboxPolicyLimits.IsValid(86100, 1));
        Assert.IsFalse(AgentInboxPolicyLimits.IsValid(86101, 1));
        Assert.IsTrue(AgentInboxPolicyLimits.IsValid(86400, 7));
        Assert.IsFalse(AgentInboxPolicyLimits.IsValid(0, 7));
        Assert.IsFalse(AgentInboxPolicyLimits.IsValid(2592001, 3650));
        Assert.IsFalse(AgentInboxPolicyLimits.IsValid(86400, 3651));
    }

    [TestMethod]
    public void Activate_OnlyOnceAndEnforceAfterTheOriginalGrace()
    {
        AgentReplayPolicy? policy = new();
        DateTimeOffset start = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        Assert.IsTrue(policy.Activate(start));
        Assert.AreEqual(AgentReplayPhase.Grace, policy.Phase);
        Assert.AreEqual(start.AddHours(24).AddMinutes(5), policy.GraceUntil);
        Assert.IsFalse(policy.Activate(start.AddHours(1)));
        Assert.AreEqual(start, policy.ActivatedAt);
        Assert.IsFalse(policy.Enforce(policy.GraceUntil!.Value.AddTicks(-1)));
        Assert.IsTrue(policy.Enforce(policy.GraceUntil.Value));
        Assert.AreEqual(AgentReplayPhase.Enforced, policy.Phase);
        Assert.IsFalse(policy.Activate(start.AddDays(2)));
        Assert.IsFalse(policy.Enforce(start.AddDays(2)));
    }

    [TestMethod]
    public void Enforce_WithoutActivationDoesNotChangePolicy()
    {
        AgentReplayPolicy policy = new();
        Assert.IsFalse(policy.Enforce(DateTimeOffset.UtcNow));
        Assert.AreEqual(AgentReplayPhase.Disabled, policy.Phase);
        Assert.IsNull(policy.ActivatedAt);
        Assert.IsNull(policy.GraceUntil);
        Assert.IsNull(policy.EnforcedAt);
    }
}
