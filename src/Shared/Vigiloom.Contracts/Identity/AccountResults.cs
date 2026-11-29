namespace Vigiloom.Contracts.Identity;

public sealed record ResetCodeResult(AccountOperationResult Result, string? Code, Guid? AccountId = null);
public sealed record AccountSummary(Guid Id, string UserName, IReadOnlyList<string> Roles);
public sealed record AccountPage(IReadOnlyList<AccountSummary> Accounts, int TotalCount, int Page, int PageSize);
public enum AccountOperationStatus { Success, NotFound, InvalidRole, LastAdministrator, SelfDeletion, SelfTwoFactorReset, InvalidCredentials, ValidationFailed }
public sealed record AccountOperationResult(AccountOperationStatus Status, IReadOnlyList<string> Errors, IReadOnlyList<string>? ErrorCodes = null)
{
    public static AccountOperationResult Success { get; } = new(AccountOperationStatus.Success, []);
    public static AccountOperationResult NotFound { get; } = new(AccountOperationStatus.NotFound, []);
    public static AccountOperationResult InvalidRole { get; } = new(AccountOperationStatus.InvalidRole, []);
    public static AccountOperationResult LastAdministrator { get; } = new(AccountOperationStatus.LastAdministrator, []);
    public static AccountOperationResult SelfDeletion { get; } = new(AccountOperationStatus.SelfDeletion, []);
    public static AccountOperationResult SelfTwoFactorReset { get; } = new(AccountOperationStatus.SelfTwoFactorReset, []);
    public static AccountOperationResult InvalidCredentials { get; } = new(AccountOperationStatus.InvalidCredentials, []);
}

public enum InitialAdministratorStatus { Created, InvalidSetupToken, AlreadyInitialized, ValidationFailed }
public sealed record InitialAdministratorResult(InitialAdministratorStatus Status, IReadOnlyList<string> Errors,
    IReadOnlyList<string>? ErrorCodes = null);
