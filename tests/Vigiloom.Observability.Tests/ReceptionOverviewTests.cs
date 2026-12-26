using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using StackExchange.Redis;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ReceptionOverviewTests(TestContext context)
{
    [TestMethod]
    public async Task DisconnectedCacheSkipsOptionalReadsAndHonorsCancellation()
    {
        using Socket unavailable = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)unavailable.LocalEndPoint!).Port;
        using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(
            $"127.0.0.1:{port},abortConnect=false,connectRetry=1,connectTimeout=500");
        Assert.IsFalse(connection.IsConnected);
        DiagnosticBuffer buffer = new(connection, new());
        Guid service = Guid.CreateVersion7();
        Task<DateTimeOffset?> read = buffer.LastReceivedAsync(service, DiagnosticSignal.Log, context.CancellationToken);
        Assert.IsTrue(read.IsCompletedSuccessfully, "An optional read was queued for a disconnected cache.");
        Assert.IsNull(await read);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            buffer.LastReceivedAsync(service, DiagnosticSignal.Log, new CancellationToken(canceled: true)));
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task LatestPersistedSignalIsGroupedByApplicationAndNotEventTime() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService? first = new(new ServiceCandidate(false, "one", "prod", "One", now), now);
            MonitoredService? second = new(new ServiceCandidate(false, "two", "prod", "Two", now), now);
            MonitoredService third = new(new ServiceCandidate(false, "three", "prod", "Three", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Services.AddRange(first, second, third);
                static LogContext Shared(Guid service) => new() { ServiceId = service, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
                db.LogRecords.AddRange(
                    new LogRecord { ServiceId = first.Id, Context = Shared(first.Id), OccurredAt = now, ReceivedAt = now.AddMinutes(-10), RecordPayload = [] },
                    new LogRecord { ServiceId = second.Id, Context = Shared(second.Id), OccurredAt = now.AddDays(-1), ReceivedAt = now.AddMinutes(-1), RecordPayload = [] },
                    new LogRecord { ServiceId = third.Id, Context = Shared(third.Id), OccurredAt = now, ReceivedAt = now.AddMinutes(-3), RecordPayload = [] });
                await db.SaveChangesAsync(token);
            }
            ReceptionOverview overview = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            ReceptionOverview remote = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options),
                new RemoteLogTimes(new Dictionary<Guid, DateTimeOffset> { [first.Id] = now.AddMinutes(-4), [second.Id] = now }));

            Guid missing = Guid.CreateVersion7();
            IReadOnlyDictionary<Guid, DateTimeOffset?> latest = await remote.LatestByServiceAsync(
                [first.Id, second.Id, third.Id, missing], token);
            Assert.HasCount(3, latest);
            Assert.AreEqual(now.AddMinutes(-4), latest[first.Id]);
            Assert.AreEqual(now, latest[second.Id]);
            Assert.IsNull(latest[third.Id]);
            Assert.IsFalse(latest.ContainsKey(missing));
            Assert.AreEqual(now.AddMinutes(-3), (await overview.LatestByServiceAsync([third.Id], token))[third.Id]);
        }, context.CancellationToken);
    private sealed class RemoteLogTimes(IReadOnlyDictionary<Guid, DateTimeOffset> times) : IReceptionLogTimes
    {
        public Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetAsync(IReadOnlyList<Guid> serviceIds, CancellationToken token) => Task.FromResult(times);
    }

}
