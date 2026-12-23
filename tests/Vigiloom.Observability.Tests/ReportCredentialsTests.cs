using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ReportCredentialsTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task RotationIsAtomicAndScopedToAnActiveApplication() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using ServiceObservabilityDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Guid actor = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = MonitoredService.FromResource(Guid.CreateVersion7(), false, "orders", "prod", "Orders", now);
            MonitoredService self = MonitoredService.FromResource(Guid.CreateVersion7(), true, "internal", "prod", "Internal", now);
            db.Services.AddRange(service, self);
            await db.SaveChangesAsync(token);
            ReportKeyAdministration admin = new(factory, new NoopAuditWriter());
            ReportCredentials keys = new(factory);
            Assert.AreEqual(ReportKeyRotationStatus.NotFound, (await admin.RotateAsync(self.Id, self.Version, actor, token)).Status);
            ReportKeyRotationResult first = await admin.RotateAsync(service.Id, service.Version, actor, token);
            Assert.AreEqual(ReportKeyRotationStatus.Rotated, first.Status);
            Assert.IsNotNull(first.Credential);
            await db.Entry(service).ReloadAsync(token);
            byte[] version = service.Version;
            Assert.AreEqual(service.ReportKeyId, await keys.AuthenticateAsync(first.Credential, token));
            Assert.IsNull(await keys.AuthenticateAsync(first.Credential + "=", token));
            Assert.IsNull(await keys.AuthenticateAsync("vla_" + first.Credential[4..], token));
            ReportKeyAdministration failed = new(factory, new FailingAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.RotateAsync(service.Id, version, actor, token));
            Assert.IsNotNull(await keys.AuthenticateAsync(first.Credential, token));
            ReportKeyRotationResult second = await admin.RotateAsync(service.Id, version, actor, token);
            Assert.IsNull(await keys.AuthenticateAsync(first.Credential, token));
            Assert.IsNotNull(await keys.AuthenticateAsync(second.Credential, token));
            Assert.AreEqual(ReportKeyRotationStatus.Conflict, (await admin.RotateAsync(service.Id, version, actor, token)).Status);
            await db.Entry(service).ReloadAsync(token);
            service.Revoke(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            Assert.IsNull(await keys.AuthenticateAsync(second.Credential, token));
        }, context.CancellationToken);

    private sealed class FailingAudit : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken token) =>
            throw new InvalidOperationException("Injected audit failure.");
    }
}
