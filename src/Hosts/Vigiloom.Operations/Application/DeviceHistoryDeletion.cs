using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Operations.LogAdmission;

namespace Vigiloom.Operations.Application;

internal static class DeviceHistoryDeletion
{
    internal static Task<bool> IsDeletedAsync(DbContext db, Guid id, CancellationToken token) =>
        db.Database.SqlQuery<Guid>($"SELECT DeviceId AS [Value] FROM operations.DeletedDevices WITH (HOLDLOCK) WHERE DeviceId={id}").AnyAsync(token);

    internal static Task<Guid[]> FindDeletedAsync(DbContext db, Guid[] ids, CancellationToken token) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT d.DeviceId AS [Value] FROM OPENJSON({JsonSerializer.Serialize(ids)}) WITH (Id uniqueidentifier '$') ids
            JOIN operations.DeletedDevices d WITH (HOLDLOCK) ON d.DeviceId=ids.Id
            """).ToArrayAsync(token);

    internal static async Task ApplyAsync(DeviceDeleted change, SqlConnection sql, SqlTransaction transaction, CancellationToken token)
    {
        if (change.DeviceId.Version != 7 || change.AgentIds is null || change.AgentIds.Any(id => id.Version != 7))
            throw new ArgumentException("Invalid device deletion.");
        await using SqlCommand command = sql.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM operations.DeletedDevices WITH (UPDLOCK,HOLDLOCK) WHERE DeviceId=@device)
                INSERT operations.DeletedDevices(DeviceId) VALUES (@device);
            DECLARE @agents TABLE (Id uniqueidentifier PRIMARY KEY);
            INSERT @agents SELECT DISTINCT Id FROM OPENJSON(@agentsJson) WITH (Id uniqueidentifier '$');
            DELETE FROM logs.HostLogSecurityReferences WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM logs.HostLogs WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM logquota.Buckets WHERE Kind=@agentKind AND SourceId IN (SELECT Id FROM @agents);
            DELETE FROM operations.PingAlerts WHERE DeviceId=@device;
            DELETE FROM operations.PingTransitionCursors WHERE DeviceId=@device;
            DELETE FROM operations.TimelineRecords WHERE ResourceKind='device' AND ResourceId=@device;

            DECLARE @notices TABLE (Id uniqueidentifier PRIMARY KEY, RowId bigint UNIQUE);
            INSERT @notices SELECT Id, RowId FROM operations.Notifications WITH (XLOCK,HOLDLOCK) WHERE ResourceId=@device;
            """ + "\n" + Line.NotificationHistoryDeletion.RepackDeliveries + """

            DELETE FROM operations.Notifications WHERE Id IN (SELECT Id FROM @notices);
            """;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = change.DeviceId;
        command.Parameters.Add("@agentsJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(change.AgentIds);
        command.Parameters.Add("@agentKind", SqlDbType.TinyInt).Value = (byte)LogSourceKind.Agent;
        await command.ExecuteNonQueryAsync(token);
    }
}
