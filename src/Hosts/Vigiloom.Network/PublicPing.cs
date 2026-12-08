using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Network.Application;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network;

/// <summary>Projects only fields currently allowed by the resource service's publication policy.</summary>
internal sealed class PublicPing(HttpClient resources, PingStore ping, IDbContextFactory<NetworkDbContext> contexts)
{
    public async Task<PublicDevice?> ReadAsync(Guid id, CancellationToken token)
    {
        PublishedDevicePolicy? policy = await PolicyAsync(id, token);
        if (policy is null) return null;
        DevicePingStatus? status = policy.Enabled ? await ping.GetStatusAsync(id, [policy.Target], policy.Version, token) : null;
        if (policy != await PolicyAsync(id, token)) return null;
        if (status is null) return new(id, policy.Name, "Unknown", null, null, HasPublicHistory(policy));
        PingTargetStatus? target = status.Targets[0];
        string state = target.State switch { Reachability.Reachable => "Operational", Reachability.Unreachable => "Unavailable", _ => "Unknown" };
        string? reason = target switch
        {
            { Stale: true } => "Stale",
            { State: Reachability.Unknown, LastOutcome: null or PingOutcome.Success or PingOutcome.Timeout or PingOutcome.Unreachable } => "Pending",
            _ => null
        };
        double? latency = target.State == Reachability.Reachable && target.LastOutcome == PingOutcome.Success && !target.Stale ? target.LatencyMilliseconds : null;
        return new(id, policy.Name, state, policy.ShowLatency ? latency : null, policy.ShowObservedAt ? target.MeasuredAt : null, HasPublicHistory(policy), reason);
    }

    private static bool HasPublicHistory(PublishedDevicePolicy policy) =>
        policy.PublicSince.HasValue && policy.HistorySince.HasValue && policy.HistoryDays is >= 1 and <= 7;

    public async Task<PublicDeviceHistory?> HistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        PublishedDevicePolicy? policy = await PolicyAsync(id, token);
        if (policy is null || !HasPublicHistory(policy)) return null;
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        DateTimeOffset start = new[] { from, policy.PublicSince!.Value, policy.HistorySince!.Value, now.AddDays(-policy.HistoryDays) }.Max();
        DateTimeOffset end = to < now ? to : now;
        PublicDeviceHistoryPoint[] points = await ReadBucketsAsync(db, id, policy.Target, start, end, token);
        return policy == await PolicyAsync(id, token) ? new(points, now) : null;
    }

    public async Task<PublicDeviceHistory?> PreviewAsync(Guid id, CancellationToken token)
    {
        PublishedDevicePolicy? policy = await PolicyAsync(id, token);
        if (policy?.PublicSince is not { } since) return null;
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        DateTimeOffset start = since > now.AddDays(-7) ? since : now.AddDays(-7);
        PublicDeviceHistoryPoint[] points = await ReadBucketsAsync(db, id, policy.Target, start, now, token);
        return policy == await PolicyAsync(id, token) ? new(points, now) : null;
    }

    private static async Task<PublicDeviceHistoryPoint[]> ReadBucketsAsync(NetworkDbContext db, Guid id, string target,
        DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        TimeSpan bucket = TimeSpan.FromMinutes(5);
        long remainder = start.UtcTicks % bucket.Ticks;
        if (remainder != 0) start = start.AddTicks(bucket.Ticks - remainder);
        end = end.AddTicks(-(end.UtcTicks % bucket.Ticks));
        return start >= end ? [] : await db.PingRollups.AsNoTracking()
            .Where(item => item.DeviceId == id && item.Target == target && item.Location == "central" && item.WindowStart >= start && item.WindowStart < end)
            .OrderBy(item => item.WindowStart)
            .Select(item => new PublicDeviceHistoryPoint(item.WindowStart, item.Successes == 0 || item.LatencyOverflow ? null : item.LatencySum / item.Successes))
            .ToArrayAsync(token);
    }

    private async Task<PublishedDevicePolicy?> PolicyAsync(Guid id, CancellationToken token)
    {
        using HttpResponseMessage response = await resources.GetAsync($"internal/v1/publications/devices/{id:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PublishedDevicePolicy>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resource service returned an empty publication policy.");
    }
}
