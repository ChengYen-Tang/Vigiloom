namespace Vigiloom.Contracts.Identity;

[Flags]
public enum TokenUse { None = 0, Api = 1, Mcp = 2, Both = Api | Mcp }

public enum ApiCredentialStatus { Success, InvalidInput, InvalidPassword, NotFound }
public sealed record ApiCredentialIssueResult(ApiCredentialStatus Status, string? Secret);
public sealed record ApiCredentialSummary(Guid Id, string Name, bool CanWrite, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, TokenUse Uses, Guid OwnerId, string? OwnerName);
public enum CredentialFilter { All, Active, Expired, Revoked }
public sealed record ApiCredentialPage(IReadOnlyList<ApiCredentialSummary> Credentials, int TotalCount, int Page, int PageSize,
    DateTimeOffset AsOf, ApiCredentialSummary? Selected);
