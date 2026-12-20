namespace Vigiloom.Contracts.Identity;

public enum ApiCredentialStatus { Success, InvalidInput, InvalidPassword, NotFound }
public sealed record ApiCredentialIssueResult(ApiCredentialStatus Status, string? Secret);
public sealed record ApiCredentialSummary(Guid Id, string Name, bool CanWrite, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt);
public enum CredentialFilter { All, Active, Expired, Revoked }
public sealed record ApiCredentialPage(IReadOnlyList<ApiCredentialSummary> Credentials, int TotalCount, int Page, int PageSize,
    DateTimeOffset AsOf, ApiCredentialSummary? Selected);
