using System.Threading.RateLimiting;

namespace Vigiloom.HostMonitoring;

public sealed class AgentHeartbeatLimits : IDisposable
{
    private readonly ConcurrencyLimiter concurrent;

    public AgentHeartbeatLimits(IConfiguration configuration)
    {
        concurrent = new(new ConcurrencyLimiterOptions
        {
            PermitLimit = Math.Clamp(configuration.GetValue("Vigiloom:Agent:Transport:MaxConcurrentRequests", 128), 1, 1024),
            QueueLimit = Math.Clamp(configuration.GetValue("Vigiloom:Agent:Transport:MaxQueuedRequests", 512), 0, 4096),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    }

    public ValueTask<RateLimitLease> AcquireSlotAsync(CancellationToken token) => concurrent.AcquireAsync(1, token);
    public void Dispose() => concurrent.Dispose();
}
