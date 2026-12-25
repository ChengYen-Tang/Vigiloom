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

Two counters isolate contention seen in the mixed burst results. `PingDueRowLockMs` tracks row lock waits on the Ping due-time index. `HostMetricPageLatchMs` tracks page latch waits on the host metric clustered key. A missing counter is null. Treat negative deltas as a counter reset and repeat the run. Neither counter represents wall time.

Only accept a run with a zero exit code and a final reconciled result. Each round checks the heartbeat epoch and sequence, receipts and metric counts per Agent, retry responses, cursor counts and cumulative request counts and seconds per service, and Ping generations per device. The tool stops on error, cancellation or a 15-minute timeout. After a forced termination, follow the fixture's manifest recovery instructions. Start with the smallest profile and check disk and memory headroom before scaling up.
