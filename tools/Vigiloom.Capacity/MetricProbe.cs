using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Vigiloom.Capacity;

internal static class MetricProbe
{
    public static async Task RunAsync(string database, Hosts hosts, string variant, CancellationToken token)
    {
        await hosts.InitializeAsync(token);
        await using SqlConnection connection = new(database);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = variant switch
        {
            "default" => "SELECT 1",
            "sequential" => "ALTER INDEX [PK_HostMetrics] ON [agent].[HostMetrics] SET (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)",
            "row" => "ALTER INDEX [PK_HostMetrics] ON [agent].[HostMetrics] REBUILD WITH (DATA_COMPRESSION = ROW)",
            _ => throw new ArgumentException("Expected default, sequential or row.")
        };
        await command.ExecuteNonQueryAsync(token);
        for (int round = 0; round < 4; round++)
        {
            Storage start = await Storage.ReadAsync(database, token);
            await hosts.RunAsync(round, token);
            Storage delta = (await Storage.ReadAsync(database, token)).Since(start);
            Console.WriteLine(JsonSerializer.Serialize(new { variant, round, storage = delta }));
            await hosts.VerifyAsync(round, token);
        }

        command.CommandText = """
            SELECT i.name, p.data_compression_desc, i.optimize_for_sequential_key,
                s.leaf_insert_count, s.leaf_allocation_count, s.page_latch_wait_count, s.page_latch_wait_in_ms,
                d.used_page_count * 8
            FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID('agent.HostMetrics'), NULL, NULL) s
            JOIN sys.indexes i ON i.object_id = s.object_id AND i.index_id = s.index_id
            JOIN sys.partitions p ON p.object_id = s.object_id AND p.index_id = s.index_id AND p.partition_number = s.partition_number
            JOIN sys.dm_db_partition_stats d ON d.partition_id = p.partition_id
            ORDER BY s.index_id, s.partition_number
            """;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                index = reader.GetString(0), compression = reader.GetString(1), sequential = reader.GetBoolean(2),
                inserts = reader.GetInt64(3), allocations = reader.GetInt64(4), waits = reader.GetInt64(5),
                latchMs = reader.GetInt64(6), usedKiB = reader.GetInt64(7)
            }));
    }
}
