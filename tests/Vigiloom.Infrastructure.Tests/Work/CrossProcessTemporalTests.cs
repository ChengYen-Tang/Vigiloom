using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Temporalio.Client;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Exceptions;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Infrastructure.Tests.Work;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class CrossProcessTemporalTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task CommittedWorkReachesSeparateServiceAfterItStarts()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");
        TemporalClient temporal = await TemporalClient.ConnectAsync(new(address));
        string queue = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        Guid id = Guid.CreateVersion7();
        Guid restartedId = Guid.CreateVersion7();
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (destination, token) =>
        {
            await MigrateAsync(source.ConnectionString, token);
            await MigrateAsync(destination.ConnectionString, token);
            await using (SqlConnection db = new(destination.ConnectionString))
            {
                await db.OpenAsync(token);
                await using SqlCommand setup = db.CreateCommand();
                setup.CommandText = "CREATE TABLE scheduling.ProbeEffects (MessageId uniqueidentifier NOT NULL PRIMARY KEY)";
                await setup.ExecuteNonQueryAsync(token);
            }
            TemporalOutboxHandler handler = new(new ServiceWorkClient(temporal));
            await using (SqlConnection db = new(source.ConnectionString))
            {
                await db.OpenAsync(token);
                await using SqlTransaction transaction = (SqlTransaction)await db.BeginTransactionAsync(token);
                TemporalWorkRequest request = new(queue, new("probe", id.ToString("D")));
                await new OutboxWriter([handler]).WriteAsync(new(id, handler.MessageType, JsonSerializer.Serialize(request)), db, transaction, token);
                await transaction.CommitAsync(token);
            }
            try
            {
                await new OutboxDispatcher(source.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance).DispatchAsync(token);

                DirectoryInfo outputDirectory = new(AppContext.BaseDirectory);
                string configuration = outputDirectory.Parent!.Name;
                string probe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Vigiloom.MessagingProbe/bin", configuration, outputDirectory.Name, "Vigiloom.MessagingProbe.dll"));
                ProcessStartInfo? start = new("dotnet") { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add(probe);
                start.Environment["VIGILOOM_TEST_TEMPORAL"] = address;
                start.Environment["VIGILOOM_PROBE_TRANSPORT"] = "temporal";
                start.Environment["VIGILOOM_PROBE_DATABASE"] = destination.ConnectionString;
                start.Environment["VIGILOOM_PROBE_QUEUE"] = queue;
                start.Environment["VIGILOOM_PROBE_MESSAGE"] = id.ToString("D");
                using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Temporal probe.");
                try
                {
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(75));
                    await child.WaitForExitAsync(timeout.Token);
                    Assert.AreEqual(0, child.ExitCode);
                    await using SqlConnection db = new(destination.ConnectionString);
                    await db.OpenAsync(timeout.Token);
                    await using SqlCommand verify = db.CreateCommand();
                    verify.CommandText = "SELECT COUNT(*) FROM scheduling.ProbeEffects WHERE MessageId = @id";
                    verify.Parameters.AddWithValue("@id", id);
                    Assert.AreEqual(1, (int)(await verify.ExecuteScalarAsync(timeout.Token))!);
                    await using (SqlConnection sourceDb = new(source.ConnectionString))
                    {
                        await sourceDb.OpenAsync(timeout.Token);
                        await using SqlTransaction transaction = (SqlTransaction)await sourceDb.BeginTransactionAsync(timeout.Token);
                        TemporalWorkRequest request = new(queue, new("probe", restartedId.ToString("D")));
                        await new OutboxWriter([handler]).WriteAsync(new(restartedId, handler.MessageType, JsonSerializer.Serialize(request)), sourceDb, transaction, timeout.Token);
                        await transaction.CommitAsync(timeout.Token);
                    }
                    await new OutboxDispatcher(source.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance).DispatchAsync(timeout.Token);
                    start.Environment["VIGILOOM_PROBE_MESSAGE"] = restartedId.ToString("D");
                    using Process restarted = Process.Start(start) ?? throw new InvalidOperationException("Could not restart the Temporal probe.");
                    try
                    {
                        await restarted.WaitForExitAsync(timeout.Token);
                        Assert.AreEqual(0, restarted.ExitCode);
                    }
                    finally
                    {
                        if (!restarted.HasExited)
                        {
                            restarted.Kill(entireProcessTree: true);
                            using CancellationTokenSource stop = new(TimeSpan.FromSeconds(10));
                            await restarted.WaitForExitAsync(stop.Token);
                        }
                    }
                    verify.Parameters["@id"].Value = restartedId;
                    Assert.AreEqual(1, (int)(await verify.ExecuteScalarAsync(timeout.Token))!);
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
                        await child.WaitForExitAsync(cleanup.Token);
                    }
                }
            }
            finally
            {
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
                foreach (Guid workflowId in new[] { id, restartedId })
                try
                {
                    await temporal.WorkflowService.DeleteWorkflowExecutionAsync(new DeleteWorkflowExecutionRequest
                    {
                        Namespace = "default",
                        WorkflowExecution = new Temporalio.Api.Common.V1.WorkflowExecution { WorkflowId = workflowId.ToString("D") }
                    }, new RpcOptions { CancellationToken = cleanup.Token });
                }
                catch (RpcException error) when (error.Code == RpcException.StatusCode.NotFound) { }
            }
        }, outerToken), TestContext.CancellationToken);
    }

    private static async Task MigrateAsync(string connectionString, CancellationToken token)
    {
        DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using SchedulingDbContext db = new(options);
        await db.Database.MigrateAsync(token);
    }
}
