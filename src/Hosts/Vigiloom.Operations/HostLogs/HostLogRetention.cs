using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.HostLogs;

public sealed class HostLogRetention(IDbContextFactory<CentralLogsDbContext> contexts, IHttpClientFactory clients)
{
    public async Task<long> CountAsync(DateTimeOffset cutoff, CancellationToken token)
    {
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        await ReconcileCompletedAsync(db, cutoff, token);
        return await Eligible(db, cutoff).LongCountAsync(token);
    }

    public async Task<int> DeleteAsync(DateTimeOffset cutoff, int batchSize, CancellationToken token)
    {
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        await ReconcileCompletedAsync(db, cutoff, token);
        IQueryable<long> rows = Eligible(db, cutoff).OrderBy(log => log.ReceivedAt).ThenBy(log => log.RowId).Select(log => log.RowId).Take(batchSize);
        int deleted = await db.HostLogs.Where(log => rows.Contains(log.RowId)).ExecuteDeleteAsync(token);
        if (deleted < batchSize)
            await db.EventLayouts.Where(layout => !db.HostLogs.Any(log => log.LayoutId == layout.RowId)).ExecuteDeleteAsync(token);
        return deleted;
    }

    private async Task ReconcileCompletedAsync(CentralLogsDbContext db, DateTimeOffset cutoff, CancellationToken token)
    {
        int offset = 0;
        while (true)
        {
            Guid[] deliveries = await (from reference in db.HostLogSecurityReferences
                join log in db.HostLogs on new { reference.AgentId, reference.MessageId } equals new { log.AgentId, log.MessageId }
                where log.ReceivedAt < cutoff
                select reference.DeliveryId).Distinct().OrderBy(id => id).Skip(offset).Take(500).ToArrayAsync(token);
            if (deliveries.Length == 0) return;
            using HttpResponseMessage response = await clients.CreateClient("security-log-retention").PostAsJsonAsync("internal/v1/host-log-work/completed", deliveries, token);
            response.EnsureSuccessStatusCode();
            Guid[] completed = await response.Content.ReadFromJsonAsync<Guid[]>(cancellationToken: token)
                ?? throw new InvalidOperationException("Security returned an empty host log work result.");
            Guid[] valid = completed.Intersect(deliveries).ToArray();
            if (valid.Length > 0)
                await db.HostLogSecurityReferences.Where(reference => valid.Contains(reference.DeliveryId)).ExecuteDeleteAsync(token);
            offset += deliveries.Length - valid.Length;
            if (deliveries.Length < 500) return;
        }
    }

    private static IQueryable<Vigiloom.Operations.Domain.Logs.HostLog> Eligible(CentralLogsDbContext db, DateTimeOffset cutoff) =>
        db.HostLogs.Where(log => log.ReceivedAt < cutoff && !db.HostLogSecurityReferences.Any(reference =>
            reference.AgentId == log.AgentId && reference.MessageId == log.MessageId));
}
