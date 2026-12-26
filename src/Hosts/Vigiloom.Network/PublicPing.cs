using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Resources;
using Vigiloom.Network.Application;
using Vigiloom.Network.Application.PingHistory;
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
        return Map(policy, status);
    }

    public async Task<PublicDevice[]> ReadBatchAsync(Guid[] ids, CancellationToken token)
    {
        if (ids.Length == 0) return [];
        Dictionary<Guid, PublishedDevicePolicy> policies = await PoliciesAsync(ids, token);
        if (policies.Count == 0) return [];
        List<PingDeviceSnapshot> enabled = new(policies.Count);
        foreach (Guid id in ids)
            if (policies.TryGetValue(id, out PublishedDevicePolicy? policy) && policy.Enabled)
                enabled.Add(new(id, Convert.FromBase64String(policy.Version), [policy.Target]));

        IReadOnlyDictionary<Guid, DevicePingStatus>? statuses = enabled.Count == 0 ? null : await ping.GetStatusesAsync(enabled, token);
        // Recheck membership and the entire policy after reading the measurements.
        Dictionary<Guid, PublishedDevicePolicy> current = await PoliciesAsync(ids, token);
        List<PublicDevice> visible = new(policies.Count);
        foreach (Guid id in ids)
            if (policies.TryGetValue(id, out PublishedDevicePolicy? policy) && current.GetValueOrDefault(id) == policy)
                visible.Add(Map(policy, statuses?.GetValueOrDefault(id)));
        return visible.ToArray();
    }

    private async Task<Dictionary<Guid, PublishedDevicePolicy>> PoliciesAsync(Guid[] ids, CancellationToken token)
    {
        using HttpResponseMessage response = await resources.PostAsJsonAsync("internal/v1/publications/devices/lookup", ids, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // A Resources replica can still be on the single-device API during a rolling upgrade.
            PublishedDevicePolicy?[] individual = await Task.WhenAll(ids.Select(id => PolicyAsync(id, token)));
            return individual.OfType<PublishedDevicePolicy>().ToDictionary(policy => policy.Id);
        }
        response.EnsureSuccessStatusCode();
        PublishedDevicePolicy[] policies = await response.Content.ReadFromJsonAsync<PublishedDevicePolicy[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resource service returned an empty policy response.");
        return policies.ToDictionary(policy => policy.Id);
    }

    private static PublicDevice Map(PublishedDevicePolicy policy, DevicePingStatus? status)
    {
        Guid id = policy.Id;
        if (status is null) return new(id, policy.Name, "Unknown", null, null, policy.PublicSince.HasValue);
        PingTargetStatus? target = status.Targets[0];
        string state = target.State switch { Reachability.Reachable => "Operational", Reachability.Unreachable => "Unavailable", _ => "Unknown" };
        string? reason = target switch
        {
            { Stale: true } => "Stale",
            { State: Reachability.Unknown, LastOutcome: null or PingOutcome.Success or PingOutcome.Timeout or PingOutcome.Unreachable } => "Pending",
            _ => null
        };
        double? latency = target.State == Reachability.Reachable && target.LastOutcome == PingOutcome.Success && !target.Stale ? target.LatencyMilliseconds : null;
        return new(id, policy.Name, state, latency, target.MeasuredAt, policy.PublicSince.HasValue, reason);
    }

    public async Task<PingHistoryPage?> PageAsync(PingHistoryQuery query, PingHistoryReader history, CancellationToken token)
    {
        PublishedDevicePolicy? policy = await PolicyAsync(query.DeviceId, token);
        if (policy?.PublicSince is not { } since) return null;
        PingHistoryQuery scoped = query with { Target = policy.Target, Location = "central", AdapterId = null };
        PingHistoryPage page = await history.QueryPublishedAsync(scoped, since, token);
        return policy == await PolicyAsync(query.DeviceId, token) ? page : null;
    }

    public async Task<PublicDeviceHistory?> HistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        PublishedDevicePolicy? policy = await PolicyAsync(id, token);
        if (policy?.PublicSince is not { } since) return null;
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        DateTimeOffset start = since > from ? since : from;
        DateTimeOffset end = to < now ? to : now;
        PublicDeviceHistoryPoint[] points = await ReadBucketsAsync(db, id, policy.Target, start, end, token);
        return policy == await PolicyAsync(id, token) ? new(points, now) : null;
    }

    private sealed record LatencySample(Guid DeviceId, DateTimeOffset WindowStart, double Latency);

    public async Task<PublicLatencyBucket[]> LatencyAsync(Guid[] ids, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        Dictionary<Guid, PublishedDevicePolicy> policies = await PoliciesAsync(ids, token);
        PublishedDevicePolicy[] visible = ids.Select(id => policies.GetValueOrDefault(id))
            .OfType<PublishedDevicePolicy>().Where(policy => policy.PublicSince.HasValue).ToArray();
        if (visible.Length == 0) return [];

        string targets = JsonSerializer.Serialize(visible.Select(policy => new { policy.Id, policy.Target, policy.PublicSince }));
        LatencySample[] samples;
        await using (NetworkDbContext db = await contexts.CreateDbContextAsync(token))
        {
            // Only complete five-minute buckets, including the first one wholly inside the publication window.
            samples = await db.Database.SqlQuery<LatencySample>($"""
                SELECT r.DeviceId, r.WindowStart, r.LatencySum / NULLIF(r.Successes, 0) AS Latency
                FROM OPENJSON({targets}) WITH (Id uniqueidentifier, Target nvarchar(253), PublicSince datetimeoffset(7)) AS p
                JOIN network.PingRollups AS r ON r.DeviceId = p.Id AND r.Target = p.Target
                WHERE r.Location = N'central' AND r.WindowStart >= {from} AND r.WindowStart < {to}
                  AND r.WindowStart >= p.PublicSince AND r.WindowStart <= DATEADD(minute, -5, SYSUTCDATETIME())
                  AND r.Successes > 0 AND r.LatencyOverflow = 0
                """).ToArrayAsync(token);
        }

        // Recheck before aggregating so a withdrawn device cannot contribute to either sum or count.
        Dictionary<Guid, PublishedDevicePolicy> current = await PoliciesAsync(ids, token);
        return samples.Where(row => policies[row.DeviceId] == current.GetValueOrDefault(row.DeviceId))
            .GroupBy(row => row.WindowStart)
            .Select(group => new PublicLatencyBucket(group.Key, group.Sum(row => row.Latency), group.Count()))
            .ToArray();
    }

    public Task<PublicDeviceHistory?> PreviewAsync(Guid id, CancellationToken token) =>
        HistoryAsync(id, DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.MaxValue, token);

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
