using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Application.Retention;
using Vigiloom.Security.Domain.Detection;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Detection;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IocRetentionTests(TestContext context)
{
    [TestMethod]
    public Task Retention_RemovesExpiredEvidenceAndKeepsRecentEvidence() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource source = new() { Key = "signature-base", Enabled = true };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = new string('a', 40), RetrievedAt = now,
                Digest = new byte[32], Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", Normalized = true };
            Guid agent = Guid.CreateVersion7(); Guid device = Guid.CreateVersion7();
            IocDetection Detection(DateTimeOffset at) => new() { AgentId = agent, DeviceId = device, MessageId = Guid.CreateVersion7(),
                SourceId = source.Id, RevisionId = revision.Id, Kind = "ip", Value = "192.0.2.1", Field = "DestinationIp", SourceLine = 1,
                ReceivedAt = at, EvaluatedAt = at };
            await using (SecurityAnalysisDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision);
                db.IocDetections.AddRange(Detection(now.AddDays(-15)), Detection(now.AddHours(-6)));
                await db.SaveChangesAsync(token);
            }
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
            {
                SecurityDetectionRetention retention = new();
                Assert.AreEqual(1L, await retention.CountAsync(connection, transaction, now, 14, token));
                Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, transaction, now, 14, 500, token));
                await transaction.CommitAsync(token);
            }
            await using SecurityAnalysisDbContext verify = new(options);
            IocDetection kept = await verify.IocDetections.SingleAsync(token);
            Assert.AreEqual(now.AddHours(-6), kept.ReceivedAt);
            SigmaRuleTest ruleTest = new()
            { Id = Guid.CreateVersion7(), SourceId = source.Id, RevisionId = revision.Id,
                Path = "rule.yml", Digest = "test", ActivationVersion = "test", MatcherVersion = "test", SamplesJson = "[]",
                ActorId = Guid.CreateVersion7(), TestedAt = now };
            SigmaRuleActivation rule = new()
            { Id = Guid.CreateVersion7(), SourceId = source.Id, TestId = ruleTest.Id,
                Path = "rule.yml", Enabled = true, UpdatedBy = Guid.CreateVersion7(), UpdatedAt = now };
            verify.SigmaRuleTests.Add(ruleTest);
            verify.SigmaRuleActivations.Add(rule);
            await verify.SaveChangesAsync(token);
            SigmaDetectionResult Sigma(DateTimeOffset at) => new() { AgentId = agent, DeviceId = device, MessageId = Guid.CreateVersion7(),
                TestId = ruleTest.Id, ActivationId = rule.Id, ActivationVersion = rule.Version, Result = 1, ReceivedAt = at, EvaluatedAt = at };
            verify.SigmaDetectionResults.AddRange(Sigma(now.AddDays(-2)), Sigma(now.AddDays(-9)));
            SigmaCorrelationEvent Reference(DateTimeOffset at) => new() { TestId = ruleTest.Id, ActivationVersion = rule.Version,
                AgentId = agent, DeviceId = device, MessageId = Guid.CreateVersion7(), DeviceGeneration = 0, ReceivedAt = at, OccurredAt = at };
            verify.SigmaCorrelationEvents.AddRange(Reference(now.AddDays(-2)), Reference(now.AddDays(-9)));
            await verify.SaveChangesAsync(token);
            await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token))
            {
                SecurityDetectionRetention retention = new();
                Assert.AreEqual(2L, await retention.CountAsync(connection, transaction, now, 1, token));
                Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, transaction, now, 1, 1, token));
                Assert.AreEqual(1, await retention.DeleteBatchAsync(connection, transaction, now, 1, 1, token));
                await transaction.CommitAsync(token);
            }
            verify.ChangeTracker.Clear();
            Assert.AreEqual(now.AddDays(-2), (await verify.SigmaDetectionResults.SingleAsync(token)).ReceivedAt);
            Assert.AreEqual(now.AddDays(-2), (await verify.SigmaCorrelationEvents.SingleAsync(token)).ReceivedAt);
        }, context.CancellationToken);
}
