namespace Vigiloom.Contracts.Agent;

/// <summary>Credentials and host details used once when installing an Agent.</summary>
public sealed record AgentInstallationRequest(string UserName, string Password, string? TwoFactorCode, string Name, string Address,
    Guid InstallationId, byte[] EnrollmentSecret);

/// <summary>Platform identity and short-lived enrollment data for the installed host.</summary>
public sealed record AgentInstallationResponse(Guid DeviceId, string EnrollmentSecret);
