using Hangfire.SqlServer;

namespace Vigiloom.Testing.SqlServer;

/// <summary>Initializes Hangfire storage in a test-owned database.</summary>
public static class HangfireSchemaInstaller
{
    public static Task InstallAsync(string connectionString, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var storage = new SqlServerStorage(connectionString, new SqlServerStorageOptions
        {
            PrepareSchemaIfNecessary = true
        });
        using var connection = storage.GetConnection();
        return Task.CompletedTask;
    }
}
