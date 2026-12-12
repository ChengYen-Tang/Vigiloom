using Microsoft.Data.SqlClient;

namespace Vigiloom.Operations.Persistence;

internal static class PingCursorMigration
{
    internal static async Task CopyAsync(SqlConnection source, SqlConnection target, SqlTransaction transaction, CancellationToken token)
    {
        await using (SqlCommand check = new("SELECT TOP (1) 1 FROM operations.PingTransitionCursors", target, transaction))
            if (await check.ExecuteScalarAsync(token) is not null)
                throw new InvalidOperationException("Target Ping cursors must be empty before copying.");
        await using SqlCommand command = new("SELECT DeviceId, Target, Generation FROM network.PingTargets", source);
        await using SqlDataReader rows = await command.ExecuteReaderAsync(token);
        using SqlBulkCopy copy = new(target, SqlBulkCopyOptions.CheckConstraints, transaction)
        {
            DestinationTableName = "operations.PingTransitionCursors",
            EnableStreaming = true
        };
        copy.ColumnMappings.Add("DeviceId", "DeviceId");
        copy.ColumnMappings.Add("Target", "Target");
        copy.ColumnMappings.Add("Generation", "Generation");
        await copy.WriteToServerAsync(rows, token);
    }
}
