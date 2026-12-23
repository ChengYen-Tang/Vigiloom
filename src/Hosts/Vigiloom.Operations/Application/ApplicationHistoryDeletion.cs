using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Operations.Application;

internal static class ApplicationHistoryDeletion
{
    internal static Task<Guid[]> FindDeletedAsync(DbContext db, Guid[] ids, CancellationToken token) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT d.ServiceId AS [Value] FROM OPENJSON({JsonSerializer.Serialize(ids)})
            WITH (Id uniqueidentifier '$') ids JOIN operations.DeletedApplications d WITH (HOLDLOCK)
            ON d.ServiceId = ids.Id
            """).ToArrayAsync(token);

    internal static async Task ApplyAsync(ApplicationHistoryDeleted deleted, SqlConnection connection, SqlTransaction transaction, CancellationToken token)
    {
        if (deleted.ServiceId.Version != 7) throw new ArgumentException("Invalid service.", nameof(deleted));
        await using SqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM operations.DeletedApplications WITH (UPDLOCK,HOLDLOCK) WHERE ServiceId=@service)
                INSERT operations.DeletedApplications (ServiceId) VALUES (@service);

            DELETE FROM operations.TimelineRecords WHERE ResourceId=@service AND ResourceKind='service';
            DELETE FROM logs.LogRecords WHERE ServiceId=@service;
            DELETE FROM logs.LogContexts WHERE ServiceId=@service;
            DECLARE @targets TABLE (Id uniqueidentifier PRIMARY KEY);
            INSERT @targets SELECT Id FROM OPENJSON(@ids) WITH (Id uniqueidentifier '$')
                UNION SELECT TargetId FROM operations.ServiceHealthAlerts WHERE ServiceId=@service;
            DELETE FROM operations.ServiceHealthAlerts WHERE ServiceId=@service;
            DELETE c FROM operations.HealthTransitionCursors c JOIN @targets t ON t.Id=c.TargetId;
            DECLARE @notices TABLE (Id uniqueidentifier PRIMARY KEY, RowId bigint UNIQUE);
            INSERT @notices SELECT Id, RowId FROM operations.Notifications WITH (XLOCK,HOLDLOCK) WHERE ResourceId=@service;
            """ + "\n" + Line.NotificationHistoryDeletion.RepackDeliveries + """

            DELETE n FROM operations.Notifications n JOIN @notices d ON d.Id=n.Id;
            """;
        command.Parameters.Add("@service", SqlDbType.UniqueIdentifier).Value = deleted.ServiceId;
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(deleted.HealthTargetIds);
        await command.ExecuteNonQueryAsync(token);
    }
}
