using System.Text.Json;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Updater.Core.Updates;

namespace Vigiloom.Updater.Core.Watchdog;

public sealed record Observation(DateTimeOffset At, AgentCondition Condition, ServiceObservation Service,
    AgentPulse? Pulse, int Attempts, bool Paused, bool RestartRequested);

/// <summary>Runs under the Updater's installation lock. Only service control shares the update gate.</summary>
public sealed class AgentWatchdog(string stateDirectory, IAgentServiceProbe runtime, IUpdateJournal journal,
    SemaphoreSlim updateGate, TimeProvider clock)
{
    private readonly string budgetPath = Path.Combine(stateDirectory, "watchdog.json");
    private readonly string agentDirectory = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(stateDirectory))!,
        OperatingSystem.IsWindows() ? "Agent" : "agent");
    private RecoveryPolicy? policy;
    private RecoveryBudget? saved;

    public async Task<Observation> CheckAsync(CancellationToken token)
    {
        if (policy is null)
        {
            saved = await LoadBudgetAsync(token);
            policy = new(saved);
        }
        ServiceObservation service = await runtime.ObserveAsync(token);
        AgentPulse? pulse = await ReadPulseAsync(token);
        DateTimeOffset now = clock.GetUtcNow();
        bool busy = updateGate.CurrentCount == 0;
        AgentCondition condition = policy.Observe(now, service, pulse, busy);
        bool requested = false;
        if (policy.RestartDue && await updateGate.WaitAsync(0, token))
        {
            try
            {
                UpdateState? update = await journal.ReadAsync(token);
                if (update is { Phase: not (UpdatePhase.Succeeded or UpdatePhase.RolledBack or UpdatePhase.Failed) } ||
                    update?.PendingUpdaterDirectory is not null)
                    condition = policy.Observe(now, service, pulse, true);
                else if (await runtime.ObserveAsync(token) == service &&
                    (service.State != ServiceState.Running || await ReadPulseAsync(token) == pulse))
                {
                    // Charge the attempt before touching SCM/systemd, even if Start fails or the Updater dies.
                    policy.ReserveAttempt(now);
                    await SaveBudgetAsync(policy.Budget, token);
                    requested = true;
                    if (service.State == ServiceState.Running) await runtime.StopAsync(token);
                    await runtime.StartAsync(token);
                }
            }
            finally { updateGate.Release(); }
        }
        await SaveBudgetAsync(policy.Budget, token);
        return new(now, condition, service, pulse, policy.Budget.Attempts.Length, policy.Budget.Paused, requested);
    }

    private async Task<RecoveryBudget> LoadBudgetAsync(CancellationToken token)
    {
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(budgetPath, token);
            RecoveryBudget? budget = JsonSerializer.Deserialize<RecoveryBudget>(bytes);
            return budget is { Attempts.Length: <= 3 } ? budget : throw new InvalidDataException("Invalid recovery budget.");
        }
        catch (FileNotFoundException) { return RecoveryBudget.Empty; }
    }

    private async Task SaveBudgetAsync(RecoveryBudget budget, CancellationToken token)
    {
        if (saved == budget) return;
        await File.WriteAllBytesAsync(budgetPath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(budget), token);
        File.Move(budgetPath + ".tmp", budgetPath, true);
        saved = budget;
    }

    private async Task<AgentPulse?> ReadPulseAsync(CancellationToken token)
    {
        string directory = Path.Combine(agentDirectory, "diagnostics");
        string file = Path.Combine(directory, "pulse.json");
        try
        {
            if (((File.GetAttributes(agentDirectory) | File.GetAttributes(directory) | File.GetAttributes(file))
                & FileAttributes.ReparsePoint) != 0) return null;
            await using FileStream input = new(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                4096, FileOptions.Asynchronous);
            if (input.Length is <= 0 or > 4096) return null;
            byte[] bytes = new byte[input.Length];
            await input.ReadExactlyAsync(bytes, token);
            return JsonSerializer.Deserialize<AgentPulse>(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
