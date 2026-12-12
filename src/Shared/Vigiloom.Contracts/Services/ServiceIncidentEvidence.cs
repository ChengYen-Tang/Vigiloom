namespace Vigiloom.Contracts.Services;

public sealed record ServiceIncidentEvidence(DateTimeOffset Minute, Guid? InstanceId, string Kind,
    string Description, string? TraceId);
