using Vigiloom.Infrastructure.Clients.Activity;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Web.Diagnostics;

internal sealed class AgentIdentityAuditFeed(AuditQueryReader audit)
{
    public async Task<AuditFeedPage> QueryAsync(OperationAuditQuery query, CancellationToken token)
    {
        OperationAuditPage page = await audit.QueryAgentRegistrationAsync(query, token);
        AuditFeedEntry[] entries = page.Items.Select(item =>
        {
            AgentRegistrationRecorded? registration = item.AgentRegistration;
            AgentVersionAssigned? assignment = item.AgentAssignment;
            AuditFeedAction action = registration?.Action switch
            {
                AgentRegistrationAction.EnrollmentIssued => AuditFeedAction.EnrollmentIssued,
                AgentRegistrationAction.EnrollmentRevoked => AuditFeedAction.EnrollmentRevoked,
                AgentRegistrationAction.AgentEnrolled => AuditFeedAction.AgentEnrolled,
                AgentRegistrationAction.AgentRevoked => AuditFeedAction.AgentRevoked,
                AgentRegistrationAction.RotationStarted => AuditFeedAction.RotationStarted,
                AgentRegistrationAction.RotationFinished => AuditFeedAction.RotationFinished,
                AgentRegistrationAction.DiagnosticCollectionRequested => AuditFeedAction.AgentDiagnosticCollectionRequested,
                AgentRegistrationAction.RestartRequested => AuditFeedAction.AgentRestartRequested,
                AgentRegistrationAction.DiagnosticDownloaded => AuditFeedAction.AgentDiagnosticDownloaded,
                _ when assignment is not null => assignment.PackageId is null ? AuditFeedAction.AgentVersionAssignmentCancelled : AuditFeedAction.AgentVersionAssigned,
                _ => AuditFeedAction.Unknown
            };
            return new AuditFeedEntry(item.OccurredAt, registration?.AgentActor == true ? null : item.ActorId,
                item.ResourceId, action, AuditFeedOutcome.Recorded, Reference: registration?.DiagnosticId?.ToString("D"),
                AgentId: registration?.AgentId ?? assignment?.AgentId,
                AgentVersion: assignment is null ? null : new(assignment.PreviousPackageId, assignment.PackageId));
        }).ToArray();
        return new(AuditFeedSource.AgentIdentity, entries, page.Page, page.HasMore, page.LimitReached);
    }
}
