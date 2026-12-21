using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.Observability.Persistence;
using Vigiloom.Resources.Persistence;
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
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.schemas WHERE name IN ('identity','resources','network','agent','service','operations','security','scheduling','hangfire')";
            Assert.AreEqual(9, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
        }, context.CancellationToken);

    [TestMethod]
    public Task ApplicationUpgradePreservesKeysAndIsolation() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await using ResourcesDbContext resources = new(new DbContextOptionsBuilder<ResourcesDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options);
            await using ServiceObservabilityDbContext observations = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options);
            await resources.GetService<IMigrator>().MigrateAsync("20261220071222_RemoveDevicePublicationTemplates", token);
            await observations.GetService<IMigrator>().MigrateAsync("20261221142520_OtlpNetworkPolicy", token);
            Guid shared = Guid.CreateVersion7(), own = Guid.CreateVersion7(), revoked = Guid.CreateVersion7();
            Guid active = Guid.CreateVersion7(), stopped = Guid.CreateVersion7(), platform = Guid.CreateVersion7(), disabled = Guid.CreateVersion7();
            byte[] verifier = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            await observations.Database.ExecuteSqlAsync($"""
                DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();
                INSERT service.Sources (Id, Name, Verifier, CreatedAt, UpdatedAt, IsSelf, RevokedAt)
                    VALUES ({shared}, 'shared', {verifier}, @now, @now, 0, NULL),
                           ({own}, 'platform', {verifier}, @now, @now, 1, NULL),
                           ({revoked}, 'revoked', {verifier}, @now, @now, 0, @now);
                INSERT service.Services (Id, SourceId, ServiceKey, Environment, DisplayName, ApprovedAt, CreatedAt, UpdatedAt, IsPublic, RevokedAt)
                    VALUES ({active}, {shared}, 'active', 'prod', 'Active', @now, @now, @now, 0, NULL),
                           ({stopped}, {shared}, 'stopped', 'prod', 'Stopped', @now, @now, @now, 0, @now),
                           ({platform}, {own}, 'platform', 'prod', 'Platform', @now, @now, @now, 0, NULL),
                           ({disabled}, {revoked}, 'disabled', 'prod', 'Disabled', @now, @now, @now, 0, NULL);
                INSERT resources.ApplicationServices (Id, SourceId, ServiceKey, Environment, DisplayName, ApprovedAt, CreatedAt, UpdatedAt, IsPublic, RevokedAt)
                    SELECT Id, SourceId, ServiceKey, Environment, DisplayName, ApprovedAt, CreatedAt, UpdatedAt, IsPublic, RevokedAt FROM service.Services;
                """, token);

            await RunAsync(database.ConnectionString, "initialize-observability", token, "Run initialize-resources before initialize-observability");
            Guid missing = Guid.CreateVersion7();
            await resources.Database.ExecuteSqlAsync($"UPDATE resources.ApplicationServices SET SourceId = {missing} WHERE Id = {platform}", token);
            await RunAsync(database.ConnectionString, "initialize-resources", token, "Application source mapping is incomplete");
            await resources.Database.ExecuteSqlAsync($"UPDATE resources.ApplicationServices SET SourceId = {own} WHERE Id = {platform}", token);
            await RunAsync(database.ConnectionString, "initialize-resources", token);
            await RunAsync(database.ConnectionString, "initialize-observability", token);

            Assert.IsTrue(await resources.ApplicationServices.AnyAsync(x => x.Id == platform && x.IsSelf, token));
            Assert.IsTrue(await resources.ApplicationServices.AnyAsync(x => x.Id == active && x.RevokedAt == null && !x.IsSelf, token));
            Assert.AreEqual(2, await resources.ApplicationServices.CountAsync(x => x.RevokedAt != null, token));
            Assert.AreEqual(2, await observations.Services.CountAsync(x => x.RevokedAt != null, token));
            Assert.IsTrue(await observations.Services.AnyAsync(x => x.Id == platform && x.IsSelf && x.ReportKeyId == null, token));
            Assert.IsTrue(await observations.Services.AnyAsync(x => x.Id == disabled && x.ReportKeyId == null, token));
            Assert.IsTrue(await observations.Services.AnyAsync(x => x.Id == active && x.ReportKeyId == shared && x.MetricSeriesScope == shared, token));
            Assert.AreSequenceEqual(verifier, (await observations.Services.SingleAsync(x => x.Id == active, token)).ReportVerifier!);
        }, context.CancellationToken);

    private static async Task RunAsync(string connection, string command, CancellationToken token, string? expectedFailure = null)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Vigiloom.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        string configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        ProcessStartInfo? start = new("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string? argument in new[] { "run", "--project", Path.Combine(root.FullName, "src", "Hosts", "Vigiloom.Migrator"), "--configuration", configuration, "--no-build", "--no-restore", "--", command })
            start.ArgumentList.Add(argument);
        foreach (string? name in new[] { "IDENTITY", "RESOURCES", "NETWORK", "HOST", "OBSERVABILITY", "OPERATIONS", "SECURITY", "SCHEDULING" })
            start.Environment[$"VIGILOOM_{name}_SQL_CONNECTION"] = connection;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Migrator.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(token);
        Task<string> error = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
            string diagnostics = $"{await output} {await error}";
            if (expectedFailure is null) Assert.AreEqual(0, process.ExitCode, $"Migrator failed: {diagnostics}");
            else
            {
                Assert.AreNotEqual(0, process.ExitCode);
                Assert.Contains(expectedFailure, diagnostics);
            }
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
