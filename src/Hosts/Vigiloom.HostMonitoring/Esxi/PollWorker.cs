using System.Net;
using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.HostMonitoring.Esxi;

internal sealed class PollWorker(IHttpClientFactory clients, EsxiStore store, Collector collector,
    ChangeSignals changes, ILogger<PollWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(15));
        do
        {
            try { await PollAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning("ESXi target refresh failed ({Type})", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task PollAsync(CancellationToken token)
    {
        using HttpClient resources = clients.CreateClient("resources");
        resources.Timeout = TimeSpan.FromSeconds(10);
        Guid? after = null;
        ParallelOptions options = new() { MaxDegreeOfParallelism = 8, CancellationToken = token };
        while (true)
        {
            string path = "internal/v1/esxi/targets" + (after.HasValue ? $"?after={after:D}" : "");
            EsxiTarget[] targets = await resources.GetFromJsonAsync<EsxiTarget[]>(path, token) ?? [];
            if (targets.Length == 0) return;
            Guid next = targets[^1].DeviceId;
            if (after == next) throw new InvalidDataException("Target cursor did not advance.");
            after = next;
            HashSet<Guid> due = await store.DueAsync(targets, token);
            await Parallel.ForEachAsync(targets.Where(target => due.Contains(target.DeviceId)), options, async (target, ct) =>
            {
                try
                {
                    Guid? lease = await store.ClaimAsync(target.DeviceId, ct);
                    if (!lease.HasValue || !await CurrentAsync(resources, target, ct)) return;
                    using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(TimeSpan.FromSeconds(40));
                    PollResult poll = await collector.CollectAsync(target, limit.Token);
                    if (!await CurrentAsync(resources, target, ct)) return;
                    if (await store.SaveAsync(target.DeviceId, lease.Value, poll.Status, poll.Snapshot, poll.Diagnostics, ct))
                        changes.Mark(ChangeArea.Host | ChangeArea.HostLogs);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    logger.LogWarning("ESXi poll for {DeviceId} failed ({Type})", target.DeviceId, error.GetType().Name);
                }
            });
            if (targets.Length < EsxiTarget.PageSize) return;
        }
    }

    private static async Task<bool> CurrentAsync(HttpClient resources, EsxiTarget target, CancellationToken token)
    {
        using HttpResponseMessage response = await resources.PostAsJsonAsync($"internal/v1/esxi/targets/{target.DeviceId:D}/verify",
            target.Version, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return response.StatusCode == HttpStatusCode.NoContent;
    }
}
