using System.Text.Json;
using Vigiloom.Contracts.Devices;
using Vigiloom.HostMonitoring.Esxi;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class CpuTests(TestContext context)
{
    private const string Info = """
        |VCPU|WorldName,STR|VCPUID,U32|UsedTimeInUsec,U64|UpTimeInUsec,U64|IsValid,B|
        |Server|TimeStampInUsec,U64|Time,S64|MinFetchIntervalInUsec,U64|
        """;

    [TestMethod]
    public void ComputesWorldUsageByHostTimeAndIgnoresGroupTotals()
    {
        CpuCounters schema = CpuCounters.Discover(Info);
        CpuCounters.Sample before = schema.Parse("""
            ==NUM-OF-OBJ==
            |VCPU|VCPUID,21|
            ==COUNTER-VALUE==
            |Server|8000000|0|2000000|
            |VCPU|hostd|21|890000|5000000|1|
            |VCPU|idle|22|200|5000000|1|
            """, context.CancellationToken);
        CpuCounters.Sample after = schema.Parse("""
            ==COUNTER-VALUE==
            |Server|12000000|0|2000000|
            |SchedGroup|hostd|21|3890000|9000000|1|
            |VCPU|idle|22|200|9000000|1|
            |VCPU|hostd|21|1390000|9000000|1|
            """, context.CancellationToken);
        EsxiProcess[] rows = [new(21, "hostd", 10), new(22, "idle", null)];
        Assert.AreEqual(EsxiStatus.Connected, CpuCounters.Apply(rows, before, after, TimeSpan.Zero));
        Assert.AreEqual(12.5, rows[0].CpuPercent);
        Assert.AreEqual(0d, rows[1].CpuPercent);
    }

    [TestMethod]
    [DataRow("|VCPU|worker|1|120|1400|1|")]
    [DataRow("|VCPU|hostd|1|120|100|1|")]
    [DataRow("|VCPU|hostd|1|120|1200|0|")]
    [DataRow("|VCPU|hostd|1|120|1200|1|\n|VCPU|hostd|1|140|1300|1|")]
    [DataRow("|VCPU|hostd|1|10|1200|1|")]
    [DataRow("|VCPU|hostd|1|?|1200|1|")]
    [DataRow("")]
    public void AmbiguousMissingOrResetCountersRemainUnknown(string row)
    {
        CpuCounters schema = CpuCounters.Discover(Info);
        CpuCounters.Sample before = schema.Parse("==COUNTER-VALUE==\n|Server|500|1|100|\n|VCPU|hostd|1|100|1000|1|", context.CancellationToken);
        CpuCounters.Sample after = schema.Parse($"==COUNTER-VALUE==\n|Server|700|1|100|\n{row}", context.CancellationToken);
        EsxiProcess[] rows = [new(1, "hostd", null)];
        Assert.AreEqual(EsxiStatus.Partial, CpuCounters.Apply(rows, before, after, TimeSpan.Zero));
        Assert.IsNull(rows[0].CpuPercent);
    }

    [TestMethod]
    public void HandlesOldPayloadUnsupportedCountersAndRepeatedSamples()
    {
        EsxiProcess process = JsonSerializer.Deserialize<EsxiProcess>("""{"WorldId":1,"Name":"hostd","CartelId":2}""")!;
        Assert.IsNull(process.CpuPercent);
        Assert.ThrowsExactly<HostException>(() => CpuCounters.Discover("|Server|TimeStampInUsec,U64|"));
        CpuCounters schema = CpuCounters.Discover(Info);
        Assert.ThrowsExactly<HostException>(() => schema.Parse("==NUM-OF-OBJ==", context.CancellationToken));
        CpuCounters.Sample sample = schema.Parse("==COUNTER-VALUE==\n|Server|500|1|100|", context.CancellationToken);
        Assert.AreEqual(EsxiStatus.InvalidResponse, CpuCounters.Apply([process], sample, sample, TimeSpan.Zero));
    }
}
