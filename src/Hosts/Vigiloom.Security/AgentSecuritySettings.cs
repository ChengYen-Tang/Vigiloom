using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Agent;
using Vigiloom.Security.Application.Integrity;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security;

internal sealed class AgentSecuritySettings(IDbContextFactory<SecurityAnalysisDbContext> contexts, IBaselineSource sources,
    ILogger<AgentSecuritySettings> logger)
{
    public async Task<IReadOnlyList<InventorySourceStatus>> InventoryStatusAsync(RegisteredAgentIdentity identity, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        long opened = Stopwatch.GetTimestamp();
        IReadOnlyList<InventorySourceStatus> status = await InventoryStatusReader.ReadAsync(db,
            new(identity.AgentId, identity.DeviceId, identity.DeviceGeneration), token, logger);
        long read = Stopwatch.GetTimestamp();
        await transaction.CommitAsync(token);
        if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 500)
            logger.LogWarning("Slow inventory status. Open {OpenMs} ms, lock and read {ReadMs} ms, commit {CommitMs} ms.",
                Stopwatch.GetElapsedTime(started, opened).TotalMilliseconds, Stopwatch.GetElapsedTime(opened, read).TotalMilliseconds,
                Stopwatch.GetElapsedTime(read).TotalMilliseconds);
        return status;
    }

    public async Task<IntegrityScopeStatus> IntegrityStatusAsync(RegisteredAgentIdentity identity, Guid scopeId, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        IntegrityScopeStatus status = await new IntegrityStatusReader().ReadAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new(identity.AgentId, identity.DeviceId, identity.DeviceGeneration), scopeId, token);
        await transaction.CommitAsync(token);
        return status;
    }

    public async Task<BaselineSettingsSnapshot> BaselineAsync(Guid deviceId, CancellationToken token)
    {
        InventorySettingsSnapshot inventory = await InventoryAsync(deviceId, token);
        List<BaselineSelection> checks = new();
        foreach (string? key in await sources.GetKeysAsync(token))
        {
            BaselineSourceSnapshot selected = await sources.GetActiveAsync(key, token);
            if (selected is { Availability: BaselineSourceAvailability.Ready, SourceId: not null,
                    RevisionId: not null, ActivationVersion: not null, Check: not null })
                checks.Add(new(selected.SourceId.Value, selected.RevisionId.Value, selected.ActivationVersion, selected.Check));
        }
        return BaselineSettingsSnapshot.Create(inventory.Settings.ScanIntervalSeconds, checks);
    }

    public async Task<InventorySettingsSnapshot> InventoryAsync(Guid deviceId, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        InventorySettingsSnapshot snapshot = await new InventorySettingsReader().ReadAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), deviceId, token);
        await transaction.CommitAsync(token);
        return snapshot;
    }

    public async Task<IntegritySettingsSnapshot> IntegrityAsync(Guid deviceId, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        IntegritySettingsSnapshot snapshot = await new IntegritySettingsReader().ReadAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), deviceId, token);
        await transaction.CommitAsync(token);
        return snapshot;
    }
}
