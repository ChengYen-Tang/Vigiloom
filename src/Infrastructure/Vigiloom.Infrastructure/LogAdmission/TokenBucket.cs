namespace Vigiloom.Infrastructure.LogAdmission;

/// <summary>Pure token arithmetic shared by durable telemetry quota implementations.</summary>
public static class TokenBucket
{
    public const long Unit = 1_000_000;
    public sealed record State(long Tokens, DateTimeOffset LastRefill, byte[] PolicyVersion, bool Exists);

    public static long RetryMicroseconds(long deficit, int rate, DateTimeOffset last, DateTimeOffset now) =>
        deficit <= 0 ? 0 : WaitMicroseconds(deficit, rate) + (last > now ? ((last - now).Ticks + 9) / 10 : 0);

    public static State Refill(State? existing, int capacity, int rate, byte[] version, DateTimeOffset policyAt, DateTimeOffset now)
    {
        long max = capacity * Unit;
        if (existing is null) return new(max, now, version, false);
        long tokens = Math.Min(existing.Tokens, max);
        DateTimeOffset last = existing.LastRefill;
        if (!existing.PolicyVersion.AsSpan().SequenceEqual(version) && policyAt > last) last = policyAt;
        if (now > last)
        {
            long elapsed = (now - last).Ticks / 10;
            long missing = max - tokens;
            tokens = elapsed >= WaitMicroseconds(missing, rate) ? max : tokens + elapsed * rate;
            last = now;
        }
        return new(tokens, last, version, true);
    }

    private static long WaitMicroseconds(long deficit, int rate) => deficit <= 0 ? 0 : (deficit + rate - 1) / rate;
}
