using Microsoft.Data.SqlClient;
using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Security.Persistence;

public static class SecurityDataMigration
{
    private static readonly string[] Tables =
    [
        "IntelligenceSources", "IntelligenceRevisions", "UbuntuDocuments", "MsrcArtifacts",
        "InventorySources", "InventorySnapshots", "InventoryChunks", "InventoryChanges",
        "InventorySettings", "InventorySettingAudits", "IntegrityScopes", "IntegrityScopeAudits",
        "IntegrityPolicyStates", "IntegrityScopeStates", "IntegrityScans", "IntegrityChunks", "IntegrityChanges", "BaselineObservations",
        "IntelligenceActivations", "IntelligenceCaches", "IntelligenceActivationEvents", "KevRecords", "DebianAdvisories",
        "UbuntuScopes", "UbuntuRevisionDocuments", "AdvisoryImports", "AdvisoryImportPages", "AdvisoryImportEntries",
        "AdvisoryRevisionEntries", "SigmaRules", "SigmaManifests", "SignatureFiles", "IocEntries", "MsrcDocuments",
        "MsrcCveIndexes", "MsrcProductIndexes", "EpssScores", "OfflineImports", "IocDetections",
        "SigmaRuleTests", "SigmaRuleActivations", "SigmaDetectionResults", "SigmaCorrelationEvents", "SigmaCorrelationCoverage", "SigmaEventGaps",
        "VulnerabilityFindings", "VulnerabilityEvaluations", "VulnerabilityCoverage", "VulnerabilityRuns", "VulnerabilityInventoryEvidence", "VulnerabilityUnknownPackages"
    ];

    public static async Task CopyAsync(string source, string target, bool dedicatedSecuritySource, CancellationToken token = default)
    {
        List<SqlTableDataMigration.TableMapping> mappings = Tables.Select(name => new SqlTableDataMigration.TableMapping("security", name, "security", name,
            OptionalSourceColumns: name switch
            {
                "IntegrityScopes" => ["YaraRuleId", "YaraActor"],
                "MsrcArtifacts" => ["OriginalLength"],
                "VulnerabilityEvaluations" => ["WindowsEvidenceId", "WindowsEvidence"],
                _ => null
            })).ToList();
        SqlTableDataMigration.ValidateConnections(source, target);
        bool legacy;
        await using (SqlConnection connection = new(source))
        {
            await connection.OpenAsync(token);
            await using SqlCommand check = new("SELECT OBJECT_ID(N'[security].[YaraRules]', N'U')", connection);
            if (await check.ExecuteScalarAsync(token) is int) mappings.Insert(0, new("security", "YaraRules", "security", "YaraRules"));
            check.CommandText = "SELECT COL_LENGTH('security.VulnerabilityEvaluations', 'WindowsEvidenceId')";
            legacy = await check.ExecuteScalarAsync(token) is DBNull;
            if (!legacy) mappings.Insert(0, new("security", "WindowsFindingEvidence", "security", "WindowsFindingEvidence"));
        }
        mappings.Add(new(dedicatedSecuritySource ? "security" : "agent", "YaraScans", "security", "YaraScans", OptionalSourceColumns: ["StartedAt", "RuleName", "Directory", "ChangedKeysJson"]));
        if (dedicatedSecuritySource) mappings.Add(new("scheduling", "Outbox", "scheduling", "Outbox"));
        await SqlTableDataMigration.CopyAsync(source, target, mappings, token, async (sourceDb, targetDb, transaction, ct) =>
        {
            if (legacy)
            {
                await using SqlCommand normalize = new(Migrations._20261222141612_ShareWindowsEvidence.Normalize, targetDb, transaction) { CommandTimeout = 600 };
                await normalize.ExecuteNonQueryAsync(ct);
                normalize.CommandText = "ALTER TABLE security.VulnerabilityEvaluations DROP COLUMN WindowsEvidence";
                await normalize.ExecuteNonQueryAsync(ct);
            }
            await CopyReceiptsAsync(sourceDb, targetDb, transaction, dedicatedSecuritySource, ct);
        }, beforeCopy: legacy ? async (targetDb, transaction, ct) =>
        {
            await using SqlCommand staging = new("ALTER TABLE security.VulnerabilityEvaluations ADD WindowsEvidence nvarchar(max) NULL", targetDb, transaction);
            await staging.ExecuteNonQueryAsync(ct);
        } : null);
    }

    private static async Task CopyReceiptsAsync(SqlConnection source, SqlConnection target, SqlTransaction transaction, bool dedicated, CancellationToken token)
    {
        await using SqlCommand check = new("SELECT CASE WHEN OBJECT_ID(N'[scheduling].[WorkReceipts]', N'U') IS NULL THEN 0 ELSE 1 END", source);
        if (Convert.ToInt32(await check.ExecuteScalarAsync(token)) == 0) return;
        if (!dedicated)
        {
            await using SqlCommand unmatched = new("SELECT COUNT_BIG(*) FROM scheduling.WorkReceipts r WHERE NOT EXISTS (SELECT 1 FROM scheduling.Outbox o WHERE o.MessageId = r.MessageId)", source);
            if (Convert.ToInt64(await unmatched.ExecuteScalarAsync(token)) > 0)
                Console.Error.WriteLine("Some source work receipts have no outbox record; their service cannot be identified automatically. Verify the source before removing its data.");
        }
        string sql = dedicated ? "SELECT MessageId, PayloadHash, Result, CompletedAt FROM scheduling.WorkReceipts" : """
            SELECT r.MessageId, r.PayloadHash, r.Result, r.CompletedAt
            FROM scheduling.WorkReceipts AS r INNER JOIN scheduling.Outbox AS o ON o.MessageId = r.MessageId
            CROSS APPLY OPENJSON(CASE WHEN ISJSON(o.Payload) = 1 THEN o.Payload ELSE N'{}' END)
                WITH (kind nvarchar(128) '$.Work.Kind') AS w
            WHERE o.MessageType = N'temporal.service-work' AND w.kind IN
                (N'HostSecurityBatchReady', N'YaraScanStarted', N'agent.host-log.received.v1', N'agent.host-log.ioc.v1', N'agent.host-log.analysis.v2')
            """;
        await using SqlCommand command = new(sql, source);
        await using SqlDataReader rows = await command.ExecuteReaderAsync(token);
        using SqlBulkCopy copy = new(target, SqlBulkCopyOptions.Default, transaction) { DestinationTableName = "[scheduling].[WorkReceipts]" };
        foreach (string? name in new[] { "MessageId", "PayloadHash", "Result", "CompletedAt" }) copy.ColumnMappings.Add(name, name);
        await copy.WriteToServerAsync(rows, token);
    }
}
