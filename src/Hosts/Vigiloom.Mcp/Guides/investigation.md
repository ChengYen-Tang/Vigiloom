# Investigate a service or host incident

Use this when the user asks why something happened. Preserve the original observation window and avoid changing the system while collecting evidence.

## Build a timeline

1. Identify the symptom, impacted resource IDs, timezone, last known good time and first observed failure. When the exact boundary is unclear, take a small window on either side of the reported problem and state the assumption. Compare with a similar healthy interval of the same length.
2. Start with `list_events`. Use `resourceId` or `groupId` as appropriate. Use `recovered` only when you want to restrict the result. For example, to see both unresolved and recovered events call it with the following shape.

```json
{"query":{"resourceId":"<resource-id>","from":"2026-12-01T07:45:00Z","until":"2026-12-01T08:15:00Z","page":1}}
```

3. The timeline accepts up to 31 days and pages 1–20. Narrow the window if the final page still leaves events unexamined. Keep the same scope, filters and timezone. Check `excludeSelf` for platform incidents. Use `query_alerts.list_alerts` to establish episode boundaries and recovery.
4. Follow each lead to its source. Link an application to a host only through `query_applications.list_deployment_links` or explicit deployment evidence. Check whether the link applied at the event time. A shared address behind NAT is insufficient.
5. Once IDs and windows are known, small independent reads can run concurrently. Reuse results. Avoid fetching every device's logs or launching scans for a broad summary.

## Select the next check

| Observation | Evidence to check | What remains uncertain |
| --- | --- | --- |
| Ping failures across several devices | Compare location, outcome and first failure with unaffected devices and Agent heartbeats | A common path or probe may have failed. The switch responsible is unknown. |
| Ping fails while heartbeat and application traffic continue | Check resolved target, adapter and ICMP outcomes | Host availability and ICMP reachability differ. |
| Heartbeat is fresh but logs stop | Compare source status, queue backlog, delivery failures and retention | A quiet source can produce no events. |
| HTTP latency rises | Compare request volume, errors, coverage, slow traces and linked host saturation | Correlation alone cannot establish CPU or network causation. |
| All Self telemetry stops together | Check recent health observations and admin platform health if available | An unavailable monitoring pipeline can obscure otherwise healthy services. |

## Establish confidence

Prefer occurrence time for ordering. Compare received time to identify delayed delivery. Keep event, trace, finding and run IDs for evidence. Group repeated notifications for readability while retaining the number of distinct affected objects. A repeated message can represent multiple real occurrences.

For an authorized administrator, `list_audit_events` can identify configuration changes near the incident. Use its `query.from`, `query.to` and `query.page`. A change before an outage is a lead until supported by other evidence.

Report the impact first, then a chronological list of timestamped observations, the best supported explanation, contradictory evidence, missing coverage and the least disruptive next check. Say when the cause is undetermined. If access fails, identify the failed read and what can still be established without it.
