using System.Xml.Linq;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.HostMonitoring.Esxi;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class MappingTests
{
    private static readonly DateTimeOffset Time = DateTimeOffset.UtcNow;

    [TestMethod]
    public void SeparatesVmKernelAddressesAndSharedStorageFromPhysicalHardware()
    {
        InventoryObject host = Host();
        host.Values["summary.hardware"] = Value("<cpuMhz>2000</cpuMhz><numCpuCores>4</numCpuCores><memorySize>4294967296</memorySize>");
        host.Values["summary.quickStats"] = Value("<overallCpuUsage>2000</overallCpuUsage><overallMemoryUsage>1024</overallMemoryUsage>");
        host.Values["config.network.pnic"] = Value("<PhysicalNic><device>vmnic0</device><mac>aa:bb:cc:dd:ee:ff</mac></PhysicalNic>");
        host.Values["config.network.vnic"] = Value("<HostVirtualNic><device>vmk0</device><spec><ip><ipAddress>192.0.2.1</ipAddress></ip></spec></HostVirtualNic>");
        InventoryObject store = new("Datastore", "store-1", new()
        {
            ["summary"] = Value("<name>NAS</name><accessible>true</accessible><multipleHostAccess>true</multipleHostAccess><capacity>100</capacity><freeSpace>10</freeSpace>")
        }, []);
        HostSnapshot snapshot = Mapping.Snapshot([host, store, store], Time);
        Assert.AreEqual(25d, snapshot.Sample.CpuPercent);
        Assert.AreEqual(1073741824L, snapshot.Sample.MemoryUsedBytes);
        Assert.AreEqual("192.0.2.1", snapshot.Inventory.Kernel.Single().Addresses.Single());
        Assert.IsEmpty(snapshot.Inventory.Physical.Single().Addresses);
        Assert.AreEqual(new EsxiDatastore("NAS", EsxiStorage.Shared, 100, 10), snapshot.Inventory.Datastores.Single());
        Assert.IsEmpty(snapshot.Machines!);
    }

    [TestMethod]
    public void DirectHostDistinguishesLocalDisksFromRemoteAndUnknownBacking()
    {
        InventoryObject vmfs = new("Datastore", "one", new()
        {
            ["summary"] = Value("<name>ssd</name><type>VMFS</type>"),
            ["info"] = Value("<vmfs><local>true</local></vmfs>")
        }, []);
        InventoryObject nfs = new("Datastore", "two", new() { ["summary"] = Value("<name>nas</name><type>NFS41</type>") }, []);
        InventoryObject other = new("Datastore", "three", new() { ["summary"] = Value("<name>unknown</name>") }, []);
        HostSnapshot result = Mapping.Snapshot([Host(), vmfs, nfs, other], Time);
        Assert.AreSequenceEqual(new[] { EsxiStorage.Local, EsxiStorage.Remote, EsxiStorage.Unknown },
            result.Inventory.Datastores.Select(store => store.Storage));
    }

    [TestMethod]
    public void DistinguishesMigrationAndPartialResponsesFromCompletedEmptySnapshot()
    {
        InventoryObject host = Host();
        InventoryObject guest = new("VirtualMachine", "vm-1", new()
        {
            ["summary.config"] = Value("<uuid>5dac246a-d747-44ae-906f-02273742ba98</uuid><numCpu>2</numCpu>"),
            ["runtime.host"] = Value("ha-host"), ["runtime.powerState"] = Value("poweredOn"),
            ["name"] = Value("server"),
            ["config.hardware.device"] = Value("<VirtualDevice xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance' xsi:type='VirtualDisk'><capacityInKB>1024</capacityInKB></VirtualDevice>")
        }, []);
        host.Values["vm"] = Value("<ManagedObjectReference>vm-1</ManagedObjectReference>");
        VirtualMachine vm = Mapping.Snapshot([host, guest], Time).Machines!.Single();
        Assert.AreEqual(VmPower.Running, vm.Power);
        Assert.AreEqual(1048576L, vm.DiskCapacityBytes);
        Assert.IsNull(vm.CpuPercent);
        Assert.IsNull(Mapping.Snapshot([host], Time).Machines);
        guest.Values["runtime.host"] = Value("other-host");
        Assert.IsNull(Mapping.Snapshot([host, guest], Time).Machines);
        host.Values["vm"] = Value("");
        Assert.IsEmpty(Mapping.Snapshot([host, guest], Time).Machines!);
        host.Missing.Add("vm");
        HostSnapshot denied = Mapping.Snapshot([host], Time);
        Assert.IsNull(denied.Machines);
        Assert.IsTrue(denied.Inventory.Partial);
        Assert.IsNull(denied.Sample.MemoryUsedBytes);
    }

    private static InventoryObject Host() => new("HostSystem", "ha-host", new() { ["name"] = Value("node") }, []);
    private static XElement Value(string content) => XElement.Parse($"<val xmlns='urn:vim25'>{content}</val>");
}
