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
    private readonly DiagnosticFiles files = new(stateDirectory);
    private RecoveryPolicy? policy;
    private RecoveryBudget? saved;

    // Persist an unsuccessful result before touching the service. An interrupted restart must not repeat on replay.
    public async Task<CommandResult> RestartAsync(Guid id, CancellationToken token)
    {
        if (id.Version != 7) throw new ArgumentException("Invalid command.", nameof(id));
        string path = Path.Combine(stateDirectory, "watchdog-command.json");
        if (File.Exists(path) && JsonSerializer.Deserialize<CommandResult>(await File.ReadAllBytesAsync(path, token))
            is { } prior && prior.Id == id) return prior;
        CommandResult failed = new(id, false);
        await SaveResultAsync(failed);
        if (!await updateGate.WaitAsync(0, token)) return failed;
        try
        {
            UpdateState? update = await journal.ReadAsync(token);
            if (Busy(update)) return failed;
            ServiceObservation current = await runtime.ObserveAsync(token);
            if (current.State is ServiceState.Transitioning or ServiceState.Unknown) return failed;
            if (current.State == ServiceState.Running) await runtime.StopAsync(token);
            await runtime.StartAsync(token);
            CommandResult success = new(id, true);
            await SaveResultAsync(success);
            return success;
        }
        finally { updateGate.Release(); }

        async Task SaveResultAsync(CommandResult result)
        {
            await File.WriteAllBytesAsync(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(result), token);
            File.Move(path + ".tmp", path, true);
        }
    }

    private static bool Busy(UpdateState? update) =>
        update is { Phase: not (UpdatePhase.Succeeded or UpdatePhase.RolledBack or UpdatePhase.Failed) } ||
        update?.PendingUpdaterDirectory is not null;

    public async Task<Observation> CheckAsync(CancellationToken token, Func<Observation, Task>? beforeRecovery = null)
    {
        if (policy is null)
        {
            saved = await LoadBudgetAsync(token);
            policy = new(saved);
        }
        ServiceObservation service = await runtime.ObserveAsync(token);
        AgentPulse? pulse = await files.PulseAsync(token);
        DateTimeOffset now = clock.GetUtcNow();
        bool busy = updateGate.CurrentCount == 0;
        AgentCondition condition = policy.Observe(now, service, pulse, busy);
        bool requested = false;
        if (policy.RestartDue && await updateGate.WaitAsync(0, token))
        {
            try
            {
                UpdateState? update = await journal.ReadAsync(token);
                if (Busy(update))
                    condition = policy.Observe(now, service, pulse, true);
                else if (await runtime.ObserveAsync(token) == service &&
                    (service.State != ServiceState.Running || await files.PulseAsync(token) == pulse))
                {
                    // Charge the attempt before touching SCM/systemd, even if Start fails or the Updater dies.
                    policy.ReserveAttempt(now);
                    await SaveBudgetAsync(policy.Budget, token);
                    requested = true;
                    if (beforeRecovery is not null)
                        await beforeRecovery(new(now, condition, service, pulse, policy.Budget.Attempts.Length, false, true));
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
}
