namespace Vigiloom.Contracts.Agent.Diagnostics;

// A fixed schema prevents forwarding arbitrary files, free-form exception text or request payloads.
public sealed record JournalEvent(DateTimeOffset At, string Event, string? Error = null,
    int? Code = null, string[]? Frames = null, AgentPulse? Pulse = null);

public sealed record ServiceSample(DateTimeOffset At, AgentCondition Condition, int ProcessId, int? ExitCode,
    bool OperatingSystemRecovers, int Attempts, bool Paused, bool RestartRequested, AgentPulse? Pulse);

public sealed record DiagnosticSnapshot(Guid Id, DateTimeOffset At, ServiceSample[] Services, JournalEvent[] Events);

public sealed record DiagnosticIncident(Guid Id, DateTimeOffset FirstAt, DateTimeOffset LastAt,
    AgentCondition Condition, string Fingerprint, int Occurrences, bool Manual, bool Ready);

public static class DiagnosticLimits
{
    public const int PackageBytes = 5_000_000;
    public const int ExpandedBytes = 10_000_000;
    public const int MaxEvents = 256;
    public const int MaxSamples = 48;
    public const int MaxIncidents = 16;
    public const int RetentionDays = 14;

    public static bool IsSymbol(string? value, int length) => value is null ||
        value.Length <= length && !value.Contains("vla_", StringComparison.OrdinalIgnoreCase) &&
        !value.Contains("vlg_", StringComparison.OrdinalIgnoreCase) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or '-' or '<' or '>' or '`');

    public static bool Valid(AgentPulse? pulse) => pulse is null || IsSymbol(pulse.Version, 80) &&
        IsSymbol(pulse.DeliveryResult, 64) && IsSymbol(pulse.HeartbeatResult, 64);

    public static bool Valid(JournalEvent? entry) => entry is { Event.Length: > 0 } &&
        IsSymbol(entry.Event, 80) && IsSymbol(entry.Error, 128) &&
        (entry.Frames is null || entry.Frames.Length <= 12 && entry.Frames.All(frame => IsSymbol(frame, 160))) &&
        Valid(entry.Pulse);
}
