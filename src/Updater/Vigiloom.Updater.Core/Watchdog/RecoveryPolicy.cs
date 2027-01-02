using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Updater.Core.Updates;

namespace Vigiloom.Updater.Core.Watchdog;

internal sealed record RecoveryBudget(DateTimeOffset[] Attempts, bool Paused = false)
{
    public static RecoveryBudget Empty { get; } = new([]);
}

/// <summary>Only positive evidence of a crash or stalled local work can trigger recovery.</summary>
internal sealed class RecoveryPolicy(RecoveryBudget budget)
{
    private DateTimeOffset? healthySince;
    private DateTimeOffset? faultSince;
    private AgentCondition previous;
    private int previousPid;
    private DateTimeOffset? previousStart;

    public RecoveryBudget Budget { get; private set; } = budget;
    public bool RestartDue { get; private set; }

    public AgentCondition Observe(DateTimeOffset now, ServiceObservation service, AgentPulse? pulse, bool maintenance)
    {
        RestartDue = false;
        if (service.ProcessId != previousPid || previousStart != pulse?.StartedAt || maintenance)
        {
            healthySince = faultSince = null;
            previousPid = service.ProcessId;
            previousStart = pulse?.StartedAt;
        }
        AgentCondition condition = maintenance ? AgentCondition.Maintenance : Classify(now, service, pulse);
        if (previous != condition) faultSince = null;
        previous = condition;
        if (condition == AgentCondition.Running)
        {
            healthySince ??= now;
            if (Budget.Attempts.Length > 0 && now - healthySince >= TimeSpan.FromMinutes(30)) Budget = RecoveryBudget.Empty;
        }
        else healthySince = null;

        if (Budget.Paused || service.OperatingSystemRecovers ||
            condition is not (AgentCondition.Failed or AgentCondition.HeartbeatStalled))
            return condition;

        if (Budget.Attempts.Length >= 3 && now - Budget.Attempts[0] < TimeSpan.FromMinutes(10))
        {
            Budget = Budget with { Paused = true };
            return condition;
        }
        faultSince ??= now;
        int delay = Budget.Attempts.Length switch { 0 => 0, 1 => 30, _ => 120 };
        RestartDue = now - faultSince >= TimeSpan.FromSeconds(delay);
        return condition;
    }

    public void ReserveAttempt(DateTimeOffset now)
    {
        if (!RestartDue) throw new InvalidOperationException("No Agent recovery is due.");
        Budget = new([.. Budget.Attempts.TakeLast(2), now]);
        RestartDue = false;
        faultSince = null;
    }

    private static AgentCondition Classify(DateTimeOffset now, ServiceObservation service, AgentPulse? pulse)
    {
        if (service.State != ServiceState.Running)
            return service.State switch
            {
                ServiceState.Stopped => AgentCondition.Stopped,
                ServiceState.Failed => AgentCondition.Failed,
                ServiceState.Transitioning => AgentCondition.Transitioning,
                _ => AgentCondition.Unknown
            };
        if (pulse is null || pulse.ProcessId != service.ProcessId || pulse.StartedAt > pulse.RecordedAt ||
            pulse.RecordedAt > now || pulse.StartedAt == default || pulse.HeartbeatSeconds <= 0 ||
            pulse.HeartbeatAttempt > pulse.RecordedAt || pulse.HeartbeatAttempt < pulse.StartedAt)
            return AgentCondition.Unknown;
        if (pulse.Stopping) return AgentCondition.Transitioning;
        // A stale file can be caused by a full disk while the Agent is still working normally.
        if (now - pulse.RecordedAt > TimeSpan.FromSeconds(90)) return AgentCondition.Unknown;
        // A completed attempt, even if rejected or timed out, proves the worker is progressing.
        if (now - (pulse.HeartbeatAttempt ?? pulse.StartedAt) > TimeSpan.FromSeconds(Math.Max(180, pulse.HeartbeatSeconds * 3d)))
            return AgentCondition.HeartbeatStalled;
        return pulse.HeartbeatResult switch
        {
            "Accepted" => AgentCondition.Running,
            null or "NotConfigured" or "NotRegistered" or "ConfigurationChanged" => AgentCondition.Unknown,
            _ => AgentCondition.GatewayUnavailable
        };
    }
}
