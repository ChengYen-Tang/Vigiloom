using Microsoft.Data.SqlClient;

namespace Vigiloom.Capacity;

internal readonly record struct Storage(long UsedKiB, long ReadBytes, long WrittenBytes, long WriteWaitMs, long RowLockWaitMs)
{
    public static async Task<Storage> ReadAsync(string database, CancellationToken token)
    {
        await using SqlConnection connection = new(database);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT SUM(used_page_count) * 8 FROM sys.dm_db_partition_stats),
                SUM(num_of_bytes_read), SUM(num_of_bytes_written), SUM(io_stall_write_ms),
                (SELECT COALESCE(SUM(row_lock_wait_in_ms), 0) FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL))
            FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL)
            """;
        await using SqlDataReader data = await command.ExecuteReaderAsync(token);
        await data.ReadAsync(token);
        return new(data.GetInt64(0), data.GetInt64(1), data.GetInt64(2), data.GetInt64(3), data.GetInt64(4));
    }

    public Storage Since(Storage start) => new(UsedKiB - start.UsedKiB, ReadBytes - start.ReadBytes, WrittenBytes - start.WrittenBytes,
        WriteWaitMs - start.WriteWaitMs, RowLockWaitMs - start.RowLockWaitMs);
}
