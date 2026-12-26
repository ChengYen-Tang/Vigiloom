using System.Diagnostics.Tracing;

namespace Vigiloom.Capacity;

// Process-wide cumulative counters. Unavailable samples must not be reported as zero traffic.
internal sealed class SocketCounters : EventListener
{
    private long sent = -1;
    private long received = -1;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "System.Net.Sockets")
            EnableEvents(source, EventLevel.Informational, EventKeywords.All,
                new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
    }

    protected override void OnEventWritten(EventWrittenEventArgs data)
    {
        if (data.EventName != "EventCounters" || data.Payload is not [IDictionary<string, object> payload] ||
            !payload.TryGetValue("Name", out object? name) || !payload.TryGetValue("Mean", out object? value) ||
            value is not double bytes) return;
        if (name is "bytes-sent") Interlocked.Exchange(ref sent, (long)bytes);
        if (name is "bytes-received") Interlocked.Exchange(ref received, (long)bytes);
    }

    public (long Sent, long Received) Read() => (Interlocked.Read(ref sent), Interlocked.Read(ref received));

    public static long? Delta(long current, long start) => start < 0 || current < start ? null : current - start;
}
