namespace Vigiloom.Contracts.Intelligence;

public static class IntelligenceInputValidation
{
    public static bool Valid(IntelligencePolicyUpdate? value) => value is not null &&
        IntelligencePolicyLimits.Valid(value.UpdateIntervalSeconds, value.StaleAfterSeconds, value.MaximumBytes, value.MaximumRecords);
    public static bool Valid(AdvisoryCredentialUpdate? input) => input is { Version.Length: <= 32 } &&
        (input.Clear ? input.Credential is null : input.Credential is { Length: > 0 and <= 4096 } &&
            input.Credential.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '='));
}
