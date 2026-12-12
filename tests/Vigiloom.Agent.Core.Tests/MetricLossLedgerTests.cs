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
        string root = Path.Combine(AppContext.BaseDirectory, "metric-ledger-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            CancellationToken token = CancellationToken.None;
            Guid id = Guid.CreateVersion7();
            const string server = "https://localhost/";
            IdentityVault vault = new(root);
            await using (IdentityVault.Session session = vault.Acquire())
                await session.WriteAsync(new IdentityState { AgentId = id, Server = server, MachineSecret = Convert.ToBase64String(new byte[32]).TrimEnd('=') }, token);
            AgentSettingsOwner owner = new(id, server, vault.StateDirectory);
            MetricLossSnapshot before;
            Guid writer;
            await using (MetricLossLedger ledger = await MetricLossLedger.StartAsync(vault, owner, token))
            {
                writer = ledger.WriterId;
                await using (SqliteConnection db = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "metric-loss.db"), Pooling = false }.ToString()))
                {
                    await db.OpenAsync(token);
                    await using SqliteCommand command = db.CreateCommand();
                    command.CommandText = "UPDATE loss_state SET unknown = 0 WHERE singleton = 1";
                    await command.ExecuteNonQueryAsync(token);
                }
                await ledger.RecordAsync(1, 1, 3, token);
                before = await ledger.ReadAsync(token);
                Assert.IsFalse(before.CompletenessUnknown);
            }
            await using (MetricLossLedger restarted = await MetricLossLedger.StartAsync(new IdentityVault(root), owner, token))
            {
                MetricLossSnapshot after = await restarted.ReadAsync(token);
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
