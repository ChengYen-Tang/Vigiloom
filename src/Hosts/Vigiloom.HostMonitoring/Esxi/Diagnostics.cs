using System.Xml.Linq;
using Vigiloom.Contracts.Devices;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Esxi;

internal static class Diagnostics
{
    // Keep a current diagnostic tail. File line numbers are unstable during log rotation.
    internal static async Task<EsxiDiagnostics> ReadAsync(HostSession session, CancellationToken token)
    {
        XElement descriptions = await session.SendAsync("QueryDescriptions", token, session.Manager("diagnosticManager"));
        List<EsxiLog> logs = [];
        EsxiStatus status = EsxiStatus.Connected;
        foreach (XElement item in descriptions.Elements(Vim + "returnval"))
        {
            string? key = item.Element(Vim + "key")?.Value;
            if (key is null || key.Split('/')[^1] is not ("vmkernel" or "hostd" or "vobd" or "syslog")) continue;
            try
            {
                XElement end = await BrowseAsync(session, key, int.MaxValue, 0, token);
                if (!int.TryParse(end.Element(Vim + "lineEnd")?.Value, out int last) || last < 0)
                    throw new HostException(HostFault.InvalidResponse);
                const int count = 100;
                XElement tail = await BrowseAsync(session, key, Math.Max(0, last - count), count, token);
                logs.Add(new(key, tail.Elements(Vim + "lineText").TakeLast(count).Select(line => line.Value).Reverse().ToArray()));
            }
            catch (HostException error)
            {
                status = Collector.Status(error);
            }
        }
        return new(logs.Count == 0 && status == EsxiStatus.Connected ? EsxiStatus.Unavailable : status, logs.ToArray());
    }

    private static async Task<XElement> BrowseAsync(HostSession session, string key, int start, int count, CancellationToken token)
    {
        XElement response = await session.SendAsync("BrowseDiagnosticLog", token, session.Manager("diagnosticManager"),
            new XElement(Vim + "key", key), new XElement(Vim + "start", start), new XElement(Vim + "lines", count));
        return response.Element(Vim + "returnval") ?? throw new HostException(HostFault.InvalidResponse);
    }
}
