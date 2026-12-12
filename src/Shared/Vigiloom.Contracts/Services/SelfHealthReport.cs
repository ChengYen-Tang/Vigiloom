namespace Vigiloom.Contracts.Services;

/// <summary>Health of one internal Vigiloom service instance.</summary>
public sealed record SelfHealthReport(string ServiceName, string Environment, string InstanceId,
    Guid ReportId, DateTimeOffset ObservedAt, HealthCheckObservationKind State);
