using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using StackExchange.Redis;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Work;

namespace Vigiloom.Capacity;

internal static class TransportRecovery
{
    public static async Task BrokerAsync(SchedulingDbContext db, int port, CancellationToken token)
    {
        string connection = db.Database.GetConnectionString()!;
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>()
            .UseSqlServer(connection, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
        await using OperationsDbContext operations = new(options);
        await operations.Database.MigrateAsync(token);
        await using LoopbackLink link = new(port);
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ConnectionStrings:Operations"] = connection;
        config["RabbitMQ:HostName"] = "127.0.0.1";
        config["RabbitMQ:Port"] = link.Port.ToString();
        string queue = $"recovery.{Guid.CreateVersion7():N}";
        EventSubscription subscription = new(queue, [EventTimelineWork.Kind]);
        EventTopology topology = new(queue, [subscription]);
        await using RabbitConnection broker = new(config);
        await using RabbitEventPublisher publisher = new(broker, topology);
        EventOutboxHandler handler = new(publisher);
        EventOutbox events = new(new OutboxWriter([handler]));
        using ILoggerFactory logs = LoggerFactory.Create(builder => builder.AddConsole());
        OutboxDispatcher dispatcher = new(connection, [handler], logs.CreateLogger<OutboxDispatcher>());
        IConnection original = await broker.GetAsync(token);
        Guid first = Guid.CreateVersion7();
        CommitBarrier barrier = new(new EventWorkAdapter<OperationsWorkHandler>(new(config, new(), new(), new())), first);
        await using ServiceProvider provider = new ServiceCollection().AddSingleton<IServiceEventHandler>(barrier).BuildServiceProvider();
        using RabbitEventReceiver receiver = new(broker, topology, subscription, provider.GetRequiredService<IServiceScopeFactory>(),
            logs.CreateLogger<RabbitEventReceiver>());
        await receiver.StartAsync(token);
        const int backlog = 256;
        Guid[] ids = [first, .. Enumerable.Range(1, backlog).Select(_ => Guid.CreateVersion7())];
        try
        {
            await EnqueueAsync([first]);
            await dispatcher.DispatchAsync(token);
            await barrier.Committed.Task.WaitAsync(token);
            link.Disconnect();
            while (original.IsOpen) await Task.Delay(20, token);
            barrier.Release.TrySetResult();
            await EnqueueAsync(ids[1..]);
            Stopwatch timer = Stopwatch.StartNew();
            await dispatcher.DispatchAsync(token);
            double failedDispatchMs = timer.Elapsed.TotalMilliseconds;
            if (await db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS [Value] FROM scheduling.Outbox
                WHERE State = 0 AND LeaseId IS NULL AND (Attempts = 0 OR (Attempts = 1 AND LastFailureCode = N'transport_unavailable'))
                """).SingleAsync(token) != backlog ||
                await db.Database.SqlQueryRaw<int>("SELECT SUM(Attempts) AS [Value] FROM scheduling.Outbox WHERE State = 0").SingleAsync(token) != 1)
            {
                string[] states = await db.Database.SqlQueryRaw<string>("""
                    SELECT CONCAT(State, '/', Attempts, '/', LastFailureCode, '/', COUNT(*)) AS [Value]
                    FROM scheduling.Outbox GROUP BY State, Attempts, LastFailureCode
                    """).ToArrayAsync(token);
                throw new InvalidOperationException($"Established connection loss did not pause pending work. {string.Join(", ", states)}");
            }
            link.Restore();
            timer.Restart();
            await dispatcher.DispatchAsync(token);
            double publishedMs = timer.Elapsed.TotalMilliseconds;
            await barrier.Replayed.Task.WaitAsync(token);
            while (await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(token) < ids.Length)
                await Task.Delay(50, token);
            double drainMs = timer.Elapsed.TotalMilliseconds;
            await using IChannel channel = await (await broker.GetAsync(token)).CreateChannelAsync(cancellationToken: token);
            if (await channel.MessageCountAsync(queue, token) != 0) throw new InvalidOperationException("Broker backlog remains.");
            Guid[] completed = await db.Database.SqlQueryRaw<Guid>("""
                SELECT MessageId FROM scheduling.Outbox WHERE State = 2 AND LeaseId IS NULL AND Payload = N'{{}}'
                  AND MessageId IN (SELECT MessageId FROM scheduling.WorkReceipts)
                """).ToArrayAsync(token);
            Guid[] timeline = await db.Database.SqlQueryRaw<Guid>("""
                SELECT MessageId FROM operations.TimelineRecords WHERE ResourceId = MessageId
                  AND Summary = CONVERT(nvarchar(36), MessageId)
                """).ToArrayAsync(token);
            if (barrier.FirstDeliveries != 2 || !Exact(completed) || !Exact(timeline) ||
                await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM operations.TimelineRecords").SingleAsync(token) != ids.Length ||
                await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(token) != ids.Length)
                throw new InvalidOperationException("Outbox, receipts and timeline did not reconcile.");
            Console.WriteLine(JsonSerializer.Serialize(new { name = "brokerReconnect", backlog, barrier.FirstDeliveries,
                failedDispatchMs, publishedMs, drainMs }));
        }
        finally
        {
            barrier.Release.TrySetResult();
            await receiver.StopAsync(token);
        }

        bool Exact(Guid[] actual) => actual.Length == ids.Length && ids.ToHashSet().SetEquals(actual);

        async Task EnqueueAsync(Guid[] entries)
        {
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            foreach (Guid id in entries)
            {
                EventTimelineDelivery delivery = new(id, new("inventory", DateTimeOffset.UtcNow, id, "device", id.ToString("D"), "test", "/devices"));
                await events.WriteAsync(new(id, EventTimelineWork.Kind, JsonSerializer.Serialize(delivery)), db, token);
            }
            await transaction.CommitAsync(token);
        }
    }

    private sealed class CommitBarrier(IServiceEventHandler handler, Guid first) : IServiceEventHandler
    {
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Replayed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FirstDeliveries { get; private set; }

        public async Task HandleAsync(ServiceEvent message, CancellationToken token)
        {
            await handler.HandleAsync(message, token);
            if (message.Id != first) return;
            ++FirstDeliveries;
            if (Committed.TrySetResult()) await Release.Task.WaitAsync(token);
            else Replayed.TrySetResult();
        }
    }

    public static async Task CacheAsync(int port, CancellationToken token)
    {
        await using LoopbackLink link = new(port);
        using ConnectionMultiplexer writer = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{link.Port}");
        using ConnectionMultiplexer reader = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        DiagnosticBuffer source = new(writer, new());
        DiagnosticBuffer replica = new(reader, new());
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await WriteAsync(now, 1);
        link.Disconnect();
        while (writer.IsConnected) await Task.Delay(20, token);
        if (await source.LastReceivedAsync(id, DiagnosticSignal.Log, token) is not null)
            throw new InvalidOperationException("Unexpected disconnected cache hit.");
        Stopwatch timer = Stopwatch.StartNew();
        link.Restore();
        while (!writer.IsConnected) await Task.Delay(20, token);
        await WriteAsync(now.AddMilliseconds(1), 2);
        Console.WriteLine(JsonSerializer.Serialize(new { name = "cacheReconnect", elapsedMs = timer.Elapsed.TotalMilliseconds }));

        async Task WriteAsync(DateTimeOffset time, byte marker)
        {
            await source.AppendExportAsync([(id, new(DiagnosticSignal.Log, id, [marker]))], time, null, token);
            DiagnosticMinute minute = await replica.ReadMinuteAsync(id, time, token);
            if (minute.Incomplete || !minute.Batches.Any(batch => batch.Payload is [byte value] && value == marker) ||
                await replica.LastReceivedAsync(id, DiagnosticSignal.Log, token) != time)
                throw new InvalidOperationException("Replica could not read the new diagnostic batch.");
        }
    }
}
