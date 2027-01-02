using System.Diagnostics;
using System.Xml.Linq;
using Vigiloom.Contracts.Devices;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Esxi;

internal static class ProcessCpu
{
    // Both samples belong to this session. There is no previous-poll state to share
    // between replicas and no need to store raw counters with the snapshot.
    internal static async Task<EsxiStatus> CollectAsync(HostSession session, EsxiProcess[] worlds, long started, CancellationToken token)
    {
        if (token.IsCancellationRequested) return EsxiStatus.Timeout;
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            XElement filter = new(Vim + "specSet", PropertyReader.Properties("ServiceManager", "service"),
                new XElement(Vim + "objectSet", session.Manager("serviceManager", "obj")));
            List<InventoryObject> managers = await session.ReadAsync(filter, limit.Token);
            XElement? service = managers.FirstOrDefault()?["service"]?.Elements()
                .FirstOrDefault(item => item.Element(Vim + "serviceName")?.Value == "Esxtop")?.Element(Vim + "service");
            if (service?.Attribute("type")?.Value != "SimpleCommand" || string.IsNullOrWhiteSpace(service.Value))
                return EsxiStatus.Unavailable;

            XElement command = Reference("_this", "SimpleCommand", service.Value);
            CpuCounters counters = CpuCounters.Discover(await ReadAsync("CounterInfo", limit.Token));
            try
            {
                CpuCounters.Sample first = counters.Parse(await ReadAsync("FetchStats", limit.Token), limit.Token);
                TimeSpan age = Stopwatch.GetElapsedTime(started);
                if (first.IntervalUsec > 8_000_000) return EsxiStatus.Timeout;
                await Task.Delay(TimeSpan.FromMicroseconds(first.IntervalUsec), limit.Token);
                CpuCounters.Sample second = counters.Parse(await ReadAsync("FetchStats", limit.Token), limit.Token);
                return CpuCounters.Apply(worlds, first, second, age);
            }
            finally
            {
                // Free server-side stats even if the second sample failed or was cancelled.
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(1));
                try { await ReadAsync("FreeStats", cleanup.Token); }
                catch (Exception error) when (Collector.Expected(error)) { }
            }

            async Task<string> ReadAsync(string operation, CancellationToken ct)
            {
                XElement reply = await session.SendAsync("ExecuteSimpleCommand", ct, command, new XElement(Vim + "arguments", operation));
                return reply.Element(Vim + "returnval")?.Value ?? "";
            }
        }
        catch (Exception error) when (Collector.Expected(error)) { return Collector.Status(error); }
    }
}
