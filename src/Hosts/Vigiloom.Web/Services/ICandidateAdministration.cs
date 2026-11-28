using Vigiloom.Contracts.Services;

namespace Vigiloom.Web.Services;

internal enum ApprovalStatus { Approved, AlreadyApproved, NotFound, Expired, SourceUnavailable, Busy }
internal sealed record ApprovalResult(ApprovalStatus Status, Guid? ServiceId = null);
internal interface ICandidateAdministration
{
    Task<IReadOnlyList<CandidateSummary>> ListAsync(int page, CancellationToken token);
    Task<ApprovalResult> ApproveAsync(Guid candidateId, Guid actorId, CancellationToken token);
}
