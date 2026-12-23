using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Telemetry;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ReceptionRejectionPersistenceTests(TestContext context)
{
    [TestMethod]
    public Task FlushPersistsCountsAndAuthenticatedSourceExample() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);

                await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            using ReceptionRejectionDiagnostics diagnostics = new(() => factory, NullLogger<ReceptionRejectionDiagnostics>.Instance);
            diagnostics.Record(ReceptionRejectionKind.CredentialRejected, ReceptionIngress.Otlp);
            diagnostics.Record(ReceptionRejectionKind.ServiceNotAuthorized, ReceptionIngress.Discovery);
            diagnostics.Record(ReceptionRejectionKind.ServiceNotAuthorized, ReceptionIngress.Otlp);
            await diagnostics.FlushAsync(token);
            IReadOnlyList<Contracts.Services.ReceptionRejectionCount> rows = await new ReceptionRejectionReader(factory).ListAsync(token);
            Contracts.Services.ReceptionRejectionCount credential = rows.Single(item => item.Kind == (byte)ReceptionRejectionKind.CredentialRejected);
            Assert.AreEqual(1L, credential.Count);
            Contracts.Services.ReceptionRejectionCount authorization = rows.Single(item => item.Kind == (byte)ReceptionRejectionKind.ServiceNotAuthorized);
            Assert.AreEqual(2L, authorization.Count);
            Assert.AreEqual((byte)ReceptionIngress.Otlp, authorization.ExampleIngress);
            Assert.IsNotNull(authorization.FirstRecordedAt);
            Assert.IsNotNull(authorization.LastRecordedAt);
        }, context.CancellationToken);
}
