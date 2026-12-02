using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Operations.Application;

internal static class InstanceHistoryDeletion
{
    // Hold shared key-range locks through the write so cleanup cannot finish between
    // checking an instance and committing a report about it.
    internal static Task<Guid[]> FindDeletedAsync(DbContext db, Guid[] instanceIds, CancellationToken token) =>
        instanceIds.Length == 0 ? Task.FromResult(Array.Empty<Guid>()) : db.Database.SqlQuery<Guid>($"""
            SELECT d.InstanceId AS [Value] FROM OPENJSON({JsonSerializer.Serialize(instanceIds)})
            WITH (Id uniqueidentifier '$') ids JOIN operations.DeletedServiceInstances d WITH (HOLDLOCK)
            ON d.InstanceId = ids.Id
            """).ToArrayAsync(token);

    internal static async Task ApplyAsync(ServiceInstanceDeleted deleted, SqlConnection connection, SqlTransaction transaction, CancellationToken token)
    {
        if (deleted.ServiceId.Version != 7 || deleted.InstanceId.Version != 7 || deleted.HealthTargetIds is null ||
            deleted.HealthTargetIds.Any(id => id.Version != 7)) throw new ArgumentException("Invalid instance deletion.");
        await using SqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM operations.DeletedServiceInstances WITH (UPDLOCK,HOLDLOCK) WHERE InstanceId=@instance)
                INSERT operations.DeletedServiceInstances (InstanceId) VALUES (@instance);

            DECLARE @traces TABLE (RowId bigint PRIMARY KEY);
            INSERT @traces SELECT r.RowId FROM operations.TraceFailureInstances f
                JOIN operations.TimelineRecords r WITH (UPDLOCK,HOLDLOCK) ON r.RowId=f.TimelineRowId
                WHERE f.InstanceId=@instance AND r.ResourceId=@service;
            DELETE f FROM operations.TraceFailureInstances f JOIN @traces t ON t.RowId=f.TimelineRowId
                WHERE f.InstanceId=@instance;
            DELETE r FROM operations.TimelineRecords r JOIN @traces t ON t.RowId=r.RowId
                WHERE NOT EXISTS (SELECT 1 FROM operations.TraceFailureInstances f WHERE f.TimelineRowId=r.RowId);

            DECLARE @contexts TABLE (Id bigint PRIMARY KEY);
            INSERT @contexts SELECT DISTINCT ContextId FROM logs.LogRecords WHERE ServiceId=@service AND InstanceId=@instance;
            DELETE t FROM operations.TimelineRecords t JOIN logs.LogRecords l ON t.LocalLogRowId=l.RowId
                WHERE t.Source='service-log' AND t.ResourceId=@service AND l.ServiceId=@service AND l.InstanceId=@instance;
            DELETE FROM logs.LogRecords WHERE ServiceId=@service AND InstanceId=@instance;
            DELETE c FROM logs.LogContexts c JOIN @contexts x ON c.RowId=x.Id WHERE c.ServiceId=@service
                AND NOT EXISTS (SELECT 1 FROM logs.LogRecords l WHERE l.ServiceId=c.ServiceId AND l.ContextId=c.RowId);

            DECLARE @targets TABLE (Id uniqueidentifier PRIMARY KEY);
            INSERT @targets SELECT Id FROM OPENJSON(@ids) WITH (Id uniqueidentifier '$')
                UNION SELECT TargetId FROM operations.ServiceHealthAlerts WHERE ServiceId=@service AND InstanceId=@instance;
            DELETE FROM operations.ServiceHealthAlerts WHERE ServiceId=@service AND InstanceId=@instance;
            DELETE c FROM operations.HealthTransitionCursors c JOIN @targets t ON t.Id=c.TargetId;
            DECLARE @notices TABLE (Id uniqueidentifier PRIMARY KEY, RowId bigint, Entry nvarchar(max));
            INSERT @notices SELECT n.Id, n.RowId, CONCAT(n.Title,NCHAR(10),n.Detail)
                FROM operations.Notifications n WITH (XLOCK,HOLDLOCK) JOIN @targets t ON t.Id=n.EvidenceId
                WHERE n.ResourceId=@service AND n.Source='service-health';
            -- LINE stores the first notification and the packed text, not the full membership.
            -- Reconstruct the prefix in queue order. An exact match of owned entries proves
            -- the whole delivery is exclusive, even if several targets were grouped together.
            DELETE d FROM operations.LineDeliveries d JOIN @notices n ON n.Id=d.NotificationId
                WHERE DATALENGTH(n.Entry)>=10000 OR EXISTS (
                    SELECT 1 FROM (
                        SELECT q.*, SUM(DATALENGTH(q.Entry)+4) OVER (ORDER BY q.RowId ROWS UNBOUNDED PRECEDING)-4 AS Bytes
                        FROM (SELECT TOP (100) h.RowId, h.Id, CONCAT(h.Title,NCHAR(10),h.Detail) AS Entry
                              FROM operations.Notifications h WHERE h.RowId>=n.RowId ORDER BY h.RowId) q
                    ) p LEFT JOIN @notices owned ON owned.Id=p.Id
                    WHERE p.Bytes<=DATALENGTH(d.Text)
                    HAVING COUNT(*)=COUNT(owned.Id)
                       AND CONVERT(varbinary(max),STRING_AGG(p.Entry,NCHAR(10)+NCHAR(10)) WITHIN GROUP (ORDER BY p.RowId))
                           =CONVERT(varbinary(max),d.Text));
            DELETE n FROM operations.Notifications n JOIN @notices d ON d.Id=n.Id;
            DELETE e FROM operations.TimelineRecords e JOIN @targets t ON e.Evidence=CONCAT(N'檢查 ',LOWER(CONVERT(nvarchar(36),t.Id)))
                WHERE e.Source='service-health' AND e.ResourceId=@service;
            """;
        command.Parameters.Add("@instance", SqlDbType.UniqueIdentifier).Value = deleted.InstanceId;
        command.Parameters.Add("@service", SqlDbType.UniqueIdentifier).Value = deleted.ServiceId;
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(deleted.HealthTargetIds);
        await command.ExecuteNonQueryAsync(token);
    }
}
