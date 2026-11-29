namespace Vigiloom.Contracts.Intelligence;

public enum KevOfflineImportResult { Imported, Invalid, Unavailable, Busy, Conflict }

public enum IntelligencePublicationResult { Published, Unchanged, NotFound, Conflict, Unavailable, ConfirmationRequired, OfflineConfirmationRequired }

public enum IntelligencePolicyResult { Updated, Unchanged, NotFound, Conflict, Invalid }

public enum IntelligenceRevocationResult { Revoked, AlreadyRevoked, NotFound }

public enum AdvisoryCredentialResult { Updated, Unchanged, NotFound, Conflict }

public enum AdvisoryRecoveryResult { Abandoned, NotFound, Conflict }

public enum CustomBaselineStageStatus { Staged, Unchanged, Invalid, NotFound, Conflict, LimitReached, Revoked }

public sealed record CustomBaselineStageResult(CustomBaselineStageStatus Status, Guid? SourceId = null, Guid? RevisionId = null);

public sealed record CustomBaselineDraft(BaselineCheck Check, string SourceVersion);
