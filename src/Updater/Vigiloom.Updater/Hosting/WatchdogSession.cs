using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Updater.Core.Watchdog;

namespace Vigiloom.Updater.Hosting;

/// <summary>One in-flight report per installation. The recovery loop never waits for network I/O.</summary>
internal sealed class WatchdogSession(string directory, Guid deviceId, MachineCredentialStore credentials,
    DiagnosticDelivery delivery, ILogger logger) : IAsyncDisposable
{
    private Guid owner;
    private IncidentSpool? spool;
    private Task<DeliveryReceipt?>? sending;
    private DeliveryReceipt? receipt;
    private CommandResult? result;
    private DateTimeOffset next;
    private bool captureFailed;
    private bool offline;
    private bool paused;

    public async Task ProcessResponseAsync(AgentWatchdog watchdog, CancellationToken token)
    {
        if (sending is not { IsCompleted: true } completed) return;
        sending = null;
        receipt = await completed;
        if (receipt is null) return;
        result = null;
        if (receipt.Command is not { Restart: true } restart) return;
        MachineCredentialStore.Credentials? saved = await credentials.ReadCandidatesAsync(token);
        if (!UpdateHandoff.TryGetAgentId(saved?.Current, out Guid id) || id != owner) return;
        result = await watchdog.RestartAsync(restart.Id, token);
        next = default;
    }

    public async Task RecordAsync(Observation observation, CancellationToken token)
    {
        try
        {
            MachineCredentialStore.Credentials? saved = await credentials.ReadCandidatesAsync(token);
            if (saved is null || !UpdateHandoff.TryGetAgentId(saved.Current, out Guid id)) return;
            if (id != owner)
            {
                if (sending is not null) return;
                spool = new(directory, deviceId, id);
                receipt = null;
                result = null;
                owner = id;
                next = default;
            }
            Guid? collect = receipt?.Command is { Restart: false } command ? command.Id : null;
            await spool!.ObserveAsync(receipt?.ForCapture(observation) ?? observation, token, collect, receipt?.Acknowledged);
            if (collect is Guid request)
            {
                result = new(request, spool.Pending.Any(i => i.Id == request));
                next = default;
            }
            receipt = null;
            captureFailed = false;
            if (observation.Paused != paused)
            {
                next = default;
                paused = observation.Paused;
            }
            if (sending is null && observation.At >= next)
            {
                next = observation.At.AddMinutes(1);
                sending = SendAsync(spool, IncidentSpool.Sample(observation), result, saved, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            if (!captureFailed) logger.LogWarning("Agent evidence unavailable: {Type}.", error.GetType().Name);
            captureFailed = true;
        }
    }

    private async Task<DeliveryReceipt?> SendAsync(IncidentSpool queue, ServiceSample sample, CommandResult? outcome,
        MachineCredentialStore.Credentials saved, CancellationToken token)
    {
        try
        {
            DeliveryReceipt? response = await delivery.SendAsync(queue, sample, outcome, saved.Current, saved.Pending, token);
            offline = response is null;
            return response;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            if (!offline) logger.LogWarning("Updater diagnostics delivery unavailable: {Type}.", error.GetType().Name);
            offline = true;
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (sending is not null) await sending;
    }
}
