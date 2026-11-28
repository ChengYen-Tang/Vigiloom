using System.Text.Json;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Application.Intelligence.Advisories;

namespace Vigiloom.Security.Tests;

[TestClass]
public sealed class SharedInputValidationTests
{
    [TestMethod]
    public void SigmaValidationAndExistingCursorsRemainCompatible()
    {
        var source = Guid.CreateVersion7(); var revision = Guid.CreateVersion7(); var agent = Guid.CreateVersion7();
        var previousCursor = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { SourceId = source, RevisionId = revision, ActivationVersion = "v", AfterPath = "rules/test.yml" }));
        Assert.IsTrue(SigmaRuleValidation.ValidCursor(previousCursor));
        Assert.IsTrue(SigmaRuleValidation.TryReadCursor(previousCursor, out var cursor));
        Assert.AreEqual(source, cursor!.SourceId);
        Assert.IsFalse(SigmaRuleValidation.ValidCursor("not base64"));
        var first = new SigmaRuleTestSample(agent, Guid.CreateVersion7(), SigmaExpectedOutcome.Match);
        var second = new SigmaRuleTestSample(agent, Guid.CreateVersion7(), SigmaExpectedOutcome.NoMatch);
        var valid = new SigmaRuleTestRequest("rules/test.yml", [first, second]);
        Assert.IsTrue(SigmaRuleValidation.Valid(valid));
        Assert.AreEqual(SigmaRuleService.Valid(valid), SigmaRuleValidation.Valid(valid));
        Assert.IsFalse(SigmaRuleValidation.Valid(valid with { Samples = [first, first] }));
        Assert.IsTrue(IntelligenceInputValidation.Valid(new AdvisoryCredentialUpdate("v", true, null)));
        Assert.AreEqual(AdvisoryCredentials.Valid(new AdvisoryCredentialUpdate("v", false, "a b")), IntelligenceInputValidation.Valid(new AdvisoryCredentialUpdate("v", false, "a b")));
    }
}
