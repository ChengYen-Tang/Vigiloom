using Temporalio.Client;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Work;

namespace Vigiloom.Infrastructure.Tests.Work;

[TestClass]
[TestCategory("Integration")]
public sealed class ServiceWorkTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ProducerSubmitsWorkToTheDestinationWorkerAndReadsItsResult()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");

        string queue = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        string id = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddVigiloomTemporalClient(address, "default");
        builder.Services.AddVigiloomTemporalWorker<TestHandler>(queue);
        using IHost host = builder.Build();
        await host.StartAsync(TestContext.CancellationToken);
        try
        {
            using IServiceScope scope = host.Services.CreateScope();
            ServiceWorkClient producer = scope.ServiceProvider.GetRequiredService<ServiceWorkClient>();
            await producer.StartAsync(id, queue, new("inventory", "device-123"), TestContext.CancellationToken);
            string? result = await producer.Get(id).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
            Assert.AreEqual("inventory:device-123", result);
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    [TestMethod]
    [TestCategory("Database")]
    public async Task SqlOutboxDispatchesOnceAfterRollbackAndLostAcknowledgement()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");
        TemporalClient client = await TemporalClient.ConnectAsync(new(address));
        string queue = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        TestHandler handler = new();
        using Temporalio.Worker.TemporalWorker worker = ServiceWorkWorker.Create(client, queue, handler);
        await worker.ExecuteAsync(async () => await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            TemporalOutboxHandler outboxHandler = new(new ServiceWorkClient(client));
            OutboxMessage message = new(Guid.CreateVersion7(), TemporalOutboxHandler.Type,
                JsonSerializer.Serialize(new TemporalWorkRequest(queue, new("inventory", "device-123"))));
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            OutboxWriter writer = new([outboxHandler]);
            await using (SqlTransaction rollback = (SqlTransaction)await connection.BeginTransactionAsync(token))
            {
                await writer.WriteAsync(message, connection, rollback, token);
                await rollback.RollbackAsync(token);
            }
            await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
            {
                await writer.WriteAsync(message, connection, transaction, token);
                await transaction.CommitAsync(token);
            }
            OutboxDispatcher dispatcher = new(database.ConnectionString, [outboxHandler], NullLogger<OutboxDispatcher>.Instance);
            await dispatcher.DispatchAsync(token);
            string? result = await new ServiceWorkClient(client).Get(message.MessageId.ToString("D")).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), token);
            Assert.AreEqual("inventory:device-123", result);
            Assert.AreEqual(message.MessageId.ToString("D"), handler.LastDeliveryId);
            await using (SqlCommand simulateLostAck = connection.CreateCommand())
            {
                simulateLostAck.CommandText = "UPDATE scheduling.Outbox SET State = 0, AvailableAt = SYSDATETIMEOFFSET() WHERE MessageId = @id";
                simulateLostAck.Parameters.AddWithValue("@id", message.MessageId);
                await simulateLostAck.ExecuteNonQueryAsync(token);
            }
            await dispatcher.DispatchAsync(token);
            Assert.AreEqual(1, handler.Executions);
            await using SqlCommand check = connection.CreateCommand();
            check.CommandText = "SELECT State FROM scheduling.Outbox WHERE MessageId = @id";
            check.Parameters.AddWithValue("@id", message.MessageId);
            Assert.AreEqual(2, (int)(await check.ExecuteScalarAsync(token))!);
        }, TestContext.CancellationToken), TestContext.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Database")]
    public async Task OneBusinessTransactionDeliversToBothDestinationServices()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");
        TemporalClient client = await TemporalClient.ConnectAsync(new(address));
        Guid[]? ids = new Guid[2];
        string[] queues = ["vigiloom-test-" + Guid.CreateVersion7().ToString("N"), "vigiloom-test-" + Guid.CreateVersion7().ToString("N")];
        TestHandler[] handlers = [new TestHandler(), new TestHandler()];
        using Temporalio.Worker.TemporalWorker first = ServiceWorkWorker.Create(client, queues[0], handlers[0]);
        using Temporalio.Worker.TemporalWorker second = ServiceWorkWorker.Create(client, queues[1], handlers[1]);
        try
        {
            await first.ExecuteAsync(async () => await second.ExecuteAsync(async () =>
                await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
                {
                    DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                    await using SchedulingDbContext db = new(options);
                    await db.Database.MigrateAsync(token);
                    TemporalOutboxHandler handler = new(new ServiceWorkClient(client));
                    ServiceCollection services = new();
                    services.AddVigiloomTemporalClient(address, "default");
                    using ServiceProvider provider = services.BuildServiceProvider();
                    using IServiceScope scope = provider.CreateScope();
                    TemporalWorkWriter writer = scope.ServiceProvider.GetRequiredService<TemporalWorkWriter>();
                    await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
                    {
                        for (int index = 0; index < ids.Length; index++)
                            ids[index] = await writer.WriteAsync(db, queues[index], new("device-change", "device-123"), token);
                        await transaction.CommitAsync(token);
                    }
                    await new OutboxDispatcher(database.ConnectionString, [handler], NullLogger<OutboxDispatcher>.Instance).DispatchAsync(token);
                    ServiceWorkClient producer = new(client);
                    foreach (Guid id in ids)
                        Assert.AreEqual("device-change:device-123", await producer.Get(id.ToString("D")).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), token));
                    Assert.AreEqual(1, handlers[0].Executions);
                    Assert.AreEqual(1, handlers[1].Executions);
                }, TestContext.CancellationToken), TestContext.CancellationToken), TestContext.CancellationToken);
        }
        finally
        {
            using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
            foreach (Guid id in ids.Where(id => id != Guid.Empty))
            {
                try
                {
                    await client.WorkflowService.DeleteWorkflowExecutionAsync(new()
                    {
                        Namespace = "default",
                        WorkflowExecution = new() { WorkflowId = id.ToString("D") }
                    }, new Temporalio.Client.RpcOptions { CancellationToken = cleanup.Token });
                }
                catch (Temporalio.Exceptions.RpcException error) when (error.Code == Temporalio.Exceptions.RpcException.StatusCode.NotFound) { }
            }
        }
    }

    [TestMethod]
    [TestCategory("Database")]
    public async Task PendingSqlWorkIsDeliveredAfterTemporalRecovers()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");
        TemporalClient client = await TemporalClient.ConnectAsync(new(address));
        string queue = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        Guid id = Guid.CreateVersion7();
        TestHandler handler = new();
        using Temporalio.Worker.TemporalWorker worker = ServiceWorkWorker.Create(client, queue, handler);
        try
        {
            await worker.ExecuteAsync(async () => await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
            {
                DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
                TemporalClient offlineClient = TemporalClient.CreateLazy(new("127.0.0.1:1"));
                TemporalOutboxHandler offlineHandler = new(new ServiceWorkClient(offlineClient));
                OutboxMessage message = new(id, TemporalOutboxHandler.Type,
                    JsonSerializer.Serialize(new TemporalWorkRequest(queue, new("inventory", "device-123"))));
                await using SqlConnection connection = new(database.ConnectionString);
                await connection.OpenAsync(token);
                await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
                {
                    await new OutboxWriter([offlineHandler]).WriteAsync(message, connection, transaction, token);
                    await transaction.CommitAsync(token);
                }
                await new OutboxDispatcher(database.ConnectionString, [offlineHandler], NullLogger<OutboxDispatcher>.Instance,
                    TimeSpan.FromSeconds(2)).DispatchAsync(token);
                await using (SqlCommand check = connection.CreateCommand())
                {
                    check.CommandText = "SELECT State, Attempts, LastFailureCode FROM scheduling.Outbox WHERE MessageId = @id";
                    check.Parameters.AddWithValue("@id", id);
                    await using SqlDataReader reader = await check.ExecuteReaderAsync(token);
                    Assert.IsTrue(await reader.ReadAsync(token));
                    Assert.AreEqual(0, reader.GetInt32(0));
                    Assert.AreEqual(1, reader.GetInt32(1));
                    Assert.IsFalse(reader.IsDBNull(2));
                }
                await using (SqlCommand retry = connection.CreateCommand())
                {
                    retry.CommandText = "UPDATE scheduling.Outbox SET AvailableAt = SYSDATETIMEOFFSET() WHERE MessageId = @id";
                    retry.Parameters.AddWithValue("@id", id);
                    await retry.ExecuteNonQueryAsync(token);
                }
                TemporalOutboxHandler onlineHandler = new(new ServiceWorkClient(client));
                await new OutboxDispatcher(database.ConnectionString, [onlineHandler], NullLogger<OutboxDispatcher>.Instance).DispatchAsync(token);
                string? result = await new ServiceWorkClient(client).Get(id.ToString("D")).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), token);
                Assert.AreEqual("inventory:device-123", result);
                Assert.AreEqual(1, handler.Executions);
                await using SqlCommand completed = connection.CreateCommand();
                completed.CommandText = "SELECT State FROM scheduling.Outbox WHERE MessageId = @id";
                completed.Parameters.AddWithValue("@id", id);
                Assert.AreEqual(2, (int)(await completed.ExecuteScalarAsync(token))!);
            }, TestContext.CancellationToken), TestContext.CancellationToken);
        }
        finally
        {
            using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
            try
            {
                await client.WorkflowService.DeleteWorkflowExecutionAsync(new()
                {
                    Namespace = "default",
                    WorkflowExecution = new() { WorkflowId = id.ToString("D") }
                }, new Temporalio.Client.RpcOptions { CancellationToken = cleanup.Token });
            }
            catch (Temporalio.Exceptions.RpcException error) when (error.Code == Temporalio.Exceptions.RpcException.StatusCode.NotFound) { }
        }
    }

    [TestMethod]
    public async Task MultipleWorkersShareQueueWithoutDuplicatingWork()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");
        TemporalClient client = await TemporalClient.ConnectAsync(new(address));
        string queue = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        string[] ids = Enumerable.Range(0, 8).Select(_ => "vigiloom-test-" + Guid.CreateVersion7().ToString("N")).ToArray();
        CountingHandler handler = new();
        TemporalClient secondClient = await TemporalClient.ConnectAsync(new(address));
        using Temporalio.Worker.TemporalWorker first = ServiceWorkWorker.Create(client, queue, handler);
        using Temporalio.Worker.TemporalWorker second = ServiceWorkWorker.Create(secondClient, queue, handler);
        try
        {
            await first.ExecuteAsync(async () => await second.ExecuteAsync(async () =>
            {
                ServiceWorkClient producer = new(client);
                WorkflowHandle<ServiceWorkflow, string?>[] handles = await Task.WhenAll(ids.Select(id => producer.StartAsync(id, queue, new("test", id), TestContext.CancellationToken)));
                string?[] results = await Task.WhenAll(handles.Select(handle => handle.GetResultAsync())).WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
                Assert.AreSequenceEqual(ids, results, SequenceOrder.InAnyOrder);
                Assert.HasCount(ids.Length, handler.Counts);
                Assert.IsTrue(handler.Counts.Values.All(count => count == 1));
            }, TestContext.CancellationToken), TestContext.CancellationToken);
        }
        finally
        {
            using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
            foreach (string? id in ids)
            {
                try
                {
                    await client.WorkflowService.DeleteWorkflowExecutionAsync(new()
                    {
                        Namespace = "default",
                        WorkflowExecution = new() { WorkflowId = id }
                    }, new Temporalio.Client.RpcOptions { CancellationToken = cleanup.Token });
                }
                catch (Temporalio.Exceptions.RpcException error) when (error.Code == Temporalio.Exceptions.RpcException.StatusCode.NotFound) { }
            }
        }
    }

    private sealed class CountingHandler : IServiceWorkHandler
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, int> Counts { get; } = new();
        public Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
        {
            Counts.AddOrUpdate(work.Payload, 1, (_, count) => count + 1);
            return Task.FromResult<string?>(work.Payload);
        }
    }

    [TestMethod]
    public async Task WorkRetriesTransientFailuresAndExposesPermanentFailure()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");
        TemporalClient client = await TemporalClient.ConnectAsync(new(address));
        string queue = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        string[] ids = ["vigiloom-test-" + Guid.CreateVersion7().ToString("N"), "vigiloom-test-" + Guid.CreateVersion7().ToString("N")];
        RetryHandler handler = new();
        using Temporalio.Worker.TemporalWorker worker = ServiceWorkWorker.Create(client, queue, handler);
        try
        {
            await worker.ExecuteAsync(async () =>
            {
                ServiceWorkClient producer = new(client);
                WorkflowHandle<ServiceWorkflow, string?> transient = await producer.StartAsync(ids[0], queue, new("retry", ""), TestContext.CancellationToken);
                Assert.AreEqual("recovered", await transient.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken));
                Assert.AreEqual(2, handler.Attempts);
                WorkflowHandle<ServiceWorkflow, string?> permanent = await producer.StartAsync(ids[1], queue, new("invalid", ""), TestContext.CancellationToken);
                await Assert.ThrowsAsync<Temporalio.Exceptions.WorkflowFailedException>(async () =>
                    await permanent.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken));
                Assert.AreEqual(Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Failed, (await permanent.DescribeAsync()).Status);
            }, TestContext.CancellationToken);
        }
        finally
        {
            using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
            foreach (string? id in ids)
            {
                try
                {
                    await client.WorkflowService.DeleteWorkflowExecutionAsync(new()
                    {
                        Namespace = "default",
                        WorkflowExecution = new() { WorkflowId = id }
                    }, new Temporalio.Client.RpcOptions { CancellationToken = cleanup.Token });
                }
                catch (Temporalio.Exceptions.RpcException error) when (error.Code == Temporalio.Exceptions.RpcException.StatusCode.NotFound) { }
            }
        }
    }

    private sealed class RetryHandler : IServiceWorkHandler
    {
        public int Attempts { get; private set; }
        public Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
        {
            if (work.Kind == "invalid") throw new Temporalio.Exceptions.ApplicationFailureException("Invalid work", nonRetryable: true);
            if (++Attempts == 1) throw new InvalidOperationException("Temporary failure");
            return Task.FromResult<string?>("recovered");
        }
    }

    [TestMethod]
    public async Task CancelRunningWorkReachesTheActivityHandler()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL to run the Temporal integration test.");
        TemporalClient client = await TemporalClient.ConnectAsync(new(address));
        string queue = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        string id = "vigiloom-test-" + Guid.CreateVersion7().ToString("N");
        CancelHandler handler = new();
        using Temporalio.Worker.TemporalWorker worker = ServiceWorkWorker.Create(client, queue, handler);
        try
        {
            await worker.ExecuteAsync(async () =>
            {
                try
                {
                    WorkflowHandle<ServiceWorkflow, string?> workflow = await new ServiceWorkClient(client).StartAsync(id, queue, new("test", ""), TestContext.CancellationToken);
                    await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
                    await workflow.CancelAsync();
                    await handler.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
                    Temporalio.Api.Enums.V1.WorkflowExecutionStatus status = (await workflow.DescribeAsync()).Status;
                    Assert.AreEqual(Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Running, status);
                    handler.AllowCompletion.TrySetResult();
                    await Assert.ThrowsAsync<Temporalio.Exceptions.WorkflowFailedException>(async () =>
                        await workflow.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken));
                    Assert.AreEqual(Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Canceled, (await workflow.DescribeAsync()).Status);
                }
                finally { handler.AllowCompletion.TrySetResult(); }
            }, TestContext.CancellationToken);
        }
        finally
        {
            using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
            try
            {
                await client.WorkflowService.DeleteWorkflowExecutionAsync(new()
                {
                    Namespace = "default",
                    WorkflowExecution = new() { WorkflowId = id }
                }, new Temporalio.Client.RpcOptions { CancellationToken = cleanup.Token });
            }
            catch (Temporalio.Exceptions.RpcException error) when (error.Code == Temporalio.Exceptions.RpcException.StatusCode.NotFound) { }
        }
    }

    private sealed class CancelHandler : IServiceWorkHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                await AllowCompletion.Task;
                throw;
            }
            return null;
        }
    }

    public sealed class TestHandler : IServiceWorkHandler
    {
        public int Executions { get; private set; }
        public string? LastDeliveryId { get; private set; }
        public Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
        {
            Executions++;
            LastDeliveryId = work.DeliveryId;
            return Task.FromResult<string?>($"{work.Kind}:{work.Payload}");
        }
    }
}
