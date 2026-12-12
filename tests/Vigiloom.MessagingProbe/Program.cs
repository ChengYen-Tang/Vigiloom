using Microsoft.Data.SqlClient;
using Temporalio.Client;
using Vigiloom.Infrastructure.Work;

namespace Vigiloom.MessagingProbe;

public static class Program
{
    public static async Task Main()
    {
        string address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL")!;
        string database = Environment.GetEnvironmentVariable("VIGILOOM_PROBE_DATABASE")!;
        string queue = Environment.GetEnvironmentVariable("VIGILOOM_PROBE_QUEUE")!;
        Guid expected = Guid.Parse(Environment.GetEnvironmentVariable("VIGILOOM_PROBE_MESSAGE")!);
        TemporalClient client = await TemporalClient.ConnectAsync(new(address));
        TransactionalWorkHandler handler = new(database, async (work, connection, transaction, token) =>
        {
            await using SqlCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO scheduling.ProbeEffects (MessageId) VALUES (@id)";
            command.Parameters.AddWithValue("@id", Guid.Parse(work.Payload));
            await command.ExecuteNonQueryAsync(token);
            return "received";
        });
        using Temporalio.Worker.TemporalWorker worker = ServiceWorkWorker.Create(client, queue, handler);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        await worker.ExecuteAsync(async () =>
        {
            while (true)
            {
                await using SqlConnection connection = new(database);
                await connection.OpenAsync(timeout.Token);
                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM scheduling.ProbeEffects WHERE MessageId = @id";
                command.Parameters.AddWithValue("@id", expected);
                if ((int)(await command.ExecuteScalarAsync(timeout.Token))! > 0) return;
                await Task.Delay(200, timeout.Token);
            }
        }, timeout.Token);
    }
}
