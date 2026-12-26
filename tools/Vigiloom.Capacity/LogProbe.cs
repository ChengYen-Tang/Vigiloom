extern alias OperationsHost;

using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.HostLogs;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Capacity;

internal static class LogProbe
{
    private readonly record struct LogIdentity(Guid MessageId, Guid AgentId, Guid BatchId);
    private const int Agents = 100;
    private const int Events = 100;

    public static async Task RunAsync(string database, int size, CancellationToken token)
    {
        using WorkloadPool operations = new(database, "operations");
        using WorkloadPool host = new(database, "hosts");
        DropAcknowledgments failure = new();
        await using WebApplicationFactory<OperationsHost::Program> server = ProbeServer.Start<OperationsHost::Program>(
            new() { ["ConnectionStrings:Operations"] = operations.ConnectionString }, filter: failure);
        await MigrateAsync<OperationsDbContext>(server.Services, token);
        await MigrateAsync<CentralLogsDbContext>(server.Services, token);
        await MigrateAsync<SchedulingDbContext>(server.Services, token);
        await using ResourceProbe resources = new(database);
        await using AgentTraffic traffic = new(host.ConnectionString, resources.Address, Agents, null, ProbeServer.Address(server.Services));
        await resources.SeedAsync(Agents, token, traffic);
        await new Hosts(host.ConnectionString, Agents, traffic, 16).InitializeAsync(token);
        Guid[] sources = Enumerable.Range(0, Agents).Select(_ => Guid.CreateVersion7()).ToArray();
        Dictionary<Guid, (Guid Agent, Guid Batch)>[] expected = sources.Select(_ => new Dictionary<Guid, (Guid, Guid)>()).ToArray();
        for (int round = 0; round < 4; ++round)
        {
            bool loseResponses = round == 3;
            failure.Enabled = loseResponses;
            Dictionary<Guid, string>[] content = sources.Select(_ => new Dictionary<Guid, string>()).ToArray();
            byte[][] pending = new byte[Agents][];
            long bytes = 0;
            Storage start = await Storage.ReadAsync(database, token);
            Stopwatch watch = Stopwatch.StartNew();
            await Burst.RunAsync(loseResponses ? "host-log-lost-response" : "host-log", Agents, 16, async (index, ct) =>
            {
                Guid agent = traffic.Identities[index].AgentId;
                for (int offset = 0; offset < (loseResponses ? size : Events); offset += size)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    Guid batchId = Guid.CreateVersion7();
                    AgentLogRecord[] items = new AgentLogRecord[size];
                    for (int i = 0; i < size; ++i)
                    {
                        Guid id = Guid.CreateVersion7();
                        items[i] = new(id, now, $"Journal entry {index}/{round}/{offset + i}", null, null, null, null, null);
                        content[index].Add(id, items[i].Content);
                        expected[index].Add(id, (agent, batchId));
                    }
                    byte[] body = AgentLogBatchCodec.Serialize(new(AgentLogBatchCodec.SchemaVersion, batchId, now,
                        sources[index], AgentLogSourceKind.Journal, "System", 1, items));
                    Interlocked.Add(ref bytes, body.Length);
                    if (loseResponses)
                    {
                        pending[index] = body;
                        await traffic.UploadAsync(index, body, ct, HttpStatusCode.ServiceUnavailable);
                        continue;
                    }
                    await traffic.UploadAsync(index, body, ct);
                    await traffic.UploadAsync(index, body, ct);
                }
            }, token);
            await using CentralLogsDbContext logs = await server.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>()
                .CreateDbContextAsync(token);
            if (loseResponses)
            {
                failure.Enabled = false;
                if (failure.Count != Agents || await logs.Database.SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM agent.ReceivedBatches WHERE PendingDelivery = 1").SingleAsync(token) != Agents ||
                    await logs.HostLogs.CountAsync(token) != Agents * (3 * Events + size))
                    throw new InvalidOperationException("Delivery loss did not leave the expected committed logs and pending receipts.");
                await Burst.RunAsync("host-log-reconnect", Agents, 16,
                    (index, ct) => traffic.UploadAsync(index, pending[index], ct), token);
            }
            watch.Stop();
            int records = Agents * (loseResponses ? size : Events);
            Storage delta = (await Storage.ReadAsync(database, token)).Since(start);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                round, size, bytes, records, recordsPerSecond = records / watch.Elapsed.TotalSeconds,
                storage = delta
            }));
            await VerifyAsync(logs, content);
        }

        async Task VerifyAsync(CentralLogsDbContext logs, Dictionary<Guid, string>[] content)
        {
            Dictionary<Guid, (Guid Agent, Guid Batch)> remaining = expected.SelectMany(group => group).ToDictionary(item => item.Key, item => item.Value);
            int rows = remaining.Count;
            int batches = rows / size;
            await foreach (LogIdentity entry in logs.HostLogs.AsNoTracking().Select(x => new LogIdentity(x.MessageId, x.AgentId, x.BatchId))
                               .AsAsyncEnumerable().WithCancellation(token))
                if (!remaining.Remove(entry.MessageId, out (Guid Agent, Guid Batch) pair) || pair != (entry.AgentId, entry.BatchId))
                    throw new InvalidOperationException("Unexpected host log identity.");
            if (remaining.Count != 0) throw new InvalidOperationException("Missing host logs.");
            HostLogReader reader = new(server.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>());
            for (int index = 0; index < Agents; index++)
            {
                Guid agent = traffic.Identities[index].AgentId;
                foreach (HostLogEntry log in await reader.ReadAsync(agent, content[index].Keys, token))
                    if (log.AgentId != agent || log.SourceId != sources[index] ||
                        !content[index].Remove(log.MessageId, out string? original) || log.Content != original)
                        throw new InvalidOperationException("Restored log content or source mismatch.");
                if (content[index].Count != 0) throw new InvalidOperationException("Missing restored content.");
            }
            await VerifyDeliveryAsync(logs, rows, batches, token);
        }
    }

    private static async Task VerifyDeliveryAsync(CentralLogsDbContext logs, int rows, int batches, CancellationToken token)
    {
        int valid = await logs.Database.SqlQuery<int>($"""
            SELECT CASE WHEN
                (SELECT COUNT(*) FROM agent.ReceivedBatches WHERE PendingDelivery = 0) = {batches}
                AND NOT EXISTS (SELECT 1 FROM agent.ReceivedBatches WHERE PendingDelivery = 1)
                AND (SELECT COUNT(*) FROM agent.HostLogMessageIds) = {rows}
                AND (SELECT COUNT(*) FROM operations.TimelineRecords WHERE Source = 'host-log') = {rows}
                AND (SELECT COUNT(*) FROM logs.HostLogSecurityReferences) = {rows}
                AND (SELECT COUNT(*) FROM scheduling.Outbox) = {batches}
                AND NOT EXISTS (SELECT AgentId, BatchId FROM logs.HostLogs
                                EXCEPT SELECT AgentId, BatchId FROM agent.ReceivedBatches)
                AND NOT EXISTS (SELECT AgentId, MessageId FROM logs.HostLogs
                                EXCEPT SELECT AgentId, MessageId FROM agent.HostLogMessageIds)
                AND NOT EXISTS (SELECT RowId FROM logs.HostLogs
                                EXCEPT SELECT LocalLogRowId FROM operations.TimelineRecords WHERE Source = 'host-log')
                AND NOT EXISTS (SELECT AgentId, MessageId FROM logs.HostLogs
                                EXCEPT SELECT AgentId, MessageId FROM logs.HostLogSecurityReferences)
                AND NOT EXISTS (SELECT DeliveryId FROM logs.HostLogSecurityReferences
                                EXCEPT SELECT MessageId FROM scheduling.Outbox)
                THEN 1 ELSE 0 END AS [Value]
            """).SingleAsync(token);
        if (valid != 1) throw new InvalidOperationException("Log receipt, timeline or outbox mismatch.");
    }

    private sealed class DropAcknowledgments : IStartupFilter
    {
        public volatile bool Enabled;
        public int Count;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                if (Enabled && context.Request.Path == "/internal/v1/host-logs")
                    context.Response.OnStarting(() =>
                    {
                        if (context.Response.StatusCode == StatusCodes.Status200OK)
                        {
                            Interlocked.Increment(ref Count);
                            context.Abort();
                        }
                        return Task.CompletedTask;
                    });
                await proceed(context);
            });
            next(app);
        };
    }

    private static async Task MigrateAsync<T>(IServiceProvider services, CancellationToken token) where T : DbContext
    {
        await using T db = await services.GetRequiredService<IDbContextFactory<T>>().CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);
    }
}
