namespace Vigiloom.Updater.Core.Updates;

public enum ServiceState { Unknown, Running, Stopped, Failed, Transitioning }

/// <summary>A clean stop is never evidence of a crash. The OS owns recovery if configured.</summary>
public readonly record struct ServiceObservation(ServiceState State, int ProcessId = 0, int? ExitCode = null,
    bool OperatingSystemRecovers = false);

public interface IAgentServiceProbe : IAgentUpdateRuntime
{
    Task<ServiceObservation> ObserveAsync(CancellationToken token);
}

internal static class RecoveryActions
{
    // SCM stores each SC_ACTION as a type followed by its delay in milliseconds.
    public static bool Configured(ReadOnlySpan<uint> actions)
    {
        for (int index = 0; index < actions.Length; index += 2)
            if (actions[index] != 0) return true;
        return false;
    }
}
