# Diagnose network reachability and speed

## Identify the path

Resolve the device with `list_devices`. Read `query_devices.get_device` for addresses and followed adapters, then `query_ping.get_ping_status` with `deviceId`. For each target record its configured address, resolved address, measurement location, last measurement and state. Keep separate series for separate targets and locations. A DNS change or adapter change can split an otherwise continuous history.

## Check history

For `query_ping.list_ping_history`, call `query_ping` with the following shape. Replace the example target and location with actual values. Use UTC boundaries aligned to five minutes, a positive span of at most seven days and pages starting at 1.

```json
{"list_ping_history":{"query":{"deviceId":"<device-id>","from":"2026-12-01T08:00:00Z","to":"2026-12-01T09:00:00Z","target":"<target>","location":"<location>","page":1}}}
```

To follow an adapter, set `adapterId` and send `target: null`. With no adapter, a null target selects legacy samples. Check the returned options and truncation flag for historical targets. Split longer requests on aligned boundaries. If you widen the requested range for alignment, disclose it and exclude out-of-window samples from exact totals.

- For recent events compare occurrence and receipt time. Separate timeout, unreachable, DNS, permission and monitor errors. Report the observed failed-attempt fraction with its denominator. A permission error does not establish packet loss on the wire.
- Use raw items or rollup buckets for each interval. Never count both. Compute success rate as summed successes / summed attempts. Report missing coverage if attempts are zero. For latency use samples with actual measurements. Do not average bucket averages without the contributing sample counts. Flag pending rollups, overflow or partial coverage.
- Compare other targets from the same location before attributing a failure to the device. Verify Agent and application evidence independently. Ask an administrator for the active thresholds if the state and most recent probe appear inconsistent.

## Explain a gap in speed results

Call `query_speed_tests.list_speed_tests` with `query.from` and `query.to` in UTC, up to 31 days. Use `sort` of `time`, `download` or `upload`. Check the earliest available time, pagination and whether the trend is truncated. Use `query_speed_tests.get_speed_test` with the selected `runId` for provider, server, diagnostic code, timeout and byte count.

Distinguish a missing run from one that started and failed. Show download and upload together in Mbps, paired by run ID and time. Keep available partial measurements labelled with the run state. Leave absent directions empty. Compare equivalent locations and servers. A container's measurement describes its own network path. It cannot establish a remote host's Internet capacity.

## Administrator actions

- Read `read_network_settings.get_ping_settings` or `read_network_settings.get_speed_settings` before changing anything. Check the actual interval, failure and recovery conditions, automatic setting and next due time as applicable. For example, call `read_network_settings` with `{"get_speed_settings":{}}`.
- Apply requested changes with `configure_network.update_ping_settings` or `configure_network.update_speed_settings`. Preserve unrelated values and the current version. Read back. Confirm before using `cancel_speed_test` and verify the final state by run ID.
- For missing schedules use the operations guide. Triggering the recurring job can still run its normal due checks. Inspect history for a new run before claiming that a speed test ran.
