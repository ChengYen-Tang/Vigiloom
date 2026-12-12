using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ServiceInstanceTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Resolver_NamespacesSeparateApprovalAndInstances() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService empty = new(new ServiceCandidate(source.Id, "api", "prod", "API", now), now);
            MonitoredService a = new(new ServiceCandidate(source.Id, "api", "prod", "API A", now, "A"), now);
            MonitoredService aSpace = new(new ServiceCandidate(source.Id, "api", "prod", "API A space", now, "A "), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source);
                db.Services.AddRange(empty, a, aSpace);
                await db.SaveChangesAsync(token);
            }
            async Task<InstanceResolution> Resolve(string? ns)
            {
                await using ServiceObservabilityDbContext db = new(options);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                InstanceResolution result = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
                    source.Id, "api", "prod", "same-node", token, ns);
                await tx.CommitAsync(token);
                return result;
            }
            InstanceResolution? one = await Resolve(null);
            InstanceResolution? two = await Resolve("A");
            InstanceResolution? three = await Resolve("A ");
            Assert.AreEqual(empty.Id, one.Service!.ServiceId);
            Assert.AreEqual(a.Id, two.Service!.ServiceId);
            Assert.AreEqual(aSpace.Id, three.Service!.ServiceId);
            Assert.AreNotEqual(one.InstanceId, two.InstanceId);
            Assert.AreNotEqual(two.InstanceId, three.InstanceId);
            Assert.AreEqual(InstanceResolutionStatus.Unauthorized, (await Resolve("B")).Status);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Resolver_PreservesExactIdentityAndHonorsAuthorizationAndRetirement(bool snapshotReads) =>
        Fixtures.ReusableServiceDatabase.ExecuteForReadModeAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            ServiceSource other = new("other", new byte[32], now);
            ServiceCandidate candidate = new(source.Id, "orders", "prod", "Orders", now);
            MonitoredService service = new(candidate, now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.AddRange(source, other);
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }

            async Task<InstanceResolution> Resolve(Guid sourceId, string? externalId, bool commit = true)
            {
                await using ServiceObservabilityDbContext db = new(options);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                InstanceResolution result = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
                    sourceId, "orders", "prod", externalId, token);
                if (commit) await tx.CommitAsync(token);
                return result;
            }

            Assert.AreEqual(InstanceResolutionStatus.Unauthorized, (await Resolve(other.Id, "node")).Status);
            Assert.AreEqual(InstanceResolutionStatus.Unidentified, (await Resolve(source.Id, null)).Status);
            InstanceResolution? first = await Resolve(source.Id, "node");
            Assert.AreEqual(InstanceResolutionStatus.Resolved, first.Status);
            Assert.AreEqual(7, first.InstanceId!.Value.Version);
            Assert.AreEqual(first.InstanceId, (await Resolve(source.Id, "node")).InstanceId);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Services.Add(new MonitoredService(new ServiceCandidate(other.Id, "orders", "prod", "Orders", now), now));
                await db.SaveChangesAsync(token);
                await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => db.Database.ExecuteSqlAsync($"UPDATE [service].[Instances] SET [SourceScopeId] = {other.Id} WHERE [Id] = {first.InstanceId}", token));
            }
            InstanceResolution otherInstance = await Resolve(other.Id, "node");
            Assert.AreEqual(InstanceResolutionStatus.Resolved, otherInstance.Status);
            Assert.AreNotEqual(first.InstanceId, otherInstance.InstanceId);
            InstanceResolution different = await Resolve(source.Id, "Node");
            InstanceResolution trailingSpace = await Resolve(source.Id, "node ");
            InstanceResolution unicode = await Resolve(source.Id, "節點😀");
            InstanceResolution maximum = await Resolve(source.Id, new string('a', 256));
            Assert.AreNotEqual(first.InstanceId, different.InstanceId);
            Assert.AreNotEqual(first.InstanceId, trailingSpace.InstanceId);
            Assert.AreNotEqual(first.InstanceId, unicode.InstanceId);
            Assert.AreEqual(maximum.InstanceId, (await Resolve(source.Id, new string('a', 256))).InstanceId);
            await Assert.ThrowsAsync<ArgumentException>(() => Resolve(source.Id, new string('a', 257)));
            await Assert.ThrowsAsync<ArgumentException>(() => Resolve(source.Id, "\ud800"));
            InstanceResolution rolledBack = await Resolve(source.Id, "rollback", false);
            Assert.AreNotEqual(rolledBack.InstanceId, (await Resolve(source.Id, "rollback")).InstanceId);

            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[Instances] SET [RetiredAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') WHERE [Id] = {first.InstanceId}", token);
                Assert.AreEqual("node ", await db.Instances.Where(x => x.Id == trailingSpace.InstanceId).Select(x => x.ExternalInstanceId).SingleAsync(token));
            }
            Assert.AreEqual(InstanceResolutionStatus.Retired, (await Resolve(source.Id, "node")).Status);
            await using (ServiceObservabilityDbContext db = new(options))
                Assert.AreEqual(7, await db.Instances.CountAsync(token));
        }, snapshotReads, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Resolver_ConcurrentFirstReportsCreateOneInstance() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source);
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            async Task<InstanceResolution> Resolve()
            {
                await using ServiceObservabilityDbContext db = new(options);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                InstanceResolution result = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", "node", token);
                await tx.CommitAsync(token);
                return result;
            }
            InstanceResolution[]? results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Resolve()));
            string statuses = string.Join(", ", results.Select(x => x.Status));
            Assert.IsTrue(results.All(x => x.Status is InstanceResolutionStatus.Resolved or InstanceResolutionStatus.Busy), statuses);
            Assert.Contains(x => x.Status == InstanceResolutionStatus.Resolved, results, statuses);
            for (int i = 0; i < results.Length; i++)
            {
                // Busy is the bounded-lock contract; retry in a new transaction after the concurrent calls finish.
                for (int attempt = 0; results[i].Status == InstanceResolutionStatus.Busy && attempt < 3; attempt++)
                    results[i] = await Resolve();
            }
            Assert.IsTrue(results.All(x => x.Status == InstanceResolutionStatus.Resolved),
                string.Join(", ", results.Select(x => x.Status)));
            Assert.IsTrue(results.All(x => x.InstanceId is not null));
            Assert.HasCount(1, results.Select(x => x.InstanceId).Distinct().ToArray());
            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(1, await check.Instances.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Resolver_ConcurrentAdmissionRespectsCapacityAndStillResolvesExisting() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source);
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
                await db.Database.OpenConnectionAsync(token);
                await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
                // The fixture builds only locally generated GUID and integer literals.
                IEnumerable<string> values = Enumerable.Range(0, 999).Select(i => $"('{Guid.CreateVersion7():D}', '{service.Id:D}', '{source.Id:D}', N'node-{i}', TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'), TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'))");
                command.CommandText = "INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES " + string.Join(',', values);
                await command.ExecuteNonQueryAsync(token);
            }
            async Task<InstanceResolution> Resolve(string id)
            {
                await using ServiceObservabilityDbContext db = new(options);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                InstanceResolution result = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", id, token);
                await tx.CommitAsync(token);
                return result;
            }
            InstanceResolution[] results = await Task.WhenAll(Resolve("last-a"), Resolve("last-b"));
            Assert.ContainsSingle(x => x.Status == InstanceResolutionStatus.Resolved, results);
            Assert.ContainsSingle(x => x.Status == InstanceResolutionStatus.CapacityReached, results);
            Assert.AreEqual(InstanceResolutionStatus.Resolved, (await Resolve("node-0")).Status);
            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(1000, await check.Instances.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Resolver_ConcurrentDifferentServicesShareTheGlobalLimit() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService first = new(new ServiceCandidate(source.Id, "first", "prod", "First", now), now);
            MonitoredService second = new(new ServiceCandidate(source.Id, "second", "prod", "Second", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source);
                db.Services.AddRange(first, second);
                db.InstancePolicies.Add(new InstancePolicy { PerService = 10, Total = 1, CreatedAt = now, UpdatedAt = now });
                await db.SaveChangesAsync(token);
            }
            async Task<InstanceResolution> Resolve(string key)
            {
                await using ServiceObservabilityDbContext db = new(options);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                InstanceResolution result = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
                    source.Id, key, "prod", "node", token);
                await tx.CommitAsync(token);
                return result;
            }
            InstanceResolution[] results = await Task.WhenAll(Resolve("first"), Resolve("second"));
            Assert.ContainsSingle(x => x.Status == InstanceResolutionStatus.Resolved, results);
            Assert.ContainsSingle(x => x.Status == InstanceResolutionStatus.CapacityReached, results);
            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(1, await check.Instances.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task BatchRecountsAtCapacityWhenAnotherServiceDeletesAnInstance() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService first = new(new ServiceCandidate(source.Id, "first", "prod", "First", now), now);
            MonitoredService second = new(new ServiceCandidate(source.Id, "second", "prod", "Second", now), now);
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                setup.Sources.Add(source);
                setup.Services.AddRange(first, second);
                setup.InstancePolicies.Add(new InstancePolicy { PerService = 10, Total = 2, CreatedAt = now, UpdatedAt = now });
                await setup.SaveChangesAsync(token);
                await using IDbContextTransaction create = await setup.Database.BeginTransactionAsync(token);
                InstanceResolution initial = await ServiceInstanceResolver.ResolveAsync(setup.Database.GetDbConnection(), create.GetDbTransaction(),
                    source.Id, "second", "prod", "original", token);
                Assert.AreEqual(InstanceResolutionStatus.Resolved, initial.Status);
                await create.CommitAsync(token);
            }

            await using ServiceObservabilityDbContext db = new(options);
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            ServiceKey key = new("first", "prod", "");
            BatchAuthorizationResult authorization = await BatchAuthorization.LockAsync(db, transaction, source.Id, [key], token, source.Version);
            Assert.IsNotNull(authorization.Instances);
            BatchInstances batch = authorization.Instances;
            Assert.AreEqual(InstanceResolutionStatus.Resolved, (await batch.ResolveAsync(key, "one", token)).Status);

            await using (ServiceObservabilityDbContext deleting = new(options))
            await using (IDbContextTransaction deletion = await deleting.Database.BeginTransactionAsync(token))
            {
                string firstLock = $"Vigiloom.ServiceInstances.{first.Id:D}";
                int canLockFirst = await deleting.Database.SqlQuery<int>($"""
                    SELECT APPLOCK_TEST(N'public', {firstLock}, 'Exclusive', 'Transaction') AS [Value]
                    """).SingleAsync(token);
                Assert.AreEqual(0, canLockFirst);
                Assert.IsTrue(await ServiceInstanceResolver.LockServiceAsync(deleting.Database.GetDbConnection(), deletion.GetDbTransaction(), second.Id, token));
                Assert.AreEqual(1, await deleting.Instances.Where(instance => instance.ServiceId == second.Id).ExecuteDeleteAsync(token));
                await deletion.CommitAsync(token);
            }
            Assert.AreEqual(InstanceResolutionStatus.Resolved, (await batch.ResolveAsync(key, "two", token)).Status);
            Assert.AreEqual(InstanceResolutionStatus.CapacityReached, (await batch.ResolveAsync(key, "three", token)).Status);
            await transaction.CommitAsync(token);

            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(2, await check.Instances.CountAsync(token));
        }, context.CancellationToken);
}
