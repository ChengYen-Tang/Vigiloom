using System.Data;
using Microsoft.Data.SqlClient;

namespace Vigiloom.Infrastructure.Persistence;

/// <summary>Copies known EF-managed tables into an empty migrated database in one transaction.</summary>
public static class SqlTableDataMigration
{
    public static void ValidateTarget(string connectionString)
    {
        SqlConnectionStringBuilder target = new(connectionString);
        if (string.IsNullOrWhiteSpace(target.InitialCatalog) || IsSystemDatabase(target.InitialCatalog))
            throw new InvalidOperationException("The target must be a non-system database.");
    }

    public static void ValidateConnections(string sourceConnection, string targetConnection)
    {
        SqlConnectionStringBuilder source = new(sourceConnection);
        SqlConnectionStringBuilder target = new(targetConnection);
        ValidateTarget(targetConnection);
        if (string.IsNullOrWhiteSpace(source.InitialCatalog) || IsSystemDatabase(source.InitialCatalog) ||
            (string.Equals(source.DataSource, target.DataSource, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(source.InitialCatalog, target.InitialCatalog, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Source and target must be distinct non-system databases.");
    }

    public sealed record TableMapping(string SourceSchema, string SourceTable, string TargetSchema, string TargetTable,
        string? FilterColumn = null, string? FilterValue = null, IReadOnlyList<string>? OptionalSourceColumns = null);

    public static Task CopyAsync(string sourceConnection, string targetConnection, string schema, IReadOnlyList<string> tables, CancellationToken token = default) =>
        CopyAsync(sourceConnection, targetConnection, tables.Select(table => new TableMapping(schema, table, schema, table)).ToArray(), token);

    public static async Task CopyAsync(string sourceConnection, string targetConnection, IReadOnlyList<TableMapping> tables, CancellationToken token = default,
        Func<SqlConnection, SqlConnection, SqlTransaction, CancellationToken, Task>? afterCopy = null,
        Func<SqlConnection, SqlTransaction, CancellationToken, Task>? beforeCopy = null)
    {
        ValidateConnections(sourceConnection, targetConnection);
        await using SqlConnection source = new(sourceConnection);
        await using SqlConnection target = new(targetConnection);
        await source.OpenAsync(token);
        await target.OpenAsync(token);
        await using SqlTransaction transaction = (SqlTransaction)await target.BeginTransactionAsync(token);
        if (beforeCopy is not null) await beforeCopy(target, transaction, token);
        using SqlCommandBuilder quote = new();
        foreach (TableMapping? table in tables)
        {
            string tableName = quote.QuoteIdentifier(table.TargetSchema) + "." + quote.QuoteIdentifier(table.TargetTable);
            await using SqlCommand empty = new($"SELECT TOP (1) 1 FROM {tableName}", target, transaction);
            if (await empty.ExecuteScalarAsync(token) is not null)
                throw new InvalidOperationException($"Target table {table.TargetSchema}.{table.TargetTable} must be empty before copying.");
        }
        foreach (TableMapping? table in tables)
        {
            await using SqlCommand metadata = new("""
                SELECT c.name FROM sys.columns c
                INNER JOIN sys.tables t ON t.object_id = c.object_id
                INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE s.name = @schema AND t.name = @table AND c.is_computed = 0 AND c.system_type_id <> 189
                ORDER BY c.column_id
                """, target, transaction);
            metadata.Parameters.AddWithValue("@schema", table.TargetSchema);
            metadata.Parameters.AddWithValue("@table", table.TargetTable);
            List<string> columns = new();
            await using (SqlDataReader reader = await metadata.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) columns.Add(reader.GetString(0));
            if (columns.Count == 0) throw new InvalidOperationException($"Target table {table.TargetSchema}.{table.TargetTable} is missing.");
            if (table.OptionalSourceColumns is { Count: > 0 } optional)
            {
                await using SqlCommand sourceMetadata = new("""
                    SELECT c.name FROM sys.columns c
                    INNER JOIN sys.tables t ON t.object_id = c.object_id
                    INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
                    WHERE s.name = @schema AND t.name = @table
                    """, source);
                sourceMetadata.Parameters.AddWithValue("@schema", table.SourceSchema);
                sourceMetadata.Parameters.AddWithValue("@table", table.SourceTable);
                HashSet<string>? available = new(StringComparer.OrdinalIgnoreCase);
                await using (SqlDataReader reader = await sourceMetadata.ExecuteReaderAsync(token))
                    while (await reader.ReadAsync(token)) available.Add(reader.GetString(0));
                columns.RemoveAll(column => optional.Contains(column, StringComparer.OrdinalIgnoreCase) && !available.Contains(column));
            }
            string sourceTable = quote.QuoteIdentifier(table.SourceSchema) + "." + quote.QuoteIdentifier(table.SourceTable);
            string targetTable = quote.QuoteIdentifier(table.TargetSchema) + "." + quote.QuoteIdentifier(table.TargetTable);
            string projection = string.Join(", ", columns.Select(quote.QuoteIdentifier));
            if (table.SourceSchema == "service" && table.SourceTable is "Candidates" or "Services" &&
                await LegacyApplicationTables.HasSourceIdAsync(source, token))
                (projection, sourceTable) = LegacyApplicationTables.Select(columns, quote, sourceTable);
            string filter = table.FilterColumn is null ? "" : $" WHERE {quote.QuoteIdentifier(table.FilterColumn)} = @filter";
            await using SqlCommand command = new($"SELECT {projection} FROM {sourceTable}{filter}", source);
            if (table.FilterColumn is not null) command.Parameters.AddWithValue("@filter", table.FilterValue ?? throw new InvalidOperationException("A filter value is required."));
            await using SqlDataReader rows = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            using SqlBulkCopy copy = new(target, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.CheckConstraints, transaction)
            {
                DestinationTableName = targetTable,
                EnableStreaming = true
            };
            foreach (string? column in columns) copy.ColumnMappings.Add(column, column);
            await copy.WriteToServerAsync(rows, token);
        }
        if (afterCopy is not null) await afterCopy(source, target, transaction, token);
        await transaction.CommitAsync(token);
    }

    private static bool IsSystemDatabase(string name) =>
        new[] { "master", "model", "msdb", "tempdb" }.Contains(name, StringComparer.OrdinalIgnoreCase);
}
