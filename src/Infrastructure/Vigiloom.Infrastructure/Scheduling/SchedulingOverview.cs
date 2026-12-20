using Hangfire.Common;
using Vigiloom.Infrastructure.Scheduling.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Persistence;

namespace Vigiloom.Infrastructure.Scheduling;

public sealed class SchedulingOverview(SchedulingReadStorage storage, IDbContextFactory<SchedulingDbContext> contexts)
{
    public async Task<WorkOverview> GetAsync(CancellationToken cancellationToken = default)
    {
        Hangfire.Storage.IMonitoringApi monitor = storage.Storage.GetMonitoringApi();
        cancellationToken.ThrowIfCancellationRequested();
        Hangfire.Storage.Monitoring.StatisticsDto stats = monitor.GetStatistics();
        List<WorkEntry> recent = new();
        cancellationToken.ThrowIfCancellationRequested();
        foreach (KeyValuePair<string, Hangfire.Storage.Monitoring.SucceededJobDto> entry in monitor.SucceededJobs(0, 10))
            recent.Add(new WorkEntry(JobName(entry.Value.Job), "已完成", AsUtc(entry.Value.SucceededAt), null, entry.Key));
        cancellationToken.ThrowIfCancellationRequested();
        foreach (KeyValuePair<string, Hangfire.Storage.Monitoring.FailedJobDto> entry in monitor.FailedJobs(0, 10))
            recent.Add(new WorkEntry(JobName(entry.Value.Job), "失敗", AsUtc(entry.Value.FailedAt), JobFailure(entry.Value.ExceptionType), entry.Key));

        await using SchedulingDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        int pendingMessages = await db.Outbox.AsNoTracking().CountAsync(record => record.State == 0 || record.State == 1, cancellationToken);
        int failedMessages = await db.Outbox.AsNoTracking().CountAsync(record => record.State == 3, cancellationToken);
        List<OutboxFailure> failures = await db.Outbox.AsNoTracking().Where(record => record.LastFailureCode != null && record.State != 2)
            .OrderByDescending(record => record.LastAttemptAt).Take(10)
            .Select(record => new OutboxFailure(record.MessageId, record.State, record.LastAttemptAt, record.LastFailureCode, record.Attempts))
            .ToListAsync(cancellationToken);
        recent.AddRange(failures.Select(record => new WorkEntry("背景資料處理", record.State == 3 ? "已停止重試" : "等待重試",
            record.LastAttemptAt, $"{Failure(record.LastFailureCode)}（嘗試 {record.Attempts} 次）", record.MessageId.ToString("D"))));
        return new WorkOverview(stats.Servers, stats.Enqueued, stats.Processing, stats.Failed, stats.Succeeded, pendingMessages, failedMessages,
            recent.OrderByDescending(entry => entry.OccurredAt).Take(20).ToArray());
    }

    private sealed record OutboxFailure(Guid MessageId, int State, DateTimeOffset? LastAttemptAt, string? LastFailureCode, int Attempts);

    private static string JobName(Job? job) => job?.Type switch
    {
        Type t when t == typeof(Outbox.OutboxDispatcher) => "背景資料處理",
        Type t when t == typeof(INetworkPingRetentionJob) => "清理 Ping 歷史",
        Type t when t == typeof(INetworkPingRollupJob) => "彙整 Ping 趨勢",
        Type t when t == typeof(INetworkAutomaticSpeedJob) => "檢查測速排程",
        Type t when t == typeof(INetworkSpeedRetentionJob) => "清理測速歷史",
        Type t when t == typeof(IHostInboxRetentionJob) => "清理 Agent 收件紀錄",
        Type t when t == typeof(IHostMetricMaintenance) && job.Method.Name == nameof(IHostMetricMaintenance.RollupAsync) => "彙整主機效能",
        Type t when t == typeof(IHostMetricMaintenance) && job.Method.Name == nameof(IHostMetricMaintenance.RetainAsync) => "清理主機效能歷史",
        Type t when t == typeof(IObservabilityRetentionJob) => "清理應用遙測",
        Type t when t == typeof(IObservabilityMetricRollupJob) => "彙整應用指標",
        Type t when t == typeof(IOperationsRetentionJob) => "清理平台作業紀錄",
        Type t when t == typeof(IAdvisoryRefreshJob) => "更新安全公告",
        Type t when t == typeof(IBaselineRefreshJob) => "更新安全基準",
        Type t when t == typeof(IDebianRefreshJob) => "更新 Debian 漏洞資料",
        Type t when t == typeof(IEpssRefreshJob) => "更新 EPSS 評分",
        Type t when t == typeof(IIntegrityExpiryJob) => "檢查完整性資料時效",
        Type t when t == typeof(IIntelligenceRefreshJob) => "更新漏洞情報",
        Type t when t == typeof(IInventoryExpiryJob) => "檢查盤點資料時效",
        Type t when t == typeof(ILinuxReassessmentJob) => "重新評估 Linux 漏洞",
        Type t when t == typeof(IMsrcRefreshJob) => "更新 Microsoft 安全公告",
        Type t when t == typeof(ISigmaRefreshJob) => "更新 Sigma 規則",
        Type t when t == typeof(ISignatureRefreshJob) => "更新偵測特徵",
        Type t when t == typeof(IUbuntuRefreshJob) => "更新 Ubuntu 漏洞資料",
        Type t when t == typeof(IWindowsReassessmentJob) => "重新評估 Windows 漏洞",
        _ => "背景工作"
    };

    private static DateTimeOffset? AsUtc(DateTime? value) => value is null ? null : new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));
    private static string JobFailure(string? type) => type switch
    {
        "Microsoft.Data.SqlClient.SqlException" or "System.Data.SqlClient.SqlException" => "資料庫連線或操作失敗。",
        "System.TimeoutException" => "工作執行逾時。",
        "System.OperationCanceledException" or "System.Threading.Tasks.TaskCanceledException" => "工作已取消。",
        _ => "工作執行失敗；請查看進階管理。"
    };
    private static string Failure(string? code) => code switch
    {
        "unknown_type" => "無法辨識工作類型",
        "attempts_exhausted" => "已達重試上限",
        "handler_timeout" => "背景資料處理逾時",
        _ => "背景資料處理失敗"
    };
}
