using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;
using Vigiloom.Contracts.Devices;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Esxi;

// Two fixed read-only ESXCLI queries over the existing HostAgent session.
// These optional capabilities have their own status and must not hide the basic inventory.
internal static class RuntimeReader
{
    internal static async Task<EsxiRuntime> ReadAsync(HostSession session, string hostId, DateTimeOffset observedAt, CancellationToken token)
    {
        XElement executor;
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            XElement reply = await session.SendAsync("RetrieveManagedMethodExecuter", limit.Token,
                Reference("_this", "HostSystem", hostId));
            XElement? reference = reply.Element(Vim + "returnval");
            if (reference?.Attribute("type")?.Value is not { Length: > 0 } type || string.IsNullOrWhiteSpace(reference.Value))
                throw new HostException(HostFault.InvalidResponse);
            executor = Reference("_this", type, reference.Value);
        }
        catch (Exception error) when (Collector.Expected(error))
        {
            EsxiStatus status = Collector.Status(error);
            return new(observedAt, status, [], status, []);
        }

        long started = Stopwatch.GetTimestamp();
        (EsxiStatus processes, EsxiProcess[] worlds) = await ReadRowsAsync("system.process", RuntimeRows.Process);
        (EsxiStatus listeners, EsxiListener[] ports) = await ReadRowsAsync("network.ip.connection", RuntimeRows.Listener);
        EsxiStatus? cpu = worlds.Length == 0 ? null : await ProcessCpu.CollectAsync(session, worlds, started, token);
        return new(observedAt, processes, worlds, listeners, ports) { CpuStatus = cpu };

        async Task<(EsxiStatus, T[])> ReadRowsAsync<T>(string source, Func<XElement, T?> map) where T : class
        {
            // Keep completed results when the poll deadline expires. PollWorker checks
            // shutdown and the current target before saving the snapshot.
            if (token.IsCancellationRequested) return (EsxiStatus.Timeout, []);
            try
            {
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(4));
                XElement response = await session.SendAsync("ExecuteSoap", limit.Token, executor,
                    new XElement(Vim + "moid", "ha-cli-handler-" + source.Replace('.', '-')),
                    new XElement(Vim + "version", "urn:vim25/5.0"),
                    new XElement(Vim + "method", $"vim.EsxCLI.{source}.list"));
                return Parse(response, map, limit.Token);
            }
            catch (Exception error) when (Collector.Expected(error))
            {
                return (Collector.Status(error), []);
            }
        }
    }

    // ESXCLI embeds a second XML document in the SOAP result. Read a row at a time.
    internal static (EsxiStatus, T[]) Parse<T>(XElement response, Func<XElement, T?> map, CancellationToken token) where T : class
    {
        XElement? result = response.Element(Vim + "returnval");
        if (result?.Element(Vim + "fault") is XElement fault)
            return (fault.Element(Vim + "faultDetail")?.Value.Contains("NoPermission", StringComparison.Ordinal) == true
                ? EsxiStatus.AccessDenied : EsxiStatus.Unavailable, []);
        if (result?.Element(Vim + "response")?.Value is not { Length: > 0 } xml)
            return (EsxiStatus.InvalidResponse, []);

        using StringReader text = new(xml);
        using XmlReader reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024
        });
        if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "obj")
            return (EsxiStatus.InvalidResponse, []);
        bool array = reader.GetAttribute("type", Xsi.NamespaceName) == "ArrayOfDataObject";
        bool empty = reader.IsEmptyElement;
        if (array) reader.ReadStartElement();
        List<T> rows = [];
        EsxiStatus status = EsxiStatus.Connected;
        while (reader.MoveToContent() == XmlNodeType.Element)
        {
            token.ThrowIfCancellationRequested();
            if (array && reader.LocalName != "DataObject") return (EsxiStatus.InvalidResponse, []);
            XElement row = (XElement)XNode.ReadFrom(reader);
            try
            {
                if (map(row) is T item) rows.Add(item);
            }
            catch (FormatException) { status = EsxiStatus.Partial; }
        }
        if (array && !empty) reader.ReadEndElement();
        if (reader.MoveToContent() != XmlNodeType.None) return (EsxiStatus.InvalidResponse, []);
        return (status, rows.ToArray());
    }
}
