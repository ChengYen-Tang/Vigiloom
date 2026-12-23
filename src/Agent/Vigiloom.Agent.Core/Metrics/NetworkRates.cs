using System.Net.NetworkInformation;

namespace Vigiloom.Agent.Core.Metrics;

public sealed record NetworkCounters(string Id, string Name, ulong ReceivedBytes, ulong SentBytes, ulong ReceivedErrors, ulong SentErrors);
public sealed record NetworkRate(string Id, string Name, double? ReceivedBytesPerSecond, double? SentBytesPerSecond,
    double? ReceivedErrorsPerSecond, double? SentErrorsPerSecond);
public sealed record NetworkSample(IReadOnlyList<NetworkRate> Interfaces, int UnavailableInterfaces, bool Truncated)
{
    public bool Incomplete { get; init; }
}

/// <summary>Samples OS interface counters; one instance must be used by a single collector.</summary>
public sealed class NetworkSampler(TimeProvider clock)
{
    public const int MaximumInterfaces = 256;
    private readonly NetworkRateTracker tracker = new(clock);

    public void Reset() => tracker.Reset();

    public NetworkSample Sample(TimeSpan maximumInterval)
    {
        NetworkInterface[] devices = NetworkInterface.GetAllNetworkInterfaces();
        Array.Sort(devices, static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        List<NetworkCounters> counters = new(Math.Min(devices.Length, MaximumInterfaces));
        int unavailable = 0;
        for (int index = 0; index < devices.Length && index < MaximumInterfaces; index++)
        {
            NetworkInterface device = devices[index];
            try
            {
                IPInterfaceStatistics statistics = device.GetIPStatistics();
                long received = statistics.BytesReceived;
                long sent = statistics.BytesSent;
                long receiveErrors = statistics.IncomingPacketsWithErrors;
                long sendErrors = statistics.OutgoingPacketsWithErrors;
                if (received < 0 || sent < 0 || receiveErrors < 0 || sendErrors < 0 || string.IsNullOrWhiteSpace(device.Id))
                {
                    unavailable++;
                    continue;
                }
                counters.Add(new(device.Id, device.Name, (ulong)received, (ulong)sent, (ulong)receiveErrors, (ulong)sendErrors));
            }
            catch (NetworkInformationException) { unavailable++; }
            catch (PlatformNotSupportedException) { unavailable++; }
        }
        return tracker.Sample(counters, clock.GetTimestamp(), maximumInterval, unavailable, devices.Length > MaximumInterfaces);
    }
}

/// <summary>Computes rates only for matching interfaces in consecutive samples.</summary>
public sealed class NetworkRateTracker(TimeProvider clock)
{
    private Dictionary<string, NetworkCounters> previous = new(StringComparer.Ordinal);
    private long? previousTimestamp;

    internal NetworkSample Sample(IReadOnlyList<NetworkCounters> counters, long timestamp, TimeSpan maximumInterval, int unavailable, bool truncated)
    {
        bool baseline = previousTimestamp is null;
        IReadOnlyList<NetworkRate> rates = Update(counters, timestamp, maximumInterval);
        return new(rates, unavailable, truncated)
        {
            Incomplete = truncated || unavailable > 0 || rates.Count == 0 ||
                (!baseline && !rates.Any(item => item.ReceivedBytesPerSecond.HasValue || item.SentBytesPerSecond.HasValue))
        };
    }

    public void Reset()
    {
        previous.Clear();
        previousTimestamp = null;
    }

    public IReadOnlyList<NetworkRate> Update(IReadOnlyList<NetworkCounters> current, long timestamp, TimeSpan maximumInterval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumInterval, TimeSpan.Zero);
        Dictionary<string, NetworkCounters>? next = new(current.Count, StringComparer.Ordinal);
        List<NetworkRate> result = new(current.Count);
        TimeSpan elapsed = previousTimestamp is { } prior ? clock.GetElapsedTime(prior, timestamp) : TimeSpan.Zero;
        foreach (NetworkCounters? item in current)
        {
            if (!next.TryAdd(item.Id, item)) throw new ArgumentException("Duplicate network interface ID.", nameof(current));
            previous.TryGetValue(item.Id, out NetworkCounters? old);
            result.Add(new(item.Id, item.Name,
                CounterRate.PerSecond(old?.ReceivedBytes, item.ReceivedBytes, elapsed, maximumInterval),
                CounterRate.PerSecond(old?.SentBytes, item.SentBytes, elapsed, maximumInterval),
                CounterRate.PerSecond(old?.ReceivedErrors, item.ReceivedErrors, elapsed, maximumInterval),
                CounterRate.PerSecond(old?.SentErrors, item.SentErrors, elapsed, maximumInterval)));
        }
        previous = next;
        previousTimestamp = timestamp;
        return result;
    }
}
