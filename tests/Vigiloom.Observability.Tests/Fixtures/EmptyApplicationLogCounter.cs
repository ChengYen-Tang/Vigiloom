using Vigiloom.Observability.Application.Telemetry.Retention;

namespace Vigiloom.Observability.Tests.Fixtures;

internal sealed class EmptyApplicationLogCounter : IApplicationLogRetentionCounter
{
    public Task<long> CountBeforeAsync(DateTimeOffset before, CancellationToken token) => Task.FromResult(0L);
}
