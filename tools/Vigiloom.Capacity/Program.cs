using System.Diagnostics;
using System.Text.Json;
using Vigiloom.Capacity;
using Vigiloom.Testing.SqlServer;

if (args is ["public-ping"])
{
    await PublicPingProbe.RunAsync();
    return;
}

if (args is ["ping-recovery"])
{
    await Probes.RecoveryAsync();
    return;
}

if (args is ["transport", string rabbit, string garnet])
{
    await TransportProbe.RunAsync(ushort.Parse(rabbit), ushort.Parse(garnet));
    return;
}

if (args is ["speed-recovery" or "schedule-cost"])
{
    using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
    try
    {
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(),
            (database, token) => args[0] == "schedule-cost"
                ? ScheduleCostProbe.RunAsync(database.ConnectionString, token)
                : SpeedProbe.RunAsync(database.ConnectionString, token), timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new { reconciled = true }));
    }
    finally { SqlTestDatabase.CompleteRun(); }
    return;
}

if (args is ["channels", string clients, string parallel, string spread, string instances])
{
    if (!int.TryParse(clients, out int count) || count is < 1 or > 1000 ||
        !int.TryParse(parallel, out int concurrency) || concurrency < 1 || concurrency > count ||
        !int.TryParse(spread, out int spreadMs) || spreadMs is < 0 or > 30000 ||
        !int.TryParse(instances, out int replicas) || replicas is < 1 or > 3)
        throw new ArgumentException("Specify 1–1,000 channels, connection concurrency up to that count, a heartbeat spread of 0–30,000 ms and 1–3 Hosts.");
    using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
    try
    {
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(),
            (database, token) => ChannelProbe.RunAsync(database.ConnectionString, count, concurrency, spreadMs, replicas, token), timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new { reconciled = true }));
    }
    finally { SqlTestDatabase.CompleteRun(); }
    return;
}

if (args is ["host-logs", string batchSize])
{
    if (!int.TryParse(batchSize, out int size) || size is not (1 or 10 or 25 or 50 or 100))
        throw new ArgumentException("Specify a log batch of 1, 10, 25, 50 or 100.");
    using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(15));
    try
    {
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(),
            (database, token) => LogProbe.RunAsync(database.ConnectionString, size, token), timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new { reconciled = true }));
    }
    finally { SqlTestDatabase.CompleteRun(); }
    return;
}

bool otlp = args is [_, _, "paced-otlp", _, _];
ushort cachePort = otlp ? ushort.Parse(args[4]) : (ushort)0;
if (otlp && cachePort == 0) throw new ArgumentException("Expected the temporary Garnet port.");
bool gateway = otlp || args is [_, _, "paced-gateway"] or [_, _, "paced-gateway", _];
bool maintenance = args is [_, "serial" or "overlap" or "busy", "maintenance", _];
bool retention = args is ["1", "storage-day" or "storage-varying"] or [_, "retention" or "retention-minute" or "maintenance-minute"];
bool metrics = retention || maintenance || args is [_, "default" or "sequential" or "row", "metrics", _];
int lanes = (metrics || gateway) && args.Length >= 4 ? int.Parse(args[3]) : 16;
if (lanes is < 1 or > 128) throw new ArgumentException("Specify 1–128 concurrent Agent lanes.");
bool http = gateway || args is [_, _, "paced-http"];
bool paced = http || args is [_, _, "paced"];
if ((!paced && !metrics && args.Length != 2) || !int.TryParse(args[0], out int profile) || profile is < 1 or > 4)
    throw new ArgumentException("Usage: Vigiloom.Capacity public-ping | ping-recovery | speed-recovery | schedule-cost | 1 <storage-day|storage-varying> | <profile> <retention|retention-minute|maintenance-minute> | <profile> <serial|overlap|busy> maintenance <lanes> | <profile> <default|sequential|row> metrics <lanes> | <profile 1..4> <Network worker counts, e.g. 1,2,3,1> [paced|paced-http|paced-gateway [Agent lanes]|paced-otlp <Agent lanes> <temporary Garnet port>]");

int[] workers = metrics ? [] : args[1].Split(',').Select(int.Parse).ToArray();
if (!metrics && (workers.Length is < 1 or > 12 || workers.Any(count => count is < 1 or > 3)))
    throw new ArgumentException("Specify 1–12 rounds with 1–3 workers each.");

(int agents, int devices, int services) = profile switch
{
    1 => (100, 500, 50),
    2 => (1000, 5000, 500),
    3 => (5000, 20000, 2000),
    _ => (10000, 50000, 5000)
};

using CancellationTokenSource stop = new(TimeSpan.FromMinutes(15));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
Console.WriteLine(metrics
    ? JsonSerializer.Serialize(new { agents, lanes, variant = args[1], Environment.ProcessorCount, Environment.Version })
    : JsonSerializer.Serialize(new { agents, devices, services, workers, paced, http, gateway, otlp, lanes, Environment.ProcessorCount, Environment.Version }));
try
{
    await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using WorkloadPool hostPool = new(database.ConnectionString, "hosts");
        if (metrics)
        {
            Hosts simulated = new(hostPool.ConnectionString, agents, null, lanes);
            if (retention) await RetentionProbe.RunAsync(database.ConnectionString, simulated, args[1], token);
            else if (maintenance) await MetricMaintenanceProbe.RunAsync(database.ConnectionString, simulated, args[1], token);
            else await MetricProbe.RunAsync(database.ConnectionString, simulated, args[1], token);
            return;
        }
        using WorkloadPool applicationPool = new(database.ConnectionString, "applications");
        await using MetricTraffic? telemetry = otlp ? new(applicationPool.ConnectionString, cachePort) : null;
        Applications apps = new(applicationPool.ConnectionString, services, telemetry);
        await using ResourceProbe? resources = http ? new(database.ConnectionString) : null;
        await using AgentTraffic? traffic = gateway ? new(hostPool.ConnectionString, resources!.Address, agents, telemetry) : null;
        if (resources is not null) await resources.SeedAsync(devices, token, traffic);
        Hosts hosts = new(hostPool.ConnectionString, agents, traffic, lanes);
        using Probes probes = new(database.ConnectionString, devices, workers.Max(), resources);
        await hosts.InitializeAsync(token);
        await apps.InitializeAsync(token);
        await probes.InitializeAsync(token);
        if (paced)
        {
            await Schedule.MeasureAsync(database.ConnectionString, hosts, apps, probes, workers, token);
            if (traffic is not null) await hosts.VerifyRevocationAsync(resources!, workers.Length, token);
            return;
        }
        using Process process = Process.GetCurrentProcess();
        for (int round = 0; round < workers.Length; ++round)
        {
            token.ThrowIfCancellationRequested();
            await probes.MakeDueAsync(token);
            Storage initial = await Storage.ReadAsync(database.ConnectionString, token);
            TimeSpan initialCpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes();
            int gen2 = GC.CollectionCount(2);
            Stopwatch elapsed = Stopwatch.StartNew();
            await Task.WhenAll(probes.RunAsync(workers[round], token), hosts.RunAsync(round, token), apps.RunAsync(round, token));
            elapsed.Stop();
            process.Refresh();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                round, parallelWorkers = workers[round], elapsed.Elapsed.TotalMilliseconds,
                cpuMs = (process.TotalProcessorTime - initialCpu).TotalMilliseconds,
                allocatedBytes = GC.GetTotalAllocatedBytes() - allocated, gen2 = GC.CollectionCount(2) - gen2,
                process.WorkingSet64, storage = (await Storage.ReadAsync(database.ConnectionString, token)).Since(initial)
            }));
            await probes.VerifyAsync(round, token);
            await hosts.VerifyAsync(round, token);
            await apps.VerifyAsync(round, token);
        }
    }, stop.Token);
    Console.WriteLine(JsonSerializer.Serialize(new { reconciled = true }));
}
finally
{
    SqlTestDatabase.CompleteRun();
}
