namespace Vigiloom.Contracts.Identity;

public enum TwoFactorStatus { Success, InvalidCredentials, AlreadyEnabled, NotEnabled }
public sealed record TwoFactorResult(TwoFactorStatus Status, string? Key, IReadOnlyList<string> RecoveryCodes, string? SecurityStamp = null);
