using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Retention;

/// <summary>Removes expired failed Hangfire jobs without touching jobs awaiting retry.</summary>
public sealed class FailedJobRetention(
    SchedulingReadStorage storage,
    IDbContextFactory<OperationsDbContext> contexts,
    AuditRetentionSettings settings)
{
    private const int BatchSize = 100;

    public async Task<int> RunAsync(CancellationToken token)
    {
        await settings.GetAsync(token); // Ensure the retention setting exists.
        IMonitoringApi monitor = storage.Storage.GetMonitoringApi();
        int offset = 0;
        int total = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Hangfire.Storage.Monitoring.JobList<Hangfire.Storage.Monitoring.FailedJobDto> batch = monitor.FailedJobs(offset, BatchSize);
            if (batch.Count == 0) return total;
            int removed = 0;
            await using (OperationsDbContext db = await contexts.CreateDbContextAsync(token))
            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                AuditRetentionSetting? policy = await db.Set<AuditRetentionSetting>().FromSqlRaw(
                    "SELECT * FROM [operations].[AuditRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1").SingleAsync(token);
                DateTime cutoff = DateTime.UtcNow.AddDays(-policy.Days);
                foreach (KeyValuePair<string, Hangfire.Storage.Monitoring.FailedJobDto> job in batch)
                {
                    token.ThrowIfCancellationRequested();
                    if (job.Value.FailedAt is { } failedAt && failedAt < cutoff && DeleteIfExpired(job.Key, cutoff, token)) removed++;
                }
                await transaction.CommitAsync(token);
            }
            total += removed;
            offset += batch.Count - removed;
            if (batch.Count < BatchSize) return total;
        }
    }

    private bool DeleteIfExpired(string jobId, DateTime cutoff, CancellationToken token)
    {
        using IStorageConnection connection = storage.Storage.GetConnection();
        using JobStorageTransaction transaction = (JobStorageTransaction)connection.CreateWriteTransaction();
        transaction.AcquireDistributedJobLock(jobId, TimeSpan.FromSeconds(5));
        StateData? state = connection.GetStateData(jobId);
        if (state?.Name != FailedState.StateName || !state.Data.TryGetValue("FailedAt", out string? failedAt) ||
            JobHelper.DeserializeDateTime(failedAt) >= cutoff) return false;
        StateChangeContext change = new(storage.Storage, connection, transaction, jobId,
            new DeletedState(), [FailedState.StateName], token);
        IState result = new BackgroundJobStateChanger().ChangeState(change);
        transaction.Commit();
        return result?.Name == DeletedState.StateName;
    }
}
