using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Vigiloom.Contracts.Devices;
using Vigiloom.HostMonitoring.Esxi;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class RuntimeTests(TestContext context)
{
    [TestMethod]
    public void KeepsOnlyListeningSocketsAndSocketReportedOwners()
    {
        XElement response = Rows("""
            <DataObject><proto>tcp</proto><state>ESTABLISHED</state><localAddress>127.0.0.1:443</localAddress></DataObject>
            <DataObject><proto>TCP</proto><state>LISTEN</state><localAddress>0.0.0.0:443</localAddress><worldID>321</worldID></DataObject>
            <DataObject><proto>udp</proto><localAddress>:::123</localAddress><foreignAddress>:::0</foreignAddress></DataObject>
            <DataObject><proto>udp</proto><localAddress>0.0.0.0:456</localAddress><foreignAddress>192.0.2.10:53</foreignAddress></DataObject>
            <DataObject><proto>udp</proto><localAddress>192.0.2.1</localAddress><localPort>53</localPort><foreignAddress>0.0.0.0</foreignAddress><foreignPort>0</foreignPort></DataObject>
            <DataObject><proto>tcp</proto><state>TIME_WAIT</state></DataObject>
            """);
        (EsxiStatus status, EsxiListener[] ports) = RuntimeReader.Parse(response, RuntimeRows.Listener, context.CancellationToken);
        Assert.AreEqual(EsxiStatus.Connected, status);
        Assert.AreSequenceEqual(new EsxiListener[] { new("tcp", "0.0.0.0", 443, 321, null),
            new("udp", "::", 123, null, null), new("udp", "192.0.2.1", 53, null, null) }, ports);
    }

    [TestMethod]
    public void MissingAndMalformedFieldsNeverLookLikeAnEmptySuccess()
    {
        XElement response = Rows("""
            <DataObject><id>47</id><name>worker</name><cartelID>0</cartelID><commandLine>private</commandLine></DataObject>
            <DataObject><id>unknown</id><name>skipped</name></DataObject>
            """);
        (EsxiStatus status, EsxiProcess[] items) = RuntimeReader.Parse(response, RuntimeRows.Process, context.CancellationToken);
        Assert.AreEqual(EsxiStatus.Partial, status);
        Assert.AreEqual(new EsxiProcess(47, "worker", null), Assert.ContainsSingle(items));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(items));
        Assert.AreEqual(EsxiStatus.Connected, RuntimeReader.Parse(Rows(""), RuntimeRows.Process, context.CancellationToken).Item1);
        Assert.AreEqual(EsxiStatus.InvalidResponse, RuntimeReader.Parse(new XElement("empty"), RuntimeRows.Process, context.CancellationToken).Item1);
        Assert.AreEqual(EsxiStatus.Partial, RuntimeReader.Parse(Rows("<DataObject><proto>tcp</proto><state>LISTEN</state><localAddress>host:65536</localAddress></DataObject>"),
            RuntimeRows.Listener, context.CancellationToken).Item1);
    }

    [TestMethod]
    public void HandlesSingleObjectsFaultsAndCancellation()
    {
        XElement single = Reply("<obj><id>13</id><name>hostd</name></obj>");
        Assert.AreEqual(13L, Assert.ContainsSingle(RuntimeReader.Parse(single, RuntimeRows.Process, context.CancellationToken).Item2).WorldId);
        XElement denied = new("result", new XElement(Vim + "returnval",
            new XElement(Vim + "fault", new XElement(Vim + "faultDetail", "<NoPermissionFault/>"))));
        Assert.AreEqual(EsxiStatus.AccessDenied, RuntimeReader.Parse(denied, RuntimeRows.Process, context.CancellationToken).Item1);
        Assert.ThrowsExactly<OperationCanceledException>(() => RuntimeReader.Parse(single, RuntimeRows.Process, new(true)));
        Assert.ThrowsExactly<XmlException>(() => RuntimeReader.Parse(Reply("<!DOCTYPE obj><obj/>"), RuntimeRows.Process, context.CancellationToken));
    }

    private static XElement Rows(string rows) => Reply($"<obj xmlns:xsi='{Xsi}' xsi:type='ArrayOfDataObject'>{rows}</obj>");
    private static XElement Reply(string xml) => new("result", new XElement(Vim + "returnval", new XElement(Vim + "response", xml)));
}
