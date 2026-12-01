using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class MetricRollupStorageTests(TestContext context)
{
    [TestMethod]
    public void Encode_CompressesOnlyWhenSmallerAndPreservesPayload()
    {
        var raw = Enumerable.Repeat((byte)42, 2048).ToArray();
        var stored = MetricRollupStorage.Encode(raw);
        Assert.AreEqual(MetricRollupStorage.CompressedVersion, stored.Version);
        Assert.AreEqual(raw.Length, stored.OriginalLength);
        Assert.IsLessThan(raw.Length, stored.Payload.Length);
        CollectionAssert.AreEqual(raw, MetricRollupStorage.Decode(stored.Version, stored.Payload, stored.OriginalLength));

        var small = new byte[] { 1, 2, 3 };
        var unchanged = MetricRollupStorage.Encode(small);
        Assert.AreSame(small, unchanged.Payload);
        Assert.AreEqual(MetricRollupEncoding.Version, unchanged.Version);
        Assert.IsNull(unchanged.OriginalLength);
        var random = new byte[2048];
        new Random(12345).NextBytes(random);
        var incompressible = MetricRollupStorage.Encode(random);
        Assert.AreSame(random, incompressible.Payload);
        Assert.AreEqual(MetricRollupEncoding.Version, incompressible.Version);
    }

    [TestMethod]
    public void Decode_PreservesOriginalAndRejectsInvalidCompressedLength()
    {
        var raw = Enumerable.Repeat((byte)42, 2048).ToArray();
        var compressed = Compress(raw);
        CollectionAssert.AreEqual(raw, MetricRollupStorage.Decode(1, raw, null));
        CollectionAssert.AreEqual(raw, MetricRollupStorage.Decode(2, compressed, raw.Length));
        Assert.ThrowsExactly<InvalidDataException>(() => MetricRollupStorage.Decode(2, compressed, raw.Length - 1));
        Assert.ThrowsExactly<InvalidDataException>(() => MetricRollupStorage.Decode(2, compressed, raw.Length + 1));
        Assert.ThrowsExactly<InvalidDataException>(() => MetricRollupStorage.Decode(2, compressed, null));
        Assert.ThrowsExactly<InvalidDataException>(() => MetricRollupStorage.Decode(2, compressed, 16 * 1024 * 1024 + 1));
        Assert.ThrowsExactly<InvalidDataException>(() => MetricRollupStorage.Decode(2, compressed[..^5], raw.Length));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task History_ReadsMixedStorageAndDowngradeRestoresOriginalPayload() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-5);
            var source = new ServiceSource("storage", new byte[32], now);
            var service = new MonitoredService(new ServiceCandidate(source.Id, "storage", "prod", "Storage", now), start);
            var window = new MetricRollupWindow { ServiceId = service.Id, WindowStart = start, InputRevision = 1,
                ProjectedRevision = 1, ProjectionVersion = 2, ProjectedAt = now, IsComplete = true, RawPruned = true };
            var raw = Enumerable.Repeat((byte)42, 2048).ToArray();
            var encoded = MetricRollupStorage.Encode(raw);
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                db.Sources.Add(source); db.Services.Add(service); db.MetricRollupWindows.Add(window);
                await db.SaveChangesAsync(token);
                db.MetricRollupSeries.AddRange(
                    Series(window.RowId, service.Id, 0, 1, raw, null),
                    Series(window.RowId, service.Id, 1, encoded.Version, encoded.Payload, encoded.OriginalLength),
                    Series(window.RowId, service.Id, 2, 2, [1, 2], null));
                await db.SaveChangesAsync(token);
            }
            var history = new TelemetryHistory(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            var tokenString = Convert.ToBase64String(window.Version);
            var page = await history.MetricSeriesAsync(service.Id, start, tokenString, 1, null, token);
            Assert.IsNotNull(page.Page);
            Assert.HasCount(3, page.Page.Items);
            Assert.AreEqual(1, page.Page.Items[1].ResultVersion);
            Assert.AreEqual(raw.Length, page.Page.Items[1].PayloadBytes);
            CollectionAssert.AreEqual(raw, (await history.MetricPayloadAsync(service.Id, start, tokenString, 1, 0, null, token)).Payload);
            CollectionAssert.AreEqual(raw, (await history.MetricPayloadAsync(service.Id, start, tokenString, 1, 1, null, token)).Payload);
            Assert.AreEqual(MetricRollupReadStatus.UnsupportedVersion,
                (await history.MetricPayloadAsync(service.Id, start, tokenString, 1, 2, null, token)).Status);
            await using (var corrupt = new ServiceObservabilityDbContext(options))
            {
                corrupt.MetricRollupSeries.Add(Series(window.RowId, service.Id, 3, 2, [1, 2], raw.Length));
                await corrupt.SaveChangesAsync(token);
                using var gate = new MetricRollupPayloadGate();
                var response = await TelemetryHistoryEndpoints.SendMetricPayloadAsync(new DefaultHttpContext(), service.Id,
                    start, tokenString, history, gate, token, 1, 3, null);
                Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, Assert.IsInstanceOfType<IStatusCodeHttpResult>(response).StatusCode);
                await corrupt.MetricRollupSeries.Where(x => x.WindowRowId == window.RowId && x.CollisionOrdinal == 3).ExecuteDeleteAsync(token);
            }
            await using var downgrade = new ServiceObservabilityDbContext(options);
            var previous = (await downgrade.Database.GetAppliedMigrationsAsync(token)).Single(x => x.EndsWith("_CompressTelemetryContexts", StringComparison.Ordinal));
            var migrator = downgrade.GetService<IMigrator>();
            await migrator.MigrateAsync(previous, token);
            var restored = await downgrade.Database.SqlQueryRaw<byte[]>("SELECT [ResultPayload] AS [Value] FROM [service].[MetricRollupSeries] WHERE [ResultVersion] = 1 AND [CollisionOrdinal] = 1").SingleAsync(token);
            CollectionAssert.AreEqual(raw, restored);
            await migrator.MigrateAsync(null, token);
        }, context.CancellationToken);

    private static MetricRollupSeries Series(long window, Guid service, int ordinal, int version, byte[] payload, int? originalLength) => new()
    {
        WindowRowId = window, ServiceId = service, IdentityHash = new byte[32], IdentityBytes = [1], CollisionOrdinal = ordinal,
        Mode = MetricRollupMode.GaugeSnapshot, ResultVersion = version, InputCount = 1, ResultPayload = payload,
        UncompressedPayloadBytes = originalLength
    };

    private static byte[] Compress(byte[] payload)
    {
        using var result = new MemoryStream();
        using (var gzip = new GZipStream(result, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(payload);
        return result.ToArray();
    }
}
