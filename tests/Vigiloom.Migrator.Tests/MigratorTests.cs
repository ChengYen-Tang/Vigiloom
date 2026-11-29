using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Migrator.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class MigratorTests(TestContext context)
{
    [TestMethod]
    public Task FreshInstallInitializesServicesAndCanBeRepeated() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await RunAsync(database.ConnectionString, "fresh-install", token);
            await RunAsync(database.ConnectionString, "fresh-install", token);
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.schemas WHERE name IN ('identity','resources','network','agent','service','operations','security','scheduling','hangfire')";
            Assert.AreEqual(9, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
        }, context.CancellationToken);

    private static async Task RunAsync(string connection, string command, CancellationToken token)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Vigiloom.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "run", "--project", Path.Combine(root.FullName, "src", "Hosts", "Vigiloom.Migrator"), "--configuration", configuration, "--no-build", "--no-restore", "--", command })
            start.ArgumentList.Add(argument);
        foreach (var name in new[] { "IDENTITY", "RESOURCES", "NETWORK", "HOST", "OBSERVABILITY", "OPERATIONS", "SECURITY", "SCHEDULING" })
            start.Environment[$"VIGILOOM_{name}_SQL_CONNECTION"] = connection;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Migrator.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
            Assert.AreEqual(0, process.ExitCode, $"Migrator failed: {await output} {await error}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
