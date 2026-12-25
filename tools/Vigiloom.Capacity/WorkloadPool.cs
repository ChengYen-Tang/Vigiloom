using Microsoft.Data.SqlClient;

namespace Vigiloom.Capacity;

// Give each simulated service instance its own pool, as it would have in a separate process.
internal sealed class WorkloadPool(string database, string name) : IDisposable
{
    public string ConnectionString { get; } = new SqlConnectionStringBuilder(database) { ApplicationName = $"Vigiloom.Capacity.{name}" }.ConnectionString;

    public void Dispose()
    {
        using SqlConnection connection = new(ConnectionString);
        SqlConnection.ClearPool(connection);
    }
}
