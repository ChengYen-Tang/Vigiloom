namespace Vigiloom.Contracts.Agent.Diagnostics;

public sealed record WatchdogReport(Guid DeviceId, string UpdaterVersion, ServiceSample Sample,
    PendingIncident[] Incidents, CommandResult? Result = null);
public sealed record PendingIncident(DiagnosticIncident Incident, int PackageBytes);
public sealed record WatchdogResponse(Guid[] Acknowledged, Guid? Upload, WatchdogCommand? Command,
    bool Unresponsive = false);
public sealed record WatchdogCommand(Guid Id, bool Restart);
public sealed record CommandResult(Guid Id, bool Succeeded);
