using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Infrastructure.Clients.Security;

namespace Vigiloom.Mcp.Tools;

internal sealed class IntelligenceTools(IntelligenceStatusAccess status,
    IntelligenceSettingsAccess settings,
    IntelligencePublicationAccess publication,
    IHttpContextAccessor http)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List feed status, versions and current source policy.")]
    public Task<IntelligenceSourcePage> ListIntelligenceSources(CancellationToken token, int page = 1) =>
        status.GetSourcesAsync(page, token);

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read stored revisions for a security feed.")]
    public async Task<IntelligenceRevisionPage> ListIntelligenceRevisions(CancellationToken token, Guid sourceId, int page = 1) =>
        await status.GetRevisionsAsync(sourceId, page, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Check import progress and coverage for the selected feed.")]
    public async Task<AdvisoryImportProgressView> GetAdvisoryImport(Guid sourceId, CancellationToken token) =>
        await status.GetAdvisoryProgressAsync(sourceId, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List source signature files for one revision.")]
    public async Task<SignatureFilePage> ListSignatureFiles(CancellationToken token, Guid sourceId, Guid revisionId, int page = 1) =>
        await status.GetSignatureFilesAsync(sourceId, revisionId, page, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read import issues for a feed file.")]
    public async Task<IocIssuePage> ListIocIssues(CancellationToken token, Guid sourceId, Guid revisionId, string path, int page = 1) =>
        await status.GetIocIssuesAsync(sourceId, revisionId, path, page, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("Read evidence for one signature file.")]
    public async Task<SignatureEvidenceView> GetSignatureEvidence(CancellationToken token, Guid sourceId, Guid revisionId, string path, int? contextLine = null, int page = 1) =>
        await status.GetSignatureEvidenceAsync(sourceId, revisionId, path, token, contextLine, page)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true),
     Description("List Sigma rule metadata in a feed revision.")]
    public async Task<SigmaRulePage> ListSigmaRevisionRules(CancellationToken token, Guid sourceId, Guid revisionId, int page = 1) =>
        await status.GetSigmaRulesAsync(sourceId, revisionId, page, token)
            ?? throw new McpException("No matching resource.");

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Change enabled state, update interval and import limits for a feed.")]
    public async Task<Change<IntelligencePolicyResult>> UpdateIntelligencePolicy(Guid sourceId, IntelligencePolicyUpdate input, CancellationToken token) =>
        new(await settings.UpdateAsync(sourceId, input, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Abandon an in-progress advisory import. Confirm with the user first.")]
    public async Task<Change<AdvisoryRecoveryResult>> AbandonAdvisoryImport(Guid sourceId, AdvisoryImportRecoveryRequest input, CancellationToken token) =>
        new(await settings.AbandonAsync(sourceId, input, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Activate a feed revision. Confirm offline data or large reductions with the user first.")]
    public async Task<Change<IntelligencePublicationResult>> ActivateIntelligenceRevision(Guid sourceId, IntelligenceActivationRequest input, CancellationToken token) =>
        new(await publication.ActivateAsync(sourceId, input.RevisionId, input.ExpectedActiveRevisionId, input.ExpectedVersion, input.ConfirmLargeReduction, input.ConfirmOfflineSource, http.ActorId(), token));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true),
     Description("Revoke a feed revision. Confirm with the user first.")]
    public async Task<Change<IntelligenceRevocationResult>> RevokeIntelligenceRevision(Guid sourceId, Guid revisionId, CancellationToken token) =>
        new(await publication.RevokeAsync(sourceId, revisionId, http.ActorId(), token));
}
