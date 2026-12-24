using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Resources.AgentPackages;

// A short-lived continuation of administrator authentication. Never store the password or OTP.
internal sealed record InstallationTicket(Guid Actor, string Name, string Address, Guid InstallationId, byte[] Secret)
{
    internal static string Issue(ITimeLimitedDataProtector protector, Guid actor, AgentInstallationRequest request) =>
        protector.Protect(JsonSerializer.Serialize(new InstallationTicket(actor, request.Name, request.Address,
            request.InstallationId, request.EnrollmentSecret)), TimeSpan.FromMinutes(15));

    internal static InstallationTicket? Read(ITimeLimitedDataProtector protector, string? value)
    {
        if (value is not { Length: > 0 and <= 8192 }) return null;
        try { return JsonSerializer.Deserialize<InstallationTicket>(protector.Unprotect(value)); }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException) { return null; }
    }
}
