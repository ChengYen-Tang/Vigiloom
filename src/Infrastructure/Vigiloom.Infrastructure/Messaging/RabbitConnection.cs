using Microsoft.Extensions.Configuration;
using RabbitMQ.Client;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Reuses a broker connection while keeping channels owned by individual operations.</summary>
public sealed class RabbitConnection(IConfiguration configuration) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private IConnection? connection;

    public async Task<IConnection> GetAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (connection is { IsOpen: true }) return connection;
            if (connection is not null) await connection.DisposeAsync();
            IConfigurationSection section = configuration.GetSection("RabbitMQ");
            ConnectionFactory factory = new()
            {
                HostName = section["HostName"] ?? "localhost",
                Port = section.GetValue("Port", 5672),
                UserName = section["UserName"] ?? "vigiloom",
                Password = section["Password"] ?? "P@ssw0rd",
                VirtualHost = section["VirtualHost"] ?? "/",
                AutomaticRecoveryEnabled = false
            };
            connection = await factory.CreateConnectionAsync(token);
            return connection;
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { if (connection is not null) await connection.DisposeAsync(); }
        finally { gate.Release(); gate.Dispose(); }
    }
}
