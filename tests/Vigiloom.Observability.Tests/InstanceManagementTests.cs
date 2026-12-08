using System.Data.Common;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InstanceManagementTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Migration_RefusesToDiscardArchivedServiceState() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            service.Archive(now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
                Microsoft.Data.SqlClient.SqlException error = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => db.GetService<IMigrator>().MigrateAsync("20261114003446_ServicePublicationPeriod", token));
                Assert.AreEqual(51000, error.Number);
                Assert.Contains("Cannot roll back service archive", error.Message);
            }
            await using ServiceObservabilityDbContext check = new(options);
            Assert.IsNotNull(await check.Database.SqlQuery<DateTimeOffset?>($"SELECT [ArchivedAt] AS [Value] FROM [service].[Services] WHERE [Id] = {service.Id}").SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ServiceArchive_InFlightReceptionCannotPassCommit(bool snapshot) =>
        Fixtures.ReusableServiceDatabase.ExecuteForReadModeAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            Factory factory = new(options);
            ManagedServiceSummary? current = await new ServiceInstanceAdministration(factory, new OperationAuditWriter()).GetServiceAsync(service.Id, token);
            Assert.IsNotNull(current);
            BlockingAudit barrier = new();
            using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using ServiceObservabilityDbContext receiver = new(options);
            await using IDbContextTransaction tx = await receiver.Database.BeginTransactionAsync(token);
            Task<ServiceReceptionBinding?>? receive = null;
            Task<ServiceCollectionStatus> archive = new ServiceCollectionAdministration(factory, barrier).SetArchivedAsync(service.Id, current.Version, true, Guid.CreateVersion7(), cancel.Token);
            try
            {
                await barrier.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                receive = ServiceReceptionAuthorization.LockAsync(receiver.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", cancel.Token);
                Assert.AreNotSame(receive, await Task.WhenAny(receive, Task.Delay(200, token)));
                barrier.Release.TrySetResult();
                Assert.AreEqual(ServiceCollectionStatus.Updated, await archive.WaitAsync(TimeSpan.FromSeconds(10), token));
                Assert.IsNull(await receive.WaitAsync(TimeSpan.FromSeconds(10), token));
            }
            finally
            {
                barrier.Release.TrySetResult();
                try { cancel.Cancel(); } catch (AggregateException) { /* Observe the operations before releasing the fixture. */ }
                try { await archive; } catch (Exception) { /* Preserve the original test failure. */ }
                if (receive is not null) try { await receive; } catch (Exception) { /* Observe the operation before disposing its transaction. */ }
            }
        }, snapshot, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ServiceArchive_RevokesPublicationAndReceptionAtomicallyAndRestoresPrivate() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-1);
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            service.SetPublication(true, Vigiloom.Contracts.Publishing.PublicationPolicy.BaselineVersion, now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            Factory factory = new(options);
            Guid actor = Guid.CreateVersion7();
            ServiceInstanceAdministration list = new(factory, new OperationAuditWriter());
            ManagedServiceSummary? initial = await list.GetServiceAsync(service.Id, token);
            Assert.IsNotNull(initial);
            ServiceCollectionAdministration failing = new(factory, new FailAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SetArchivedAsync(service.Id, initial.Version, true, actor, token));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                MonitoredService unchanged = await db.Services.SingleAsync(x => x.Id == service.Id, token);
                Assert.IsTrue(unchanged.IsPublic);
                Assert.IsNull(unchanged.ArchivedAt);
                Assert.IsNull(unchanged.RevokedAt);
            }
            ServiceCollectionAdministration admin = new(factory, new OperationAuditWriter());
            Assert.AreEqual(ServiceCollectionStatus.Updated, await admin.SetArchivedAsync(service.Id, initial.Version, true, actor, token));
            ManagedServiceSummary? archived = await list.GetServiceAsync(service.Id, token);
            Assert.IsNotNull(archived);
            Assert.IsNotNull(archived.ArchivedAt);
            Assert.IsNotNull(archived.StoppedAt);
            await using (ServiceObservabilityDbContext db = new(options))
                await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [service].[Services] SET [RevokedAt] = NULL WHERE [Id] = {service.Id}", token));
            Assert.AreEqual(ServiceCollectionStatus.Conflict, await admin.SetStoppedAsync(service.Id, archived.Version, false, actor, token));
            Assert.AreEqual(ServiceCollectionStatus.Conflict, await admin.SetArchivedAsync(service.Id, initial.Version, false, actor, token));
            await using (ServiceObservabilityDbContext db = new(options))
            await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
            {
                MonitoredService stored = await db.Services.SingleAsync(x => x.Id == service.Id, token);
                Assert.IsFalse(stored.IsPublic);
                Assert.IsNull(stored.PublicSince);
                Assert.IsNull(await ServiceReceptionAuthorization.LockAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", token));
            }
            Assert.AreEqual(ServiceCollectionStatus.Updated, await admin.SetArchivedAsync(service.Id, archived.Version, false, actor, token));
            ManagedServiceSummary? restored = await list.GetServiceAsync(service.Id, token);
            Assert.IsNotNull(restored);
            Assert.IsNull(restored.ArchivedAt);
            Assert.IsNotNull(restored.StoppedAt);
            await using (ServiceObservabilityDbContext db = new(options))
                Assert.IsFalse((await db.Services.SingleAsync(x => x.Id == service.Id, token)).IsPublic);
            Assert.AreEqual(ServiceCollectionStatus.Updated, await admin.SetStoppedAsync(service.Id, restored.Version, false, actor, token));
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            IReadOnlyList<OperationAuditEntry> entries = (await new OperationAuditQueryService(new OperationsFactory(operations))
                .QueryServiceCollectionsAsync(new(now.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1)), token)).Items;
            Assert.HasCount(3, entries);
            Assert.IsTrue(entries.Any(x => x.ResourceId == service.Id && x.ServiceCollection?.Action == ServiceCollectionAction.Archived));
            Assert.IsTrue(entries.Any(x => x.ResourceId == service.Id && x.ServiceCollection?.Action == ServiceCollectionAction.Restored));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Migration_ServiceNamespacePreservesExistingIdentityAndRejectsUnsafeRollback() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            Guid service = Guid.CreateVersion7();
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261104014140_ServiceCollectionVersion", token);
                // Seed the historical schema explicitly; the current EF model has newer columns.
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Sources] ([Id],[Name],[Verifier],[CreatedAt],[UpdatedAt]) VALUES ({source.Id},{source.Name},{source.Verifier},{now},{now})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Services] ([Id],[SourceId],[ServiceKey],[Environment],[DisplayName],[ApprovedAt],[CreatedAt],[UpdatedAt],[IsPublic]) VALUES ({service},{source.Id},{"api"},{"prod"},{"API"},{now},{now},{now},{false})", token);
                await db.Database.MigrateAsync(token);
            }
            await using (ServiceObservabilityDbContext db = new(options))
            {
                MonitoredService existing = await db.Services.AsNoTracking().SingleAsync(token);
                Assert.AreEqual(service, existing.Id);
                Assert.AreEqual("", existing.ServiceNamespace);
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [service].[Services] SET [ServiceNamespace] = {" "} WHERE [Id] = {service}", token);
                await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => db.GetService<IMigrator>().MigrateAsync("20261104014140_ServiceCollectionVersion", token));
            }
            await using ServiceObservabilityDbContext check = new(options);
            // A later migration may already have been reverted before the guarded downgrade
            // fails, so select only columns present at the tested historical boundary.
            var saved = await check.Services.AsNoTracking().Select(x => new { x.Id, x.ServiceNamespace }).SingleAsync(token);
            Assert.AreEqual(service, saved.Id);
            Assert.AreEqual(" ", saved.ServiceNamespace);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ServiceCollection_StopAndResumeFenceReceptionAndAudit() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-1);
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            MonitoredService other = new(new ServiceCandidate(source.Id, "billing", "prod", "Billing", now), now);
            HealthTarget target = new(service.Id, null, "http://127.0.0.1/health", 30, 5, 3, 2, now);
            target.SetEnabled(true, now);
            HealthSchedule schedule = new(target.Id, true, now);
            DateTimeOffset evidence = DateTimeOffset.UtcNow.AddSeconds(-2);
            schedule.SetEvaluation(1, evidence, 1, 2, evidence, evidence);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.AddRange(service, other);
                db.HealthTargets.Add(target); db.HealthSchedules.Add(schedule);
                db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 1, 1, evidence));
                await db.SaveChangesAsync(token);
            }
            Factory factory = new(options); Guid actor = Guid.CreateVersion7();
            ServiceCollectionAdministration admin = new(factory, new OperationAuditWriter());
            ServiceInstanceAdministration list = new(factory, new OperationAuditWriter());
            ManagedServiceSummary initial = (await list.ListServicesAsync(1, token)).Single(x => x.Id == service.Id);
            ServiceCollectionAdministration failing = new(factory, new FailAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SetStoppedAsync(service.Id, initial.Version, true, actor, token));
            Assert.IsNull((await list.ListServicesAsync(1, token)).Single(x => x.Id == service.Id).StoppedAt);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                Assert.AreEqual((byte)1, (await db.HealthSchedules.SingleAsync(token)).State);
                Assert.IsNull((await db.HealthStateIntervals.SingleAsync(token)).EndedAt);
            }
            Assert.AreEqual(ServiceCollectionStatus.Updated, await admin.SetStoppedAsync(service.Id, initial.Version, true, actor, token));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                HealthStateInterval[] intervals = await db.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
                Assert.HasCount(2, intervals);
                Assert.AreEqual(intervals[0].EndedAt, intervals[1].StartedAt);
                Assert.AreEqual((byte)0, (await db.HealthSchedules.SingleAsync(token)).State);
            }
            Assert.AreEqual(ServiceCollectionStatus.Conflict, await admin.SetStoppedAsync(service.Id, initial.Version, false, actor, token));
            await using (ServiceObservabilityDbContext db = new(options))
            await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
            {
                Assert.IsNull(await ServiceReceptionAuthorization.LockAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", token));
                Assert.IsNotNull(await ServiceReceptionAuthorization.LockAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "billing", "prod", token));
            }
            ManagedServiceSummary? stopped = (await list.ListServicesAsync(1, token)).Single(x => x.Id == service.Id);
            Assert.AreEqual(ServiceCollectionStatus.Updated, await admin.SetStoppedAsync(service.Id, stopped.Version, false, actor, token));
            await using (ServiceObservabilityDbContext db = new(options))
            await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
            {
                ServiceReceptionBinding? binding = await ServiceReceptionAuthorization.LockAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", token);
                Assert.IsNotNull(binding); Assert.IsGreaterThan(now, binding.ApprovedAt);
            }
            ManagedServiceSummary active = (await list.ListServicesAsync(1, token)).Single(x => x.Id == service.Id);
            Assert.AreEqual(ServiceCollectionStatus.Updated, await admin.SetStoppedAsync(service.Id, active.Version, true, actor, token));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                ServiceSource storedSource = await db.Sources.SingleAsync(x => x.Id == source.Id, token);
                storedSource.Revoke(DateTimeOffset.UtcNow); await db.SaveChangesAsync(token);
            }
            stopped = (await list.ListServicesAsync(1, token)).Single(x => x.Id == service.Id);
            Assert.AreEqual(ServiceCollectionStatus.SourceUnavailable, await admin.SetStoppedAsync(service.Id, stopped.Version, false, actor, token));
            OperationAuditQueryService audit = new(new OperationsFactory(operations));
            Assert.HasCount(3, (await audit.QueryServiceCollectionsAsync(new(now.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1)), token)).Items);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Migration_AddsVersionsWithoutLosingExistingInstances() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            Guid id = Guid.CreateVersion7();
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261104010918_ServiceInstances", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Sources] ([Id],[Name],[Verifier],[CreatedAt],[UpdatedAt]) VALUES ({source.Id},{source.Name},{source.Verifier},{now},{now})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Services] ([Id],[SourceId],[ServiceKey],[Environment],[DisplayName],[ApprovedAt],[CreatedAt],[UpdatedAt],[IsPublic]) VALUES ({service.Id},{source.Id},{"orders"},{"prod"},{"Orders"},{now},{now},{now},{false})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES ({id},{service.Id},{source.Id},{"node"},{now},{now})", token);
                await db.Database.MigrateAsync(token);
            }
            await using ServiceObservabilityDbContext verify = new(options);
            ServiceInstance existing = await verify.Instances.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(id, existing.Id);
            Assert.AreEqual("node", existing.ExternalInstanceId);
            Assert.HasCount(8, existing.Version);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ConcurrentRetirementRevocationAndReception_CompleteWithoutDeadlock(bool snapshot) =>
        Fixtures.ReusableServiceDatabase.ExecuteForReadModeAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            Guid instanceId;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                InstanceResolution? resolved = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", "node", token);
                instanceId = resolved.InstanceId!.Value;
                await tx.CommitAsync(token);
                HealthTarget target = new(service.Id, instanceId, "http://127.0.0.1/health", 30, 5, 3, 2, now);
                target.SetEnabled(true, now);
                db.HealthTargets.Add(target); db.HealthSchedules.Add(new HealthSchedule(target.Id, true, now));
                db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 0, 0, now));
                await db.SaveChangesAsync(token);
            }
            Factory factory = new(options);
            Guid actor = Guid.CreateVersion7();
            BlockingAudit barrier = new();
            ServiceInstanceAdministration admin = new(factory, barrier);
            ServiceInstanceSummary item = (await admin.ListAsync(service.Id, 1, token)).Single();
            using CancellationTokenSource concurrency = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using ServiceObservabilityDbContext receiving = new(options);
            await using IDbContextTransaction receiveTx = await receiving.Database.BeginTransactionAsync(token);
            Assert.IsNotNull(await ServiceReceptionAuthorization.LockAsync(receiving.Database.GetDbConnection(), receiveTx.GetDbTransaction(), source.Id, "orders", "prod", token));
            Task<InstanceChangeStatus> retirement = admin.SetRetiredAsync(instanceId, item.Version, true, actor, concurrency.Token);
            Task? reception = null;
            Task? revoke = null;
            bool committed = false;
            Exception? failure = null;
            try
            {
                await barrier.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                Task<InstanceResolution> resolveTask = ServiceInstanceResolver.ResolveAsync(receiving.Database.GetDbConnection(), receiveTx.GetDbTransaction(), source.Id, "orders", "prod", "node", concurrency.Token);
                reception = resolveTask;
                Task<bool> revokeTask = new SourceAdministration(factory, new OperationAuditWriter()).RevokeAsync(source.Id, actor, concurrency.Token);
                revoke = revokeTask;
                barrier.Release.TrySetResult();
                Assert.AreEqual(InstanceChangeStatus.Updated, await retirement.WaitAsync(TimeSpan.FromSeconds(10), token));
                _ = await resolveTask.WaitAsync(TimeSpan.FromSeconds(10), token);
                await receiveTx.CommitAsync(token);
                committed = true;
                Assert.IsTrue(await revokeTask.WaitAsync(TimeSpan.FromSeconds(10), token));
            }
            catch (Exception ex) { failure = ex; throw; }
            finally
            {
                barrier.Release.TrySetResult();
                concurrency.Cancel();
                if (reception is not null) try { await reception; } catch (Exception) { /* Preserve the test failure. */ }
                try
                {
                    if (!committed) await receiveTx.RollbackAsync(CancellationToken.None);
                }
                catch (Exception ex) when (failure is not null) { failure.Data["RollbackError"] = ex; }
                finally
                {
                    try { await Task.WhenAll(new[] { retirement, reception, revoke }.OfType<Task>()); }
                    catch (Exception) { /* Operations have been observed; preserve the original failure. */ }
                }
            }
        }, snapshot, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Management_PolicyAndRetirementAreVersionedAndAuditedAtomically() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source);
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            Factory factory = new(options);
            Guid actor = Guid.CreateVersion7();
            InstancePolicyAdministration failingPolicy = new(factory, TimeProvider.System, new FailAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failingPolicy.UpdateAsync(new(2, 5, ""), actor, token));
            InstancePolicyAdministration policies = new(factory, TimeProvider.System, new OperationAuditWriter());
            InstancePolicySnapshot initial = await policies.GetAsync(token);
            Assert.AreEqual(1000, initial.PerService);
            InstancePolicySnapshot? saved = await policies.UpdateAsync(new(2, 5, initial.Version), actor, token);
            Assert.IsNotNull(saved);
            Assert.IsNull(await policies.UpdateAsync(new(3, 6, initial.Version), actor, token));
            Assert.AreEqual(2, (await policies.GetAsync(token)).PerService);

            Guid instanceId;
            await using (ServiceObservabilityDbContext db = new(options))
            await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
            {
                InstanceResolution? resolved = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", "node", token);
                Assert.AreEqual(InstanceResolutionStatus.Resolved, resolved.Status);
                instanceId = resolved.InstanceId!.Value;
                await tx.CommitAsync(token);
            }
            ServiceInstanceAdministration admin = new(factory, new OperationAuditWriter());
            ServiceInstanceSummary item = (await admin.ListAsync(service.Id, 1, token)).Single();
            ServiceInstanceAdministration failing = new(factory, new FailAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SetRetiredAsync(instanceId, item.Version, true, actor, token));
            Assert.IsNull((await admin.ListAsync(service.Id, 1, token)).Single().RetiredAt);
            Assert.AreEqual(InstanceChangeStatus.Updated, await admin.SetRetiredAsync(instanceId, item.Version, true, actor, token));
            Assert.AreEqual(InstanceChangeStatus.Conflict, await admin.SetRetiredAsync(instanceId, item.Version, false, actor, token));
            ServiceInstanceSummary retired = (await admin.ListAsync(service.Id, 1, token)).Single();
            Assert.IsNotNull(retired.RetiredAt);
            Assert.AreEqual(InstanceChangeStatus.Updated, await admin.SetRetiredAsync(instanceId, retired.Version, false, actor, token));
            await using (ServiceObservabilityDbContext db = new(options))
            await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
            {
                InstanceResolution resolved = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Id, "orders", "prod", "node", token);
                Assert.AreEqual(instanceId, resolved.InstanceId);
            }
            OperationAuditQueryService audit = new(new OperationsFactory(operations));
            OperationAuditQuery query = new(now.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.HasCount(1, (await audit.QueryInstancePoliciesAsync(query, token)).Items);
            Assert.HasCount(2, (await audit.QueryServiceInstancesAsync(query, token)).Items);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task DeleteInstance_RemovesItsHistoryAndKeepsSharedEvidenceAndAudit() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now);
            await using ServiceObservabilityDbContext db = new(options);
            db.Sources.Add(source);
            db.Services.Add(service);
            await db.SaveChangesAsync(token);
            async Task<Guid> RegisterAsync(string name)
            {
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                InstanceResolution? result = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
                    source.Id, "orders", "prod", name, token);
                await tx.CommitAsync(token);
                return result.InstanceId!.Value;
            }
            Guid remove = await RegisterAsync("old");
            Guid keep = await RegisterAsync("live");
            HealthTarget target = new(service.Id, remove, "http://old/health", 30, 5, 3, 2, now);
            db.HealthTargets.Add(target);
            db.HealthSchedules.Add(new HealthSchedule(target.Id, true, now));
            db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 0, 0, now));
            TraceContext shared = Context();
            TraceContext exclusive = Context();
            db.TraceSpans.AddRange(Span(remove, exclusive), Span(remove, shared), Span(keep, shared));
            MetricRollupWindow window = new()
            {
                ServiceId = service.Id, WindowStart = DateTimeOffset.UnixEpoch, ProjectedAt = now,
                InputRevision = 1, ProjectedRevision = 1, ProjectionVersion = 2, IsComplete = true, RawPruned = true
            };
            db.MetricRollupWindows.Add(window);
            await db.SaveChangesAsync(token);
            db.MetricRollupSeries.AddRange(Series(remove, 1), Series(keep, 2));
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
            string version = Convert.ToBase64String(await db.Instances.Where(x => x.Id == remove).Select(x => x.Version).SingleAsync(token));
            Guid actor = Guid.CreateVersion7();
            async Task<InstanceChangeStatus> DeleteAsync(string expected, IOperationAuditWriter<OperationAudit> writer)
            {
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                (InstanceChangeStatus result, _) = await ServiceInstanceDeletion.ApplyAsync(db, service.Id, remove, expected, actor, writer, token);
                await tx.CommitAsync(token);
                return result;
            }
            Assert.AreEqual(InstanceChangeStatus.Conflict, await DeleteAsync(Convert.ToBase64String(new byte[8]), new OperationAuditWriter()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => DeleteAsync(version, new FailAudit()));
            Assert.AreEqual(3, await db.TraceSpans.CountAsync(token));
            Assert.AreEqual(InstanceChangeStatus.Updated, await DeleteAsync(version, new OperationAuditWriter()));
            Assert.AreEqual(keep, await db.Instances.Select(x => x.Id).SingleAsync(token));
            Assert.AreEqual(keep, await db.TraceSpans.Select(x => x.InstanceId).SingleAsync(token));
            Assert.AreEqual(shared.RowId, await db.TraceContexts.Select(x => x.RowId).SingleAsync(token));
            Assert.AreEqual(keep, await db.MetricRollupSeries.Select(x => x.InstanceId).SingleAsync(token));
            MetricRollupWindow remainingWindow = await db.MetricRollupWindows.AsNoTracking().SingleAsync(token);
            Assert.IsTrue(remainingWindow.RawPruned);
            Assert.AreEqual(remainingWindow.InputRevision, remainingWindow.ProjectedRevision);
            Assert.IsFalse(window.Version.SequenceEqual(remainingWindow.Version));
            Assert.IsFalse(await db.HealthTargets.AnyAsync(token));
            DbContextOptions<OperationsDbContext> ops = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString).Options;
            OperationAuditPage entries = await new OperationAuditQueryService(new OperationsFactory(ops)).QueryServiceInstancesAsync(
                new(now.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1)), token);
            OperationAuditEntry audit = entries.Items.Single();
            Assert.AreEqual(actor, audit.ActorId);
            Assert.AreEqual(remove, audit.ResourceId);
            Assert.AreEqual(ServiceInstanceAction.Deleted, audit.ServiceInstance?.Action);

            TraceContext Context() => new()
            {
                ServiceId = service.Id, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = ""
            };
            TraceSpan Span(Guid id, TraceContext context) => new()
            {
                ServiceId = service.Id, InstanceId = id, Context = context, StartedAt = now, EndedAt = now, ReceivedAt = now,
                TraceId = new byte[16], SpanId = new byte[8], SpanPayload = []
            };
            MetricRollupSeries Series(Guid id, int ordinal) => new()
            {
                ServiceId = service.Id, InstanceId = id, WindowRowId = window.RowId, IdentityHash = new byte[32],
                IdentityBytes = [(byte)ordinal], CollisionOrdinal = ordinal, Mode = MetricRollupMode.GaugeSnapshot,
                InputCount = 1, ResultVersion = 1, ResultPayload = [1]
            };
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task DeleteInstance_RebuildsSharedRawWindowAndRemovesExclusiveWindowAndLogContext() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString).Options;
            Factory factory = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300 - 1200);
            ServiceSource source = new("test", new byte[32], start);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", start), start);
            await using ServiceObservabilityDbContext db = new(options);
            db.Sources.Add(source);
            db.Services.Add(service);
            await db.SaveChangesAsync(token);
            MetricIngestion ingest = new(factory);
            MetricRollupMaterializer materializer = new(factory);
            await WriteGaugeAsync("old", 1);
            await WriteGaugeAsync("live", 2);
            await WriteGaugeAsync("old", 301);
            Assert.AreEqual(MetricRollupStatus.Complete, await materializer.MaterializeAsync(service.Id, start, token));
            Assert.AreEqual(MetricRollupStatus.Complete, await materializer.MaterializeAsync(service.Id, start.AddMinutes(5), token));
            ServiceInstance old = await db.Instances.AsNoTracking().SingleAsync(x => x.ExternalInstanceId == "old", token);
            ServiceInstance live = await db.Instances.AsNoTracking().SingleAsync(x => x.ExternalInstanceId == "live", token);
            LogContext shared = Context();
            db.LogRecords.AddRange(Log(old.Id, shared), Log(live.Id, shared), Log(old.Id, Context()));
            await db.SaveChangesAsync(token);
            await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
            {
                Assert.AreEqual(InstanceChangeStatus.Updated, (await ServiceInstanceDeletion.ApplyAsync(db, service.Id,
                    old.Id, Convert.ToBase64String(old.Version), Guid.CreateVersion7(), new OperationAuditWriter(), token)).Status);
                await tx.CommitAsync(token);
            }
            Assert.AreEqual(live.Id, await db.LogRecords.Select(x => x.InstanceId).SingleAsync(token));
            Assert.AreEqual(shared.RowId, await db.LogContexts.Select(x => x.RowId).SingleAsync(token));
            Assert.AreEqual(live.Id, await db.MetricPoints.Select(x => x.InstanceId).SingleAsync(token));
            Assert.AreEqual(1, await db.MetricContexts.CountAsync(token));
            Assert.AreEqual(start, await db.MetricRollupWindows.Select(x => x.WindowStart).SingleAsync(token));
            Assert.AreEqual(MetricRollupStatus.Complete, await materializer.MaterializeAsync(service.Id, start, token));
            Assert.AreEqual(live.Id, await db.MetricRollupSeries.Select(x => x.InstanceId).SingleAsync(token));

            async Task WriteGaugeAsync(string name, int seconds)
            {
                ResourceMetrics resource = new() { Resource = new Resource() };
                foreach ((string key, string value) in new[] { ("service.name", "orders"), ("deployment.environment.name", "prod"), ("service.instance.id", name) })
                    resource.Resource.Attributes.Add(new KeyValue { Key = key, Value = new AnyValue { StringValue = value } });
                NumberDataPoint point = new() { TimeUnixNano = (ulong)start.AddSeconds(seconds).ToUnixTimeMilliseconds() * 1_000_000, AsInt = seconds };
                Metric metric = new() { Name = "load", Gauge = new Gauge { DataPoints = { point } } };
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            }
            LogContext Context() => new() { ServiceId = service.Id, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
            LogRecord Log(Guid id, LogContext metadata) => new() { ServiceId = service.Id, InstanceId = id, Context = metadata, ReceivedAt = now, OccurredAt = now, RecordPayload = [] };
        }, context.CancellationToken);

    private sealed class Factory(DbContextOptions<ServiceObservabilityDbContext> options) : IDbContextFactory<ServiceObservabilityDbContext>
    {
        public ServiceObservabilityDbContext CreateDbContext() => new(options);
    }
    private sealed class OperationsFactory(DbContextOptions<OperationsDbContext> options) : IDbContextFactory<OperationsDbContext>
    {
        public OperationsDbContext CreateDbContext() => new(options);
    }
    private sealed class FailAudit : IOperationAuditWriter<OperationAudit>
    {
        public async Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit value, CancellationToken token)
        {
            await new OperationAuditWriter().AppendAsync(connection, transaction, value, token);
            throw new InvalidOperationException("Injected failure after audit insertion.");
        }
    }
    private sealed class BlockingAudit : IOperationAuditWriter<OperationAudit>
    {
        public TaskCompletionSource Locked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit value, CancellationToken token)
        {
            Locked.TrySetResult();
            await Release.Task.WaitAsync(token);
            await new OperationAuditWriter().AppendAsync(connection, transaction, value, token);
        }
    }
}
