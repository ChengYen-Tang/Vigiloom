namespace Vigiloom.Contracts.Services;

/// <summary>Health of one internal Vigiloom service instance.</summary>
public sealed record SelfHealthReport(string ServiceName, string Environment, string InstanceId,
    Guid ReportId, DateTimeOffset ObservedAt, HealthCheckObservationKind State)
{
    public DependencyCheck[]? Dependencies { get; init; }
}

public enum ServiceDependency { Database, SchedulingDatabase, RabbitMQ, Garnet, Temporal, Web }

public sealed record DependencyCheck(ServiceDependency Dependency, bool Available, int DurationMs, bool TimedOut);
