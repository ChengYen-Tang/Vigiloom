using System.Net.Http.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Web.Services;

internal sealed class RemoteCandidateAdministration(HttpClient client) : ICandidateAdministration
{
    public async Task<IReadOnlyList<CandidateSummary>> ListAsync(int page, CancellationToken token)
    {
        var candidates = await client.GetFromJsonAsync<ApplicationCandidateInfo[]>($"internal/v1/application-candidates?page={page}", token)
            ?? throw new InvalidOperationException("Resource service returned an empty candidate list.");
        return candidates.Select(c => new CandidateSummary(c.Id, c.SourceId, c.ServiceKey, c.Environment, c.DisplayName,
            c.FirstSeen, c.LastSeen, c.SourceName, c.ServiceNamespace)).ToArray();
    }

    public async Task<ApprovalResult> ApproveAsync(Guid candidateId, Guid actorId, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync($"internal/v1/application-candidates/{candidateId:D}/approve", new ApplicationApprovalRequest(actorId), token);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ApplicationApprovalResult>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resource service returned an empty approval result.");
        var status = result.Status switch
        {
            ApplicationApprovalStatus.Approved => ApprovalStatus.Approved,
            ApplicationApprovalStatus.AlreadyApproved => ApprovalStatus.AlreadyApproved,
            ApplicationApprovalStatus.NotFound => ApprovalStatus.NotFound,
            ApplicationApprovalStatus.Expired => ApprovalStatus.Expired,
            _ => ApprovalStatus.SourceUnavailable
        };
        return new(status, result.ServiceId);
    }

}
