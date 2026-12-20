using Vigiloom.Contracts.Network;

namespace Vigiloom.Web.Tests.Fixtures;

internal sealed class TestPingSettings : IPingSettings
{
    private PingSettingsSnapshot current = new(30, 2, 3, 2, 64, "v1");
    public int Writes { get; private set; }

    public Task<PingSettingsSnapshot> GetAsync(CancellationToken token) => Task.FromResult(current);

    public Task<PingSettingsSnapshot?> UpdateAsync(PingSettingsInput input, Guid actor, CancellationToken token)
    {
        Assert.AreNotEqual(Guid.Empty, actor);
        if (input.Version != current.Version) return Task.FromResult<PingSettingsSnapshot?>(null);
        Writes++;
        current = new(input.IntervalSeconds, input.TimeoutSeconds, input.FailureThreshold,
            input.SuccessThreshold, input.MaxConcurrency, $"v{Writes + 1}");
        return Task.FromResult<PingSettingsSnapshot?>(current);
    }
}
