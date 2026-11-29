using Vigiloom.Agent.Core.Configuration;
using Microsoft.Data.Sqlite;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class MetricLossLedgerTests
{
    [TestMethod]
    public async Task RestartWithoutCompletionRetainsTotalsAndMarksThemIncomplete()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "metric-ledger-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            var token = CancellationToken.None;
            var id = Guid.CreateVersion7();
            const string server = "https://localhost/";
            var vault = new IdentityVault(root);
            await using (var session = vault.Acquire())
                await session.WriteAsync(new IdentityState { AgentId = id, Server = server, MachineSecret = Convert.ToBase64String(new byte[32]).TrimEnd('=') }, token);
            var owner = new AgentSettingsOwner(id, server, vault.StateDirectory);
            MetricLossSnapshot before;
            Guid writer;
            await using (var ledger = await MetricLossLedger.StartAsync(vault, owner, token))
            {
                writer = ledger.WriterId;
                await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "metric-loss.db"), Pooling = false }.ToString()))
                {
                    await db.OpenAsync(token);
                    await using var command = db.CreateCommand();
                    command.CommandText = "UPDATE loss_state SET unknown = 0 WHERE singleton = 1";
                    await command.ExecuteNonQueryAsync(token);
                }
                await ledger.RecordAsync(1, 1, 3, token);
                before = await ledger.ReadAsync(token);
                Assert.IsFalse(before.CompletenessUnknown);
            }
            await using (var restarted = await MetricLossLedger.StartAsync(new IdentityVault(root), owner, token))
            {
                var after = await restarted.ReadAsync(token);
                Assert.AreNotEqual(writer, restarted.WriterId);
                Assert.AreEqual(before.LedgerId, after.LedgerId);
                Assert.AreEqual(1L, after.Batches);
                Assert.AreEqual(3L, after.Records);
                Assert.IsTrue(after.CompletenessUnknown);
                await restarted.CompleteAsync(token);
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
