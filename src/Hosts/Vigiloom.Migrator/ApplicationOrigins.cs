using Microsoft.Data.SqlClient;

namespace Vigiloom.Migrator;

// Only the upgrade tool needs both connections. No cross-database permissions are required.
internal static class ApplicationOrigins
{
    // A stopped application cannot tell us whether its old source was revoked.
    // Keep the original mapping until Resources has durably recorded that distinction.
    internal static async Task RequireResourcesFirstAsync(string connection)
    {
        await using SqlConnection observations = new(connection);
        await observations.OpenAsync();
        await using SqlCommand check = new("SELECT OBJECT_ID('service.Sources')", observations);
        if (await check.ExecuteScalarAsync() is DBNull) return;
        string resourcesConnection = Environment.GetEnvironmentVariable("VIGILOOM_RESOURCES_SQL_CONNECTION")
            ?? throw new InvalidOperationException("Set VIGILOOM_RESOURCES_SQL_CONNECTION before upgrading application identities.");
        await using SqlConnection resources = new(resourcesConnection);
        await resources.OpenAsync();
        await using SqlCommand ready = new("SELECT COL_LENGTH('resources.ApplicationServices', 'IsSelf')", resources);
        if (await ready.ExecuteScalarAsync() is DBNull)
            throw new InvalidOperationException("Run initialize-resources before initialize-observability to preserve existing application identities.");
    }

    internal static async Task PrepareAsync(SqlConnection resources)
    {
        await using SqlCommand check = new("SELECT COL_LENGTH('resources.ApplicationServices', 'SourceId')", resources);
        if (await check.ExecuteScalarAsync() is DBNull) return;
        await using SqlCommand create = new("""
            CREATE TABLE #ApplicationOrigins (Id uniqueidentifier PRIMARY KEY, IsSelf bit NOT NULL, RevokedAt datetimeoffset NULL)
            """, resources);
        await create.ExecuteNonQueryAsync();
        await using SqlCommand any = new("""
            SELECT TOP (1) 1 FROM resources.ApplicationServices UNION ALL SELECT TOP (1) 1 FROM resources.ApplicationCandidates
            """, resources);
        if (await any.ExecuteScalarAsync() is null) return;
        string connection = Environment.GetEnvironmentVariable("VIGILOOM_OBSERVABILITY_SQL_CONNECTION")
            ?? throw new InvalidOperationException("Set VIGILOOM_OBSERVABILITY_SQL_CONNECTION to upgrade application identities.");
        await using SqlConnection observations = new(connection);
        await observations.OpenAsync();
        await using SqlCommand query = new("SELECT Id, IsSelf, RevokedAt FROM service.Sources", observations);
        await using SqlDataReader reader = await query.ExecuteReaderAsync();
        using SqlBulkCopy copy = new(resources) { DestinationTableName = "#ApplicationOrigins" };
        await copy.WriteToServerAsync(reader);
    }
}
