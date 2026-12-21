using Microsoft.Data.SqlClient;

namespace Vigiloom.Infrastructure.Persistence;

/// <summary>Reads a pre-split database for both Resources and Observability without modifying the original tables.</summary>
public static class LegacyApplicationTables
{
    public static async Task<bool> HasSourceIdAsync(SqlConnection source, CancellationToken token)
    {
        await using SqlCommand command = new("SELECT COL_LENGTH('service.Services', 'SourceId')", source);
        return await command.ExecuteScalarAsync(token) is not DBNull;
    }

    internal static (string Columns, string Table) Select(IEnumerable<string> columns, SqlCommandBuilder quote, string table)
    {
        string projection = string.Join(", ", columns.Select(column => column switch
        {
            "IsSelf" => "origin.IsSelf",
            "RevokedAt" => "COALESCE(app.RevokedAt, origin.RevokedAt) AS RevokedAt",
            "MetricSeriesScope" => "app.SourceId AS MetricSeriesScope",
            "ReportKeyId" => "CASE WHEN origin.IsSelf = 0 AND origin.RevokedAt IS NULL AND origin.Verifier <> 0x THEN origin.Id END AS ReportKeyId",
            "ReportVerifier" => "CASE WHEN origin.IsSelf = 0 AND origin.RevokedAt IS NULL AND origin.Verifier <> 0x THEN origin.Verifier END AS ReportVerifier",
            _ => "app." + quote.QuoteIdentifier(column)
        }));
        return (projection, table + " app LEFT JOIN service.Sources origin ON origin.Id = app.SourceId");
    }
}
