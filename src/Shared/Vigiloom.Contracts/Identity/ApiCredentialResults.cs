namespace Vigiloom.Contracts.Identity;

public enum ApiCredentialStatus { Success, InvalidInput, InvalidPassword, NotFound }
public sealed record ApiCredentialIssueResult(ApiCredentialStatus Status, string? Secret);
public sealed record ApiCredentialSummary(Guid Id, string Name, bool CanWrite, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt);
public sealed record ApiCredentialPage(IReadOnlyList<ApiCredentialSummary> Credentials, int TotalCount, int Page, int PageSize);
