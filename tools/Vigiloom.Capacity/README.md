# Mixed capacity probe

Run from the repository root on a dedicated test machine. Use the [SQL isolation fixture](../../tests/Vigiloom.Testing.SqlServer/README.md) with Windows LocalDB or an isolated SQL Server that permits reading the database I/O and index DMVs. It creates a unique database, migrates three schemas and removes the database on exit. Keep the test connection variables unset for LocalDB. Never supply deployment credentials.

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 1 1,1,2,3,1
```

The first argument selects a burst size. The second gives the number of Network workers for each successive burst. Use the first round for warmup. Repeat a sequence in reverse order to check for cold starts, growth and order effects.

|Profile|Agents|Ping targets|Applications|
|---|---:|---:|---:|
|1|100|500|50|
|2|1,000|5,000|500|
|3|5,000|20,000|2,000|
|4|10,000|50,000|5,000|

Every synthetic Agent starts one session. Each round queues a heartbeat, an eight-point CPU batch and an identical retry per Agent (16 lanes), one cumulative HTTP histogram with eight routes per service (8 lanes), and all Ping targets due at once. Workers run the Network scheduler with separate SQL connection pools and a simulated 10 ms successful probe. The catalog is preloaded and verification succeeds locally. No external probes are sent. Rounds start after the preceding round drains and reconciles.

The tool measures SQL and in-process application work. Workers share one process, one SQL database and the host CPU. The application workload starts at the stability writer. It omits HTTP, OTLP parsing, cache, message delivery, UI and cross-machine latency. Profiles are stress inputs. An online fleet estimate also requires representative rates and sustained end-to-end validation.

Each JSON line records a phase or a round. Durations are milliseconds. Agent and application percentiles start when a lane accepts the item. Completion P95 includes waiting for a lane. Probe-to-receipt measures the time from starting the simulated probe to taking the SQL receipt timestamp, before the final commit. It requires synchronized clocks. Drain time includes all writes. CPU and allocations cover the whole load process. Storage reports database-wide changes in used pages (KiB), physical I/O bytes, cumulative write stalls and row lock waits. Checkpoints, counter resets and concurrent waits can affect these values.

Four index counters help interpret the mixed burst results. `PingDueRowLockMs` tracks row lock waits on the Ping due-time index. `PingDueScans` counts range operations including seeks on this index. `PingDueRowLocks` counts row lock requests, including uncontended ones. All activity on the index contributes, including the sampling query. `HostMetricPageLatchMs` tracks page latch waits on the host metric clustered key. A missing counter is null. Treat negative deltas as a counter reset and repeat the run. Cumulative waits can exceed wall time.

Only accept a run with a zero exit code and a final reconciled result. Each round checks the heartbeat epoch and sequence, receipts and metric counts per Agent, retry responses, cursor counts and cumulative request counts and seconds per service, and Ping generations per device. The tool stops on error, cancellation or a 15-minute timeout. After a forced termination, follow the fixture's manifest recovery instructions. Start with the smallest profile and check disk and memory headroom before scaling up.

## Continuous mixed load

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 2 1,1,2,3,1 paced
```

Use the same profiles and inputs, with each worker count lasting 30 seconds. All feeds share the same clock. Allow four seconds for setup. Treat the first window as cold. Subsequent windows include the cost of changing the number of polling workers. For a longer comparison repeat the same count across multiple windows. Keep the SQL clock synchronized with the test host.

* Agent and application arrivals span 300 fixed 100 ms bins per window. Each input waits for its previous round to finish to preserve order. The bounded lanes can fall behind. Queue delay includes this wait and scheduling jitter. The payload is constructed on admission. The Agent byte count covers the serialized metric batch once, before its retry and without headers. The application histogram uses the same event time for all services in a round.
* Ping targets start evenly distributed over 30 whole seconds. Workers poll every second. A scan finishes even when a worker becomes inactive. A new measurement becomes due 30 seconds after its preceding SQL receipt timestamp. Time spent waiting for a scan or a reply accumulates across windows. The tool uses separate SQL pools within one process. It does not terminate a process or test service discovery.
* Every five seconds a sample reports database-visible pending targets, workload SQL sessions, active requests, blocking and process resources. This sampling can line up with periodic arrivals. Use the final reconstructed window counts to cross-check the samples.

Read the results in three steps.

1. Check the exit code and reconciliation. The final check verifies committed data, including all Ping generations and the aggregate attempt count. It does not require every target to have been measured.
2. Check timeliness. `lateFeedRounds` counts Agent and application rounds separately (up to two per window). `pendingAtDeadline` counts targets due strictly before the window boundary without a receipt timestamp by that boundary, including unclaimed work. The timestamp precedes commit. `oldestPendingMs` measures the oldest of these targets. `inFlightOverrunMs` includes the final sampler and the time to finish active work. Polling stops without draining unclaimed targets.
3. Compare `received` and `ideal`, `unmeasuredTargets`, and the number of targets below one measurement per window across the entire run (`missedIdealCadence`). Watch queue age and feed overruns over consecutive windows at a fixed load. Repeated growth indicates a capacity problem. A small cadence shortfall can also arise from the receipt-based schedule. Repeat longer before recommending a deployment size.

### Network to Resources over HTTP

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 2 1,2,3,1 paced-http
```

This variant adds a fourth SQL schema, a separate Resources pool and one loopback Kestrel Resources host. It disables background services and uses ephemeral data protection keys. Seed one address per device, reconcile the entire catalog before timing, then let each active Network worker fetch the catalog on entry and check its revision approximately every 30 seconds. A worker finishes its current scan before leaving. The clients remain allocated during inactive windows.

Each worker uses the production HTTP client to verify leases before the simulated probe and recheck each device during commit. The tool counts device IDs in outbound verification payloads and requires two checks per stored sample per device, with no extra IDs. The single and batch timings run from the client handler to the response headers. They exclude reading and decoding the response body and applying the catalog. HTTP calls have a 15-second timeout. This workload still uses local Agent and application ingestion, simulated ICMP and no transition sinks. It does not test Gateway or deployment discovery.

### Agent reports through Gateway

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 2 1,2,3,1 paced-gateway
```

This adds a loopback Gateway and Host Monitoring server to the HTTP variant. The first devices in the Resources catalog have deep monitoring enabled. The fixture seeds a unique Agent identity and random credential per monitored device. It bypasses enrollment. Gateway authenticates through Resources. Gateway and Host Monitoring share ephemeral data protection keys scoped to this process. Only the three tested POST routes are configured. All SQL pools still use one temporary database.

The session phase opens each queue session through Gateway at concurrency 16. Every 30 seconds each Agent posts a heartbeat, one eight-point CPU batch and an identical replay. Each POST must return HTTP 204 within 20 seconds. The generator uses one reusable client and per-request credentials. Agent latency spans all three requests. The report distinguishes time in a lane from total time since scheduled arrival.

Append a lane count (1–128, default 16) after `paced-gateway` to vary only the Agent report concurrency. The tool reports `busyFraction` as the sum of processing durations divided by elapsed time and configured lanes. It includes waiting on network and SQL work and excludes waiting for scheduled arrivals. High occupancy with increasing queue age calls for a second run with more generator lanes. Check whether backlog shrinks or simply moves to SQL or the server.

After the run the probe checks stored heartbeat sequences and requires one receipt and eight metrics per Agent per window. It then revokes one fixture credential directly in the test database, requires HTTP 401 for that Agent's next heartbeat and checks the SQL totals and sequences again. This verifies enforcement on the next request, excluding administrative revocation events. The application feed still starts at the stability writer. There are no open Agent hub connections, external probes or real host operations.

### Mixed OTLP through Gateway

```powershell
pwsh -NoProfile -File tools/Vigiloom.Capacity/Otlp.ps1 -ProfileId 2 -Workers "1,2,3,1" -Lanes 16
```

Run from the repository root with Docker and the isolated SQL fixture. This wrapper creates a temporary Garnet container on a random loopback port and removes it on exit. Use the wrapper so diagnostic data never goes to a deployment cache. No Docker build is involved.

This extends the Gateway profile with a separate loopback Observability server. The Agent and telemetry clients use separate pools on the same Gateway. Registered non-Self services send OTLP/HTTP protobuf exports through the external metrics route at eight concurrent senders. Each service sends one export per 30-second window, one instance, one cumulative HTTP histogram with eight routes. The Gateway enforces the default network policy and removes authorization and cookie headers. The production receiver resolves each instance and updates SQL and Garnet. No external Collector, TLS, traces, logs or incident worker runs in this profile.

Require HTTP 200, protobuf and no partial rejection. Check each service's SQL cursor count and aggregate totals. After timing stops, read each service's latest metric reception time and corresponding minute from Garnet. Require a complete minute and an instance-bound final export matching the generated protobuf and timestamp. This checks the newest diagnostic sample per service. It does not prove retention of every previous export. Reported OTLP bytes are uncompressed request bodies only.

## Journal bursts and lost delivery responses

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- host-logs 100
```

Choose 1, 10, 25, 50 or 100 records per batch. One hundred synthetic Agents each send 100 small distinct journal messages in source order per burst. Each original batch is immediately sent again through Gateway after the first acknowledgment. Sixteen concurrent senders share loopback Gateway, Resources, Host Monitoring and Operations. All three bursts have the same number of records. The first is cold. P95 is the time for one Agent's 100 records including retries. Body bytes cover original batches only.

A separate final burst sends one batch per Agent. Test middleware on the temporary Operations server aborts the connection as it prepares the HTTP 200 response. Host Monitoring must return 503 for each affected request, with 100 receipts pending and all expected log rows already present. Disable the fault and resend exactly those batches. The reconnect timer measures the resend phase alone. The fault round total also includes checking intermediate state.

After each round compare all log identities with the generated Agent and batch IDs, then read the current burst through the product log reader and compare original text and source per message. Check receipt completion, message IDs, timeline links and security delivery references through the pending outbox. These cross-schema checks run only in the isolated test database outside normal timed bursts. Dispatch workers are disabled, so this measures the durable handoff up to Operations and excludes downstream RabbitMQ and Security consumption. No actual Agent queue, reconnect policy, native journal or Windows event parsing is involved.

## Host metric insert contention

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 3 default metrics 32
```

The profile sets the Agent count only. The last argument sets simultaneous report lanes (1–128). Use `default` for the migrated schema, `sequential` for OPTIMIZE_FOR_SEQUENTIAL_KEY, or `row` for ROW compression. Only the temporary database's HostMetrics clustered key is varied. All other indexes keep their migrated settings. Run variants in both orders in separate processes. Each invocation initializes Host Monitoring, opens sessions, then drives four consecutive bursts directly into its application code. Each Agent sends a heartbeat, eight metric points and an identical retry. Each burst must reconcile before the next starts. Treat the first as warmup.

Compare warm Agent cycles per second and processing P95. The final per-index counters include warmup, reconciliation and any migration effects. Waits are cumulative across SQL sessions. Compare the sum of used KiB across the six indexes as well as the clustered index. This workload excludes Gateway, Ping and rollup maintenance. Do not apply the DDL to a deployment on the strength of a microbenchmark.

## Ping takeover and retention

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- ping-recovery
```

Allow four minutes for this isolated scenario. Two successful waves establish 500 reachable targets. One worker claims 64 leases and stops making progress. The remaining workers measure the other targets with real timeout delays. The probe checks for premature claims before expiry, waits on the SQL clock, then reclaims the exact abandoned set under new generations. A fixed cutoff excludes work that falls due again during the wait. The replacement commits timeout results directly. All late successes from the original owner must be rejected.

Force two further waves of timed-out measurements and two successful waves, with two, three, two and one polling workers respectively. The last wave runs alongside the retention job, with 2,500 expired, already aggregated samples. The probe checks their removal and verifies the live samples, rollup totals and state transitions per device. Wave spacing is compressed except for actual timeout and lease waits. This exercises the SQL protocol without process termination, real ICMP, alert dispatch or a machine failure.

## Message backlog and diagnostic cache

From PowerShell with Linux containers available, run the script below. It uses the same isolated SQL fixture, starts fresh RabbitMQ and Garnet containers on dynamic loopback ports, then removes them and their anonymous volumes. Use the script so the probe never targets an existing broker or cache.

```powershell
./tools/Vigiloom.Capacity/Transport.ps1
```

The probe uses a reserved, non-listening port to refuse connections. It enqueues 512 persistent events in one SQL transaction and checks that an unavailable broker pauses dispatch after one attempt. Switching the connection setting to the test broker must allow one dispatcher pass to confirm the backlog and clear payloads. A separate channel verifies every ID and 512-character payload and acknowledges the messages. A second queue uses a loopback TCP relay to disconnect an established publisher and receiver after the Operations timeline transaction commits, before the consumer acknowledges. The probe queues 256 more events during the outage, requires a single dispatch attempt to leave them pending, then restores traffic on the same port. It requires redelivery of the first ID and reconciles the completed Outbox rows, durable receipts and timeline IDs and summaries. This models one dispatcher and one receiver. It does not impose global ordering on concurrent consumers.

The disconnected cache test measures one optional diagnostic append followed by three groups of 750 reception lookups (250 services × three signals). It uses a separate connected writer and reader for the healthy case. After warmup, eight lanes write and read back 128 exports per size. Each export contains 1, 16 or 64 diagnostic records with distinct instance IDs and 512-byte payloads. Timings include payload creation and validation. The probe uses synthetic bytes without parsing OTLP. The final check disconnects a live cache client, confirms an optional read returns no timestamp, then verifies a fresh write through that same client from an independent reader. Both TCP interruptions leave the temporary servers running. They test network recovery, not loss of server storage.

## Public Ping reads

Run a separate read-only workload on 1,536 seeded devices in one public group.

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- public-ping
```

The probe hosts Gateway and Network on loopback with ephemeral ports and only the tested YARP route. A minimal Resources HTTP host runs the production publication queries against the same isolated database through a separate SQL pool. Workers and telemetry export are disabled. The Network clock stays at the sample time so startup and longer runs cannot stale the synthetic measurements. Durations come from a monotonic stopwatch. This process raises the test client's rate limit to 10,000 requests per minute to fit 9,472 single-device reads. Production limits are unchanged.

* Single-device requests traverse Gateway. Warm up with 256 requests at concurrency 4, then alternate concurrency 16 and 64 three times, 1,536 requests per round.
* Page requests use Network's internal 50-device endpoint directly. Rotate 64 overlapping pages. Warm up with 32 requests at concurrency 2, then alternate concurrency 8 and 32 three times, 384 pages per round.
* Each result must match the device, name, order, health, unique latency and timestamp. The probe checks two policy lookups per requested ID, counting IDs within multi-device calls. A check failure, HTTP error or three-minute deadline invalidates the run.
* The JSON line following each round gives total policy calls, checked IDs, CPU milliseconds and allocated bytes per request. CPU and allocations include client and server code in the same process and exclude SQL Server. Repeat in alternating order on both revisions with the same Release harness. Compare medians within each concurrency level and inspect the slowest round separately.

## Workspace notifications

Run the following in a fresh PowerShell process. Only use a dedicated, empty Garnet instance because the relay publishes to the same topic on all environments.

```powershell
$cache = docker run -d -p 127.0.0.1::6379 ghcr.io/microsoft/garnet:2.2.14 --memory 128m --page 4m --index 8m
if ($LASTEXITCODE -ne 0 -or $cache -notmatch '^[0-9a-f]{64}$') { throw 'Could not start temporary Garnet' }
try {
    $env:VIGILOOM_CAPACITY_GARNET = docker port $cache 6379/tcp
    if (!$env:VIGILOOM_CAPACITY_GARNET) { throw 'Missing port' }
    dotnet test tests/Vigiloom.Web.Tests -c Release --filter 'FullyQualifiedName~WorkspaceFanoutTests|FullyQualifiedName~WorkspaceChangesTests|FullyQualifiedName~PublicStatusStreamTests' --logger 'console;verbosity=detailed'
    if ($LASTEXITCODE -ne 0) { throw 'Web tests failed' }
} finally {
    Remove-Item Env:VIGILOOM_CAPACITY_GARNET -ErrorAction SilentlyContinue
    docker rm -f -v $cache
}
```

Warm up the listener subscription and wait for every loopback HTTP stream to report ready. The first wave times 50,000 in-process marks combined into one publication at publisher startup. The next wave marks two different areas immediately after the last client receives the first wave. Verify both messages on every stream, alternating administrator and read-only claims. A mismatch or a 45-second timeout fails the test. Repeat three times per revision with the same test files. This measures two relays and the Web SSE endpoint with injected roles. It excludes login, Gateway, browser refresh and rendering.

## Agent WebSocket admission

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- channels 1000 64 0 2
```

Arguments are the number of simulated Agents (1–1,000), parallel connection attempts (1 through the Agent count), spread of heartbeat starts in milliseconds (0–30,000), and HostMonitoring replicas (1–3). Use 100, 500 and 1,000 connections with 64 lanes. Compare 1, 2 and 3 Hosts with zero spread and one Host with 1,500 ms spread. Repeat in reverse order. Between invocations allow loopback sockets in TIME_WAIT to drain. Each channel opens a client and a proxy connection. Leave room for a full reconnect and the SQL and Resources traffic. Stop before exhausting ephemeral ports or available memory.

Each run establishes queue sessions, connects every client via Gateway using WebSockets and sends one minimal heartbeat per connection from a common start signal. It disconnects all clients, reconnects them and repeats with the next sequence. Each Host runs a separate loopback Kestrel application with its own SQL pool. All share one isolated database and Resources service. Require the expected channel total and participation by each Host when there are enough clients. The run checks every Agent's persisted epoch and sequence after each round. It revokes one Agent in round two and checks for 401 both on the established channel and at a new WebSocket handshake, then verifies the sequence again.

Read `replies` before interpreting `reconciled`. A 429 is a rejected hub invocation. The probe retries those once at 16 lanes to verify recovery. The deployed Agent waits for its next heartbeat period. Other initial reply codes besides 204 and 429, failed retries, dropped connections and a five-minute overall timeout fail the run. Invocation percentiles include rejections and exclude scheduling lag and retries. CPU, GC and memory cover clients and all web applications in one process. Peak working set is cumulative. This exercise excludes full Agent payloads, TLS, cross-machine latency and long-lived idle connections.

## Sustained mixed load and storage counters

```powershell
pwsh -NoProfile -File tools/Vigiloom.Capacity/Otlp.ps1 -ProfileId 2 -Workers '1,1,1,1,1,1,1,1,1,1' -Lanes 16
```

Use the first 30 s window for cold observation and nine further windows to check for accumulating lag. Repeat on a new fixture. Verify reconciliation, missed feed deadlines, oldest outstanding Ping age and the gap from ideal cadence separately. Under the current scheduling policy each target becomes due one interval after receipt. An evenly spaced initial schedule will drift with probing, queuing and polling time. Compare the final generation counts with actual probes, SQL samples and rollups.

The test SQL login needs access to the test database log usage DMV as well as the I/O and index counters. `storage.WrittenBytes` covers all fixture database files, including `storage.LogWrittenBytes`. These are cumulative physical writes during measurement and drain. The periodic `logSizeBytes` and `logUsedBytes` report allocated and occupied log space after setup. Sampling every five seconds can miss peaks and reuse between samples.

The paced probe also samples cumulative process socket counters relative to the start of the window sequence. Missing baselines or counters produce null. Counters update roughly once per second and are read after SQL sampling, so their endpoints can differ from the printed schedule times. They include both ends of in-process loopback traffic and any measured socket traffic to external dependencies. Do not add sends and receives to estimate network bandwidth, attribute them to one service or substitute them for measured interface traffic on a deployment.

## Speed lease recovery and contended administration

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- speed-recovery
```

Use LocalDB or an isolated server that exposes the test sessions in `sys.dm_exec_requests`. The command creates three Network applications with separate SQL pools and disabled hosted services. It calls their production settings and queue services directly. It holds the settings lock, waits for a blocked SQL request and cancels the writer. It then submits 16 administrator edits using the same version. Require one matching setting and exactly one matching audit event in the outbox.

The schedule is forced due once per round with 1, 2, 3 and 1 participating queues. Require one accepted request and one lease in each round. In the third round advance only that lease's expiry into the past in the temporary database. A different participant recovers the interrupted run and is the sole worker for the fourth round. Require the stale owner to fail both continuation and completion while the new job is running. Verify three successful synthetic measurements and one interruption. The probe does not invoke Hangfire or a public speed provider, wait for a real timeout, or deliver the audit to the broker.

## Concurrent Host history and retention

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 2 serial maintenance 16
dotnet run -c Release --project tools/Vigiloom.Capacity -- 2 overlap maintenance 16
```

Run both orders on fresh databases. Profiles 1–4 select 100, 1,000, 5,000 or 10,000 Agents. The last argument bounds simultaneous writers. Each of three bursts uses the same heartbeat, eight CPU points and identical retry as the insert probe. The fixture ages wave one by 25 hours, adds wave two, then runs the production rollup job. Wave three includes eight concurrent history readers covering every device once. Only retention timing varies. In `serial` it starts after the writers and readers finish. In `overlap` it starts alongside them. Check the pending writer flags and pages completed during cleanup before interpreting the result. They measure application overlap, not individual lock lifetimes.

The jobs run directly with their production batch and time limits. The probe checks heartbeat sequences, durable receipts, device ownership, retained sample counts, aggregate counts and sums. The final rollup must drain the remaining wave. A failure to drain within one invocation is a failed capacity check even if a later scheduled invocation might catch up.

Compare the registration index separately from the other inbox indexes. The first checkpoint follows session creation, before the first batch creates inbox rows. Used and reserved KiB come from partition statistics. Leaf counters count SQL index operations across partitions, including the fixture's timestamp edits. They can reset if the SQL engine evicts metadata. Compare physical log bytes per phase separately from occupied space. The mixed phase excludes initial registration and includes retention. The fixture uses a single CPU series per Agent and does not reproduce a full day of resident metrics.

## Five minutes of expired Host metrics

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 2 retention
```

Use profiles 1–4. Each fresh database starts with eight live CPU points and one receipt per Agent through the application. After rolling up the live data, the fixture bulk loads ten already aggregated batches of eight expired points per Agent into one UTC five-minute interval. It adds the corresponding rollups and issues a checkpoint in the temporary database. Only the live batch has a receipt. This isolates the scheduled cleanup cost from ingestion, competing rollups and network delays.

A first pass with pending samples fails the single invocation capacity check. The probe calls the same job again immediately if needed to measure recovery, up to five passes total. The last reconciliation checks fresh receipts, samples and rollup counts after all passes. Both production jobs now run every minute with a 45-second loop budget. A batch already started may finish past that deadline. The five-minute profile models accumulated work.

Use `2 retention-minute` to seed one minute of expiry and one already aggregated live burst. Use `2 maintenance-minute` to overlap expiration with aggregation of two live bursts. Change the profile number to test other sizes. Both one-minute modes still expire one rollup per Agent, representing a bucket boundary. The combined timer and log counters include both jobs. A single pending live sample fails reconciliation. The probe invokes application code directly and excludes scheduling overhead.

Space checkpoints include used and reserved pages of both metric tables with all their indexes. Pages can remain allocated after rows are deleted. They do not measure operating system free space. Log size covers the entire temporary database. Compare start, finish and sampled peak occupation (roughly 500 ms plus query time between samples) with bytes written during each job. Short peaks may be missed. Log file allocation includes growth during setup.

## Hangfire scheduling cost

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- schedule-cost
```

Use an isolated fixture with one lightweight Hangfire worker. The probe manually triggers the real recurring retention job against empty metric tables. It checks for succeeded jobs with expiration timestamps at 288 and 1,440 executions, the respective daily counts at five-minute and one-minute cadence. Compare the difference in used and reserved pages of the Hangfire schema and database log bytes written since baseline. The compressed timeline omits natural expiry, periodic scheduler scans and any competing jobs. These are costs for a day's worth of successful work before expiry, not a measurement of permanent daily growth.

## Busy metric maintenance

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 3 busy maintenance 16
```

Use the same fixture as [concurrent history](#concurrent-host-history-and-retention), but roll up only the expired wave before submitting the first live wave. This leaves eight unprocessed points per Agent when history reads, live uploads with retries, rollup and retention start together. The final drain processes live arrivals missed by the concurrent pass. Inspect both maintenance timers, in-flight writer flags and completed pages alongside upload and read P95 before interpreting the comparison. Require the same final exact per-Agent counts and sums.

## Storage for a day of Host metrics

```powershell
dotnet run -c Release --project tools/Vigiloom.Capacity -- 1 storage-day
dotnet run -c Release --project tools/Vigiloom.Capacity -- 1 storage-varying
```

Run separately. Only profile 1 is accepted to limit test disk consumption. Use a fresh database for each run. Both model 100 Agent sessions with eight CPU points every 30 seconds. The first uses a constant 42%. The second uses uniformly distributed doubles from a generator seeded with 42 to stress compression. Neither models a specific customer's readings. UUIDs are generated at backfill time, so their time distribution and page compression can differ from live data.

The probe bulk loads already aggregated samples in time order and generates one rollup for each Agent per five-minute bucket. At 1, 6, 12 and 24 hours of synthetic timestamps, require exactly 96,000 points and 1,200 rollups per hour, each rollup covering 80 samples. Inspect the used and reserved KiB for each index. The clustered primary key contains the data. Sum the remaining indexes separately. Reserved pages include used pages.

This measures the footprint of two tables after backfill. It excludes receipt storage, additional dimensions, scheduler load, natural expiry, in-flight rollups, concurrent writes and the transient log required for a real ingestion cycle. Use the maintenance probes for write volume and backlog. Do not use backfill runtime as an ingestion benchmark.
