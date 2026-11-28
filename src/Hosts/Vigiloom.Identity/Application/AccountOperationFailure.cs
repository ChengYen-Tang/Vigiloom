using Microsoft.AspNetCore.Identity;
using Vigiloom.Contracts.Identity;

namespace Vigiloom.Identity.Application;

internal static class AccountOperationFailure
{
    public static AccountOperationResult From(IdentityResult result) => new(AccountOperationStatus.ValidationFailed,
        result.Errors.Select(error => error.Description).ToArray(), result.Errors.Select(error => error.Code).ToArray());
}
