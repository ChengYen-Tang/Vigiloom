using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class WindowsPatchCorrelationTests(TestContext context)
{
    [TestMethod]
    public void CumulativeUpdateRequiresAnUnbrokenScopedChainAndTheRunningBuild()
    {
        const string product = "Windows Server 2019";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WindowsPatchEvidence installed = new(InventorySource.WindowsUpdate, Guid.CreateVersion7(), InventoryOutcome.Partial, now,
            [new("item", "patch", UpdateInstalled: true, UpdateRebootRequired: false, UpdateKbs: ["5143582"])]);
        WindowsCatalogEvidence root = new(product, "5143582", Guid.CreateVersion7().ToString("D"), now, ["5134640"]);
        WindowsProductCandidate current = Candidate("5143582", "10.0.17763.9625", null);
        WindowsProductCandidate bridge = Candidate("5134640", "10.0.17763.9623", "5131085");
        WindowsProductCandidate target = Candidate("5131085", "10.0.17763.9487", null);
        WindowsProductAssessment assessment = new(WindowsEvaluationStatus.Ready, Product: product, Updates: installed,
            Candidates: [current, bridge, target], RunningBuild: new Version(10, 0, 17763, 9625));
        WindowsCveEvidence result = Evaluate(assessment, root);
        Assert.AreEqual(MatchState.Fixed, WindowsPatchCorrelation.Classify(result, false));
        Assert.AreEqual("5131085", result.Cumulative?.ReplacedKb);
        Assert.AreEqual("5143582", result.SupersedingKbs!.Single());
        Assert.IsEmpty(result.CatalogReferences!);
        Assert.AreEqual(result.Cumulative, WindowsFindingDetailsReader.Read(System.Text.Json.JsonSerializer.Serialize(result))!.Cumulative);
        AssertUnknown(assessment with { RunningBuild = null }, root);
        AssertUnknown(assessment with { RunningBuild = new Version(10, 0, 17763, 9626) }, root);
        AssertUnknown(assessment with { Candidates = [current, target] }, root);
        AssertUnknown(assessment with { Candidates = [current, bridge with { ProductReference = null }, target] }, root);
        AssertUnknown(assessment with { Candidates = [current, bridge, Candidate("5134640", "10.0.17763.9623", "5131086"), target] }, root);
        AssertUnknown(assessment with { Candidates = [current, bridge, Candidate("5131085", "10.0.20348.1000", null)] }, root);
        AssertUnknown(assessment with { Candidates = [current, bridge, Candidate("5131085", "10.0.17763.9624", null)] }, root);
        AssertUnknown(assessment with { Updates = installed with { Items = [installed.Items.Single() with { UpdateRebootRequired = true }] } }, root);
        AssertUnknown(assessment, root with { Product = "Windows Server 2022" });
        AssertUnknown(assessment, root with { ObservedAt = now.AddDays(-2) });

        static WindowsProductCandidate Candidate(string kb, string build, string? previous) =>
            new("2026-Dec", $"CVE-2026-{kb}", true, [new("p", kb, build, previous, "Security Update")], false, true);
        WindowsCveEvidence Evaluate(WindowsProductAssessment input, WindowsCatalogEvidence relation) =>
            WindowsPatchCorrelation.Correlate(input, [relation], now, context.CancellationToken).Single(x => x.Cve == target.Cve);
        void AssertUnknown(WindowsProductAssessment input, WindowsCatalogEvidence relation) =>
            Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(Evaluate(input, relation), false));
    }

    [TestMethod]
    public void Correlate_UsesOnlyInstalledObservationsAndKeepsActionAndRebootEvidence()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WindowsPatchEvidence quickFix = new(InventorySource.WindowsQuickFix, Guid.CreateVersion7(), InventoryOutcome.Complete, now,
            [new("KB1234567", "patch")]);
        WindowsPatchEvidence updates = new(InventorySource.WindowsUpdate, Guid.CreateVersion7(), InventoryOutcome.Partial, now,
            [new("a", "installed", UpdateInstalled: true, UpdateRebootRequired: true, UpdateKbs: ["2345678"]),
             new("b", "not installed", UpdateInstalled: false, UpdateKbs: ["3456789"])]);
        WindowsProductCandidate candidate = new("2025-Nov", "CVE-2025-1234", true,
            [new("p", "1234567", null, null, null), new("p", "2345678", null, null, null), new("p", "3456789", null, null, null)], true);
        WindowsProductAssessment assessment = new(WindowsEvaluationStatus.Ready, Candidates: [candidate], QuickFix: quickFix, Updates: updates);

        WindowsCveEvidence result = WindowsPatchCorrelation.Correlate(assessment, token: context.CancellationToken).Single();
        Assert.AreSequenceEqual(new[] { "1234567", "2345678" }, result.ObservedKbs.ToArray());
        Assert.IsTrue(result.HasCustomerActionNotice);
        Assert.IsTrue(result.RebootObserved);
        Assert.IsFalse(result.AmbiguousProduct);
    }

    [TestMethod]
    public void Classify_ReportsVendorProductRiskWithoutClaimingPatchStatus()
    {
        WindowsCveEvidence evidence = new("CVE-2025-1234", [], false, false, false, true);
        Assert.AreEqual(MatchState.Affected, WindowsPatchCorrelation.Classify(evidence, catalogComplete: true));
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(evidence, catalogComplete: false));
        Assert.AreEqual(MatchState.Fixed, WindowsPatchCorrelation.Classify(evidence with { ObservedKbs = ["1234567"] }, catalogComplete: false));
        Assert.AreEqual(MatchState.Fixed, WindowsPatchCorrelation.Classify(evidence with { SupersedingKbs = ["5031364"] }, catalogComplete: false));
        Assert.AreEqual(MatchState.Fixed, WindowsPatchCorrelation.Classify(evidence with { ObservedKbs = ["1234567"] }, catalogComplete: true));
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(evidence with { ObservedKbs = ["1234567"], RebootObserved = true }, catalogComplete: true));
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(evidence with { ObservedKbs = ["1234567"], AmbiguousProduct = true }, catalogComplete: true));
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(evidence with { AmbiguousProduct = true }, catalogComplete: true));
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(evidence with { VendorKnownAffected = false }, catalogComplete: true));
    }

    [TestMethod]
    public void Correlate_TreatsConflictingProductStatusesAcrossDocumentsAsUnknown()
    {
        WindowsProductCandidate known = new("2025-Nov", "CVE-2025-1234", true, [], false, true);
        WindowsProductCandidate conflicting = new("2025-Dec", "CVE-2025-1234", true, [], false, false, true);
        WindowsProductAssessment assessment = new(WindowsEvaluationStatus.Ready, Candidates: [known, conflicting]);
        WindowsCveEvidence result = WindowsPatchCorrelation.Correlate(assessment, token: context.CancellationToken).Single();
        Assert.IsTrue(result.VendorKnownAffected);
        Assert.IsTrue(result.AmbiguousProduct);
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(result, catalogComplete: true));
        WindowsProductAssessment sameDocumentConflict = assessment with { Candidates = [known with { OtherProductStatus = true }] };
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(WindowsPatchCorrelation.Correlate(sameDocumentConflict, token: context.CancellationToken).Single(), catalogComplete: true));
    }

    [TestMethod]
    public void Correlate_ReportsHighestVendorSeverityWithoutChangingMatchState()
    {
        WindowsProductCandidate[] candidates =
        [
            new WindowsProductCandidate("2025-Nov", "CVE-2025-1234", true, [], false, Severities: ["Moderate"]),
            new WindowsProductCandidate("2025-Dec", "CVE-2025-1234", true, [], false, Severities: ["Critical"])
        ];
        WindowsProductAssessment assessment = new(WindowsEvaluationStatus.Ready, Candidates: candidates);
        WindowsCveEvidence? result = WindowsPatchCorrelation.Correlate(assessment, token: context.CancellationToken).Single();
        Assert.AreEqual("Critical", result.MicrosoftSeverity);
        Assert.AreEqual(MatchState.Unknown, WindowsPatchCorrelation.Classify(result, catalogComplete: true));
        Assert.AreEqual("Critical", WindowsFindingDetailsReader.Read(System.Text.Json.JsonSerializer.Serialize(result))!.MicrosoftSeverity);
    }

    [TestMethod]
    public void Correlate_UsesOnlyInstalledReplacementFromSameProduct()
    {
        const string product = "Windows Server 2022";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WindowsPatchEvidence quickFix = new(InventorySource.WindowsQuickFix, Guid.CreateVersion7(), InventoryOutcome.Complete, now,
            [new("KB5031364", "installed update")]);
        WindowsProductCandidate candidate = new("2023-Oct", "CVE-2023-1234", true,
            [new("p", "5006699", null, null, null)], false, true);
        WindowsProductAssessment assessment = new(WindowsEvaluationStatus.Ready, Product: product, Candidates: [candidate], QuickFix: quickFix);
        WindowsCatalogEvidence relation = new(product, "5031364", "db2ed84f-9b54-41f7-b056-eb5d42725946", now, ["5006699"]);
        WindowsCveEvidence? result = WindowsPatchCorrelation.Correlate(assessment, [relation], now, context.CancellationToken).Single();
        Assert.AreSequenceEqual(new[] { "5031364" }, result.SupersedingKbs!.ToArray());
        Contracts.Vulnerabilities.WindowsCatalogReference reference = result.CatalogReferences!.Single();
        Assert.AreEqual("5031364", reference.InstalledKb);
        Assert.AreEqual("5006699", reference.SupersededKb);
        Assert.AreEqual(Guid.Parse(relation.UpdateId), reference.UpdateId);
        Assert.AreEqual(now, reference.ObservedAt);
        Contracts.Vulnerabilities.WindowsFindingDetails? saved = WindowsFindingDetailsReader.Read(System.Text.Json.JsonSerializer.Serialize(result));
        Assert.IsNotNull(saved);
        Assert.AreEqual(reference, saved.CatalogReferences!.Single());
        Assert.AreEqual(MatchState.Fixed, WindowsPatchCorrelation.Classify(result, catalogComplete: true));
        WindowsCveEvidence? wrongProduct = WindowsPatchCorrelation.Correlate(assessment, [relation with { Product = "Windows Server 2019" }], now, context.CancellationToken).Single();
        Assert.IsEmpty(wrongProduct.SupersedingKbs!);
        Assert.AreEqual(MatchState.Affected, WindowsPatchCorrelation.Classify(wrongProduct, catalogComplete: true));
        WindowsCveEvidence? absent = WindowsPatchCorrelation.Correlate(assessment, [relation with { InstalledKb = "5031365" }], now, context.CancellationToken).Single();
        Assert.IsEmpty(absent.SupersedingKbs!);
        WindowsCveEvidence? stale = WindowsPatchCorrelation.Correlate(assessment, [relation with { ObservedAt = now.AddDays(-2) }], now, context.CancellationToken).Single();
        Assert.IsEmpty(stale.SupersedingKbs!);
        WindowsCveEvidence? future = WindowsPatchCorrelation.Correlate(assessment, [relation with { ObservedAt = now.AddSeconds(1) }], now, context.CancellationToken).Single();
        Assert.IsEmpty(future.SupersedingKbs!);
        WindowsCveEvidence? malformed = WindowsPatchCorrelation.Correlate(assessment, [relation with { UpdateId = "invalid" }], now, context.CancellationToken).Single();
        Assert.IsEmpty(malformed.SupersedingKbs!);
        Assert.ThrowsExactly<InvalidDataException>(() => WindowsPatchCorrelation.Correlate(assessment,
            [relation with { SupersededKbs = Enumerable.Repeat("5006699", 50_001).ToArray() }], now, context.CancellationToken));
    }

    [TestMethod]
    public void Correlate_LimitsOptionalSourceDetailsWithoutDiscardingTheAssessment()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        const string product = "Windows Server 2022";
        InventoryEntry[] patches = Enumerable.Range(0, 41).Select(x => new InventoryEntry($"{5031300 + x}", "patch")).ToArray();
        WindowsPatchEvidence quickFix = new(InventorySource.WindowsQuickFix, Guid.CreateVersion7(), InventoryOutcome.Complete, now, patches);
        WindowsProductCandidate candidate = new("2023-Oct", "CVE-2023-1234", true,
            [new("p", "5006699", null, null, null)], false, true);
        WindowsProductAssessment assessment = new(WindowsEvaluationStatus.Ready, Product: product, Candidates: [candidate], QuickFix: quickFix);
        WindowsCatalogEvidence[] relations = patches.Select(x => new WindowsCatalogEvidence(product, x.Key, "db2ed84f-9b54-41f7-b056-eb5d42725946", now, ["5006699"])).ToArray();
        WindowsCveEvidence? result = WindowsPatchCorrelation.Correlate(assessment, relations, now, context.CancellationToken).Single();
        Assert.HasCount(41, result.SupersedingKbs!);
        Assert.HasCount(40, result.CatalogReferences!);
        Assert.IsTrue(result.CatalogReferencesTruncated);
        Assert.AreEqual(MatchState.Fixed, WindowsPatchCorrelation.Classify(result, catalogComplete: true));
        Assert.IsNotNull(WindowsFindingDetailsReader.Read(System.Text.Json.JsonSerializer.Serialize(result)));
    }
}
