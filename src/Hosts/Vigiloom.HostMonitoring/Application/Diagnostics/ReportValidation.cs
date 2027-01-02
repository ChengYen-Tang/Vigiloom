using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.HostMonitoring.Application.Diagnostics;

internal static class ReportValidation
{
    internal static bool Valid(WatchdogReport report, DateTimeOffset now)
    {
        if (report.UpdaterVersion is not { Length: > 0 } || !DiagnosticLimits.IsSymbol(report.UpdaterVersion, 80)
            || !Valid(report.Sample) || report.Sample.At > now.AddMinutes(5) || report.Sample.At < now.AddMinutes(-10)
            || report.Incidents is not { Length: <= DiagnosticLimits.MaxIncidents }) return false;
        HashSet<Guid> seen = [];
        foreach (PendingIncident pending in report.Incidents)
        {
            if (pending?.Incident is not DiagnosticIncident i || i.Id.Version != 7 || !seen.Add(i.Id) ||
                !Enum.IsDefined(i.Condition) || i.Occurrences < 1 || i.FirstAt > i.LastAt || i.LastAt > now.AddMinutes(5) ||
                i.Fingerprint is not { Length: 64 } || !i.Fingerprint.All(char.IsAsciiHexDigitUpper) ||
                pending.PackageBytes is < 0 or > DiagnosticLimits.PackageBytes || !i.Ready && pending.PackageBytes != 0)
                return false;
        }
        return true;
    }

    internal static bool Valid(ServiceSample? sample) => sample is { ProcessId: >= 0, Attempts: >= 0 and <= 3 } &&
        Enum.IsDefined(sample.Condition) && DiagnosticLimits.Valid(sample.Pulse);

    internal static bool Valid(DiagnosticSnapshot snapshot, Guid id, DateTimeOffset at)
    {
        if (snapshot.Id != id || snapshot.At != at ||
            snapshot.Services is not { Length: > 0 and <= DiagnosticLimits.MaxSamples } ||
            snapshot.Events is not { Length: <= DiagnosticLimits.MaxEvents }) return false;
        DateTimeOffset start = at.AddMinutes(-5);
        DateTimeOffset end = at.AddMinutes(1);
        return snapshot.Services.All(s => Valid(s) && s.At >= start && s.At <= end) &&
            snapshot.Events.All(e => DiagnosticLimits.Valid(e) && e.At >= start && e.At <= end);
    }
}
