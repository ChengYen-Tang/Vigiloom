using System.Text.Json;
using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.Agent.Hosting.Diagnostics;

internal sealed class DiagnosticWorker(AgentDiagnostics diagnostics, AgentSettingsRuntime settings,
    IConfiguration configuration, TimeProvider clock, ILogger<DiagnosticWorker> logger) : BackgroundService
{
    private bool unavailable;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? root = configuration["Vigiloom:Agent:StateDirectory"];
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) return;
        string directory = Path.Combine(root, "diagnostics");
        RollingJournal journal = new(directory);
        string pulsePath = Path.Combine(directory, "pulse.json");

        void Publish(string name, bool stopping = false)
        {
            AgentPulse pulse = diagnostics.Snapshot(settings.Current.HeartbeatSeconds, stopping);
            TryWrite(() =>
            {
                Directory.CreateDirectory(directory);
                File.WriteAllBytes(pulsePath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(pulse));
                File.Move(pulsePath + ".tmp", pulsePath, true);
                journal.Append(new(pulse.RecordedAt, name, Pulse: pulse));
            });
        }

        void Drain()
        {
            for (int remaining = 128; remaining > 0 && diagnostics.Events.TryRead(out DiagnosticEntry? entry); --remaining)
                TryWrite(() => journal.Append(entry));
        }

        Publish("Started");
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(15), clock);
        try
        {
            Task<bool> tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
            Task<bool> ready = diagnostics.Events.WaitToReadAsync(stoppingToken).AsTask();
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.WhenAny(tick, ready);
                if (tick.IsCompleted && await tick)
                {
                    Publish("Pulse");
                    tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                }
                if (ready.IsCompleted && await ready)
                {
                    Drain();
                    ready = diagnostics.Events.WaitToReadAsync(stoppingToken).AsTask();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            Drain();
            Publish("Stopping", true);
        }
    }

    private void TryWrite(Action write)
    {
        try
        {
            write();
            unavailable = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            if (!unavailable) logger.LogWarning("Local Agent diagnostics unavailable: {Type}.", error.GetType().Name);
            unavailable = true;
        }
    }
}
