using Vigiloom.Resources.Domain;
using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Resources.Tests;

[TestClass]
public sealed class ApplicationCandidateTests
{
    [TestMethod]
    public void Observe_ContinuousAndExpiredReportsUseTheCorrectWindow()
    {
        DateTimeOffset first = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        ApplicationCandidate candidate = new(Guid.CreateVersion7(), "orders", "production", "Orders", "", first);
        candidate.Observe("Orders API", first.AddMinutes(3));
        Assert.AreEqual(first, candidate.FirstSeen);
        Assert.AreEqual(first.AddMinutes(3), candidate.LastSeen);
        candidate.Observe("Orders API", first.AddMinutes(6).AddTicks(1));
        Assert.AreEqual(first.AddMinutes(6).AddTicks(1), candidate.FirstSeen);
        candidate.Observe("Orders API", first.AddMinutes(1));
        Assert.AreEqual(first.AddMinutes(1), candidate.FirstSeen);
        Assert.AreEqual(first.AddMinutes(1), candidate.LastSeen);
    }

    [TestMethod]
    public void Approve_DefaultsToPrivateAndPreservesTrustedIdentity()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid source = Guid.CreateVersion7();
        ApplicationCandidate candidate = new(source, "orders", "production", "Orders", "", now);
        ApplicationService service = new(candidate, now);
        Assert.AreEqual(7, service.Id.Version);
        Assert.AreEqual(source, service.SourceId);
        Assert.AreEqual("orders", service.ServiceKey);
        Assert.AreEqual("production", service.Environment);
        Assert.IsFalse(service.IsPublic);
        Assert.IsNull(service.RevokedAt);
    }

    [TestMethod]
    public void PublicationPeriod_OnlyRestartsAfterPrivacyIsRevoked()
    {
        DateTimeOffset now = new(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);
        ApplicationCandidate candidate = new(Guid.CreateVersion7(), "orders", "production", "Orders", "", now);
        ApplicationService service = new(candidate, now);
        Assert.IsNull(service.PublicSince);

        service.SetPublication(true, PublicationPolicy.BaselineVersion, now.AddMinutes(1));
        Assert.AreEqual(DateTimeOffset.MaxValue, service.PublicSince);
        service.ConfirmPublicSince(now.AddMinutes(1));
        Assert.AreEqual(now.AddMinutes(1), service.PublicSince);
        service.SetPublication(true, PublicationPolicy.BaselineVersion, now.AddMinutes(2));
        Assert.AreEqual(now.AddMinutes(1), service.PublicSince);
        service.SetPublication(true, PublicationPolicy.ServiceHistoryVersion, now.AddMinutes(2));
        Assert.AreEqual(DateTimeOffset.MaxValue, service.PublicSince);
        service.ConfirmPublicSince(now.AddMinutes(2));
        service.Stop(now.AddMinutes(3));
        service.Resume(now.AddMinutes(4));
        Assert.AreEqual(now.AddMinutes(2), service.PublicSince);
        service.SetPublication(false, null, now.AddMinutes(5));
        Assert.IsNull(service.PublicSince);
        service.SetPublication(true, PublicationPolicy.BaselineVersion, now.AddMinutes(6));
        Assert.AreEqual(DateTimeOffset.MaxValue, service.PublicSince);
        service.ConfirmPublicSince(now.AddMinutes(6));
        Assert.AreEqual(now.AddMinutes(6), service.PublicSince);
    }
}
