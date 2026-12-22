using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Resources;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application;

internal static class DeviceHistoryDeletion
{
    internal static Task<bool> IsDeletedAsync(SecurityAnalysisDbContext db, Guid deviceId, CancellationToken token)
    {
        IDbContextTransaction transaction = db.Database.CurrentTransaction ??
            throw new InvalidOperationException("Device deletion checks require an active write transaction.");
        return IsDeletedAsync((SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), deviceId, token);
    }

    internal static async Task<bool> IsDeletedAsync(SqlConnection sql, SqlTransaction transaction, Guid deviceId, CancellationToken token)
    {
        await using SqlCommand command = new("SELECT 1 FROM security.DeletedDevices WITH (HOLDLOCK) WHERE DeviceId=@device", sql, transaction);
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
        return await command.ExecuteScalarAsync(token) is not null;
    }

    internal static async Task ExecuteAsync(DeviceDeleted change, SqlConnection sql, SqlTransaction transaction, CancellationToken token)
    {
        if (change.DeviceId.Version != 7 || change.AgentIds is null || change.AgentIds.Any(id => id.Version != 7))
            throw new ArgumentException("Invalid device deletion.");

        await using SqlCommand command = sql.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = change.DeviceId;
        command.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM security.DeletedDevices WITH (UPDLOCK,HOLDLOCK) WHERE DeviceId=@device)
                INSERT INTO security.DeletedDevices(DeviceId) VALUES (@device);

            DELETE chunk FROM security.InventoryChunks chunk
            JOIN security.InventorySnapshots snapshot ON snapshot.AgentId=chunk.AgentId AND snapshot.Source=chunk.Source AND snapshot.Generation=chunk.Generation
            WHERE snapshot.DeviceId=@device;
            DELETE FROM security.InventorySnapshots WHERE DeviceId=@device;
            DELETE FROM security.InventorySources WHERE DeviceId=@device;
            DELETE FROM security.InventoryChanges WHERE DeviceId=@device;
            DELETE FROM security.InventorySettings WHERE DeviceId=@device;

            DELETE chunk FROM security.IntegrityChunks chunk
            JOIN security.IntegrityScans scan ON scan.AgentId=chunk.AgentId AND scan.ScopeId=chunk.ScopeId AND scan.Generation=chunk.Generation
            WHERE scan.DeviceId=@device;
            DELETE FROM security.IntegrityScans WHERE DeviceId=@device;
            DELETE FROM security.IntegrityScopeStates WHERE DeviceId=@device;
            DELETE FROM security.IntegrityScopes WHERE DeviceId=@device;
            DELETE FROM security.IntegrityChanges WHERE DeviceId=@device;
            DELETE FROM security.IntegrityPolicyStates WHERE DeviceId=@device;

            DECLARE @deletedEvidence TABLE (Id bigint NULL);
            DELETE evaluation OUTPUT deleted.WindowsEvidenceId INTO @deletedEvidence FROM security.VulnerabilityEvaluations evaluation
            JOIN security.VulnerabilityFindings finding ON finding.Id=evaluation.FindingId AND finding.SourceId=evaluation.SourceId
            WHERE finding.DeviceId=@device;
            DELETE FROM security.WindowsFindingEvidence WHERE RowId IN (SELECT Id FROM @deletedEvidence)
                AND NOT EXISTS (SELECT 1 FROM security.VulnerabilityEvaluations e WHERE e.WindowsEvidenceId = WindowsFindingEvidence.RowId);
            DELETE evidence FROM security.VulnerabilityInventoryEvidence evidence
            JOIN security.VulnerabilityRuns run ON run.RunId=evidence.RunId WHERE run.DeviceId=@device;
            DELETE package FROM security.VulnerabilityUnknownPackages package
            JOIN security.VulnerabilityRuns run ON run.RunId=package.RunId WHERE run.DeviceId=@device;
            DELETE FROM security.VulnerabilityFindings WHERE DeviceId=@device;
            DELETE FROM security.VulnerabilityRuns WHERE DeviceId=@device;
            DELETE FROM security.VulnerabilityCoverage WHERE DeviceId=@device;

            DELETE FROM security.BaselineObservations WHERE DeviceId=@device;
            DELETE FROM security.IocDetections WHERE DeviceId=@device;
            DELETE FROM security.SigmaCorrelationEvents WHERE DeviceId=@device;
            DELETE FROM security.SigmaDetectionResults WHERE DeviceId=@device;
            DELETE FROM security.SigmaEventGaps WHERE DeviceId=@device;
            DELETE FROM security.YaraScans WHERE DeviceId=@device;
            """;
        await command.ExecuteNonQueryAsync(token);
    }
}
