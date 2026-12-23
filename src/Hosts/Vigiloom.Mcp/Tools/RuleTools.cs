using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Infrastructure.Clients.Security;

namespace Vigiloom.Mcp.Tools;

internal sealed class RuleTools(SigmaRuleAccess sigma,
    SigmaEvidenceAccess evidence,
    CustomBaselineAccess baseline,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read active Sigma detection rules using cursor pagination.")]
    public Task<SigmaDetectionRulePage> ListSigmaRules(CancellationToken token, string? cursor = null) =>
        sigma.GetAsync(cursor, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List the current state of Sigma detection rules.")]
    public Task<SigmaRuleStatePage> ListSigmaRuleStates(CancellationToken token, int page = 1) =>
        sigma.GetStatesAsync(page, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read rule evidence for a saved replay test.")]
    public async Task<SigmaEvidence> GetSigmaTestEvidence(Guid testId, CancellationToken token) =>
        await evidence.GetAsync(testId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true),
     Description("Replay sample records against a Sigma rule and save the result.")]
    public async Task<RuleTest> TestSigmaRule(SigmaRuleTestRequest input, CancellationToken token)
    {
        (SigmaRuleTestStatus Status, SigmaRuleTestResponse? Result) test = await sigma.TestAsync(input, http.ActorId(), token);
        return new(test.Status, test.Result);
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Enable a tested Sigma rule or disable its active selection.")]
    public async Task<Change<SigmaRuleChangeStatus>> SetSigmaRuleState(SigmaRuleStateRequest input, CancellationToken token) =>
        new(await sigma.SetAsync(input, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read a baseline check from a specified revision.")]
    public async Task<BaselineCheck> GetBaselineCheck(Guid sourceId, Guid revisionId, CancellationToken token) =>
        await baseline.ReadAsync(sourceId, revisionId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read a custom baseline draft and current version.")]
    public async Task<CustomBaselineDraft> GetBaselineDraft(Guid sourceId, Guid revisionId, CancellationToken token) =>
        await baseline.ReadDraftAsync(sourceId, revisionId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read the currently published baseline for a source.")]
    public Task<BaselineSourceSnapshot> GetActiveBaseline(Guid sourceId, CancellationToken token) =>
        baseline.GetActiveAsync(sourceId, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Stage a custom baseline. Use manage_intelligence.activate_intelligence_revision for publication.")]
    public Task<CustomBaselineStageResult> SaveBaselineDraft(CancellationToken token, BaselineCheck input, Guid? sourceId = null, string? expectedVersion = null) =>
        baseline.SaveAsync(sourceId, expectedVersion, input, http.ActorId(), token);
}

internal sealed record RuleTest(SigmaRuleTestStatus Status, SigmaRuleTestResponse? Result);
