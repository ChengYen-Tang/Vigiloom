namespace Vigiloom.Contracts.Intelligence;

public sealed record SigmaEvidence(Guid RevisionId, string Path, string Content,
    IReadOnlyList<SigmaRuleException>? Exceptions, bool BaseSpecified, string? BaseRule);
