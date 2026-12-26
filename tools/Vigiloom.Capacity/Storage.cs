using Microsoft.Data.SqlClient;

namespace Vigiloom.Capacity;

internal readonly record struct Storage(long UsedKiB, long ReadBytes, long WrittenBytes, long WriteWaitMs, long RowLockWaitMs,
    long? PingDueRowLockMs, long? HostMetricPageLatchMs, long? PingDueScans, long? PingDueRowLocks, long LogWrittenBytes)
{
    public static async Task<Storage> ReadAsync(string database, CancellationToken token)
    {
        await using SqlConnection connection = new(database);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT SUM(used_page_count) * 8 FROM sys.dm_db_partition_stats),
                SUM(num_of_bytes_read), SUM(num_of_bytes_written), SUM(io_stall_write_ms),
                SUM(CASE WHEN f.type = 1 THEN s.num_of_bytes_written ELSE 0 END)
            FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL) s
            JOIN sys.database_files f ON f.file_id = s.file_id;
            SELECT
                COALESCE(SUM(s.row_lock_wait_in_ms), 0),
                SUM(CASE WHEN i.object_id = OBJECT_ID('network.PingTargets') AND i.name = 'IX_PingTargets_Enabled_DueAt'
                    THEN s.row_lock_wait_in_ms END),
                SUM(CASE WHEN i.object_id = OBJECT_ID('agent.HostMetrics') AND i.name = 'PK_HostMetrics'
                    THEN s.page_latch_wait_in_ms END),
                SUM(CASE WHEN i.object_id = OBJECT_ID('network.PingTargets') AND i.name = 'IX_PingTargets_Enabled_DueAt'
                    THEN s.range_scan_count END),
                SUM(CASE WHEN i.object_id = OBJECT_ID('network.PingTargets') AND i.name = 'IX_PingTargets_Enabled_DueAt'
                    THEN s.row_lock_count END)
            FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) s
            JOIN sys.indexes i ON i.object_id = s.object_id AND i.index_id = s.index_id
            """;
        await using SqlDataReader data = await command.ExecuteReaderAsync(token);
        await data.ReadAsync(token);
        long used = data.GetInt64(0);
        long read = data.GetInt64(1);
        long written = data.GetInt64(2);
        long stalls = data.GetInt64(3);
        long logWritten = data.GetInt64(4);
        await data.NextResultAsync(token);
        await data.ReadAsync(token);
        return new(used, read, written, stalls, data.GetInt64(0),
            data.IsDBNull(1) ? null : data.GetInt64(1), data.IsDBNull(2) ? null : data.GetInt64(2),
            data.IsDBNull(3) ? null : data.GetInt64(3), data.IsDBNull(4) ? null : data.GetInt64(4), logWritten);
    }

    public Storage Since(Storage start) => new(UsedKiB - start.UsedKiB, ReadBytes - start.ReadBytes, WrittenBytes - start.WrittenBytes,
        WriteWaitMs - start.WriteWaitMs, RowLockWaitMs - start.RowLockWaitMs,
        PingDueRowLockMs - start.PingDueRowLockMs, HostMetricPageLatchMs - start.HostMetricPageLatchMs,
        PingDueScans - start.PingDueScans, PingDueRowLocks - start.PingDueRowLocks, LogWrittenBytes - start.LogWrittenBytes);
}
