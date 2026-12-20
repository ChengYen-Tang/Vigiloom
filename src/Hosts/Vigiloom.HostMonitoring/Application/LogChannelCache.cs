using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using StackExchange.Redis;

namespace Vigiloom.HostMonitoring.Application;

// Discovery is advisory and never enables collection.
internal sealed class LogChannelCache(IMemoryCache memory, IConnectionMultiplexer? shared = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);
    private static string Key(Guid device, Guid agent) => $"vigiloom:channels:{device:N}:{agent:N}";

    public async Task SaveAsync(Guid device, Guid agent, string[] channels, CancellationToken token)
    {
        string key = Key(device, agent);
        if (shared is null) memory.Set(key, channels, Lifetime);
        else await shared.GetDatabase().StringSetAsync(key, JsonSerializer.Serialize(channels), Lifetime).WaitAsync(token);
    }

    public async Task<string[]> ReadAsync(Guid device, Guid agent, CancellationToken token)
    {
        string key = Key(device, agent);
        if (shared is null) return memory.Get<string[]>(key) ?? [];
        RedisValue json = await shared.GetDatabase().StringGetAsync(key).WaitAsync(token);
        return json.IsNull ? [] : JsonSerializer.Deserialize<string[]>(json.ToString()) ?? [];
    }
}
