using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using StackExchange.Redis;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Capacity;

internal static class TransportProbe
{
    public static async Task RunAsync(ushort brokerPort, ushort cachePort)
    {
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(3));
        // Refuse connections on a port reserved by this process. Never stop a running service.
        using Socket unavailable = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int offlinePort = ((IPEndPoint)unavailable.LocalEndPoint!).Port;
        try
        {
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(),
                (database, token) => BrokerAsync(database.ConnectionString, offlinePort, brokerPort, token), stop.Token);
            await CacheAsync(offlinePort, cachePort, stop.Token);
            await TransportRecovery.CacheAsync(cachePort, stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(new { reconciled = true }));
        }
        finally
        {
            SqlTestDatabase.CompleteRun();
        }
    }

    private static async Task BrokerAsync(string connection, int offlinePort, int port, CancellationToken token)
    {
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["RabbitMQ:HostName"] = "127.0.0.1";
        config["RabbitMQ:Port"] = offlinePort.ToString();
        string queue = $"capacity.{Guid.CreateVersion7():N}";
        const string kind = "capacity.test";
        EventTopology topology = new(queue, [new(queue, [kind])]);
        await using RabbitConnection broker = new(config);
        await using RabbitEventPublisher publisher = new(broker, topology);
        EventOutboxHandler handler = new(publisher);
        EventOutbox events = new(new OutboxWriter([handler]));
        OutboxDispatcher dispatcher = new(connection, [handler], NullLogger<OutboxDispatcher>.Instance);
        DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>()
            .UseSqlServer(connection, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using SchedulingDbContext db = new(options);
        await db.Database.MigrateAsync(token);
        const int count = 512;
        string payload = new('x', 512);
        HashSet<Guid> expected = [];
        Stopwatch elapsed = Stopwatch.StartNew();
        await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
        {
            for (int i = 0; i < count; ++i)
            {
                Guid id = Guid.CreateVersion7();
                expected.Add(id);
                await events.WriteAsync(new(id, kind, payload), db, token);
            }
            await transaction.CommitAsync(token);
        }
        double enqueueMs = elapsed.Elapsed.TotalMilliseconds;
        elapsed.Restart();
        await dispatcher.DispatchAsync(token);
        double offlineMs = elapsed.Elapsed.TotalMilliseconds;
        if (await db.Database.SqlQueryRaw<int>("""
            SELECT COUNT(*) AS [Value] FROM scheduling.Outbox
            WHERE State = 0 AND LeaseId IS NULL AND (Attempts = 0 OR (Attempts = 1 AND LastFailureCode = N'transport_unavailable'))
            """).SingleAsync(token) != count ||
            await db.Database.SqlQueryRaw<int>("SELECT SUM(Attempts) AS [Value] FROM scheduling.Outbox").SingleAsync(token) != 1)
            throw new InvalidOperationException("A failed broker connection did not pause the backlog after one attempt.");

        config["RabbitMQ:Port"] = port.ToString();
        elapsed.Restart();
        await dispatcher.DispatchAsync(token);
        double drainMs = elapsed.Elapsed.TotalMilliseconds;
        if (await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE State = 2 AND Payload = N'{{}}'").SingleAsync(token) != count)
            throw new InvalidOperationException("The backlog did not clear within one dispatcher pass.");
        await using IChannel channel = await (await broker.GetAsync(token)).CreateChannelAsync(cancellationToken: token);
        if (await channel.MessageCountAsync(queue, token) != count) throw new InvalidOperationException("Broker count differs.");
        elapsed.Restart();
        while (expected.Count != 0)
        {
            BasicGetResult delivery = await channel.BasicGetAsync(queue, false, token) ?? throw new InvalidOperationException("Empty queue.");
            ServiceEvent item = JsonSerializer.Deserialize<ServiceEvent>(delivery.Body.Span)!;
            if (item.Kind != kind || item.Payload != payload || item.Id.ToString("D") != delivery.BasicProperties.MessageId || !expected.Remove(item.Id))
                throw new InvalidOperationException("Wrong or repeated event.");
            await channel.BasicAckAsync(delivery.DeliveryTag, false, token);
        }
        if (await channel.MessageCountAsync(queue, token) != 0) throw new InvalidOperationException("Pending duplicates.");
        Console.WriteLine(JsonSerializer.Serialize(new { name = "outbox", count, enqueueMs, offlineMs, drainMs, verifyMs = elapsed.Elapsed.TotalMilliseconds }));
        await TransportRecovery.BrokerAsync(db, port, token);
    }

    private static async Task CacheAsync(int offlinePort, int port, CancellationToken token)
    {
        StabilityOptions policy = new() { BatchesPerMinute = 64 };
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using (ConnectionMultiplexer offline = await ConnectionMultiplexer.ConnectAsync(
            $"127.0.0.1:{offlinePort},abortConnect=false,connectRetry=1"))
        {
            DiagnosticBuffer buffer = new(offline, policy);
            Stopwatch timer = Stopwatch.StartNew();
            await buffer.AppendExportAsync([(id, new(DiagnosticSignal.Log, id, new byte[512]))], now, null, token);
            double appendMs = timer.Elapsed.TotalMilliseconds;
            Guid[] ids = Enumerable.Range(0, 250).Select(_ => Guid.CreateVersion7()).ToArray();
            DiagnosticSignal[] signals = [DiagnosticSignal.Log, DiagnosticSignal.Metric, DiagnosticSignal.Trace];
            for (int round = 0; round < 3; ++round)
            {
                timer.Restart();
                DateTimeOffset?[] latest = await Task.WhenAll(ids.SelectMany(key =>
                    signals.Select(signal => buffer.LastReceivedAsync(key, signal, token))));
                if (latest.Any(time => time.HasValue)) throw new InvalidOperationException("Reported a receipt while disconnected.");
                Console.WriteLine(JsonSerializer.Serialize(new { name = "offlineCache", round, appendMs, reads = latest.Length,
                    elapsedMs = timer.Elapsed.TotalMilliseconds }));
            }
        }

        using ConnectionMultiplexer writer = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        using ConnectionMultiplexer reader = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        DiagnosticBuffer source = new(writer, policy);
        DiagnosticBuffer replica = new(reader, policy);
        await source.AppendExportAsync([(id, new(DiagnosticSignal.Log, id, new byte[512]))], now, null, token);
        if ((await replica.ReadMinuteAsync(id, now, token)).Batches.Count != 1)
            throw new InvalidOperationException("Diagnostic warmup failed.");
        foreach (int size in new[] { 1, 16, 64 })
        {
            await Burst.RunAsync($"diagnostics-{size}", 128, 8, async (_, ct) =>
            {
                Guid service = Guid.CreateVersion7();
                (Guid, DiagnosticBatch)[] export = Enumerable.Range(0, size).Select(i =>
                {
                    byte[] bytes = new byte[512];
                    bytes[0] = (byte)i;
                    return (service, new DiagnosticBatch(DiagnosticSignal.Log, Guid.CreateVersion7(), bytes));
                }).ToArray();
                await source.AppendExportAsync(export, now, null, ct);
                DiagnosticMinute minute = await replica.ReadMinuteAsync(service, now, ct);
                if (minute.Incomplete || minute.Batches.Count != size ||
                    await replica.LastReceivedAsync(service, DiagnosticSignal.Log, ct) != DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()))
                    throw new InvalidOperationException("Lost diagnostic reception.");
                Dictionary<Guid, byte[]> copies = minute.Batches.ToDictionary(x => x.InstanceId!.Value, x => x.Payload);
                foreach ((Guid _, DiagnosticBatch batch) in export)
                    if (!copies[batch.InstanceId!.Value].AsSpan().SequenceEqual(batch.Payload))
                        throw new InvalidOperationException("Changed diagnostic payload.");
            }, token);
        }
    }
}
