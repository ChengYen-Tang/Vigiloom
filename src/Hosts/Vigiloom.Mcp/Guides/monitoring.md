# Review monitoring status

Use this for a health summary, an on-call handover or a question about which objects are affected. Begin with the requested scope. A specific device question can go straight to `list_devices`.

## Select the right population

1. For the default workspace call `get_workspace` with `{}`. It excludes Self. If the user means Vigiloom's own services, use `list_groups` with `{"page":1,"search":"Self"}`, identify the system group by `isSelf` and pass its ID as `groupId`. For an estate-wide report including Self, show both scopes and deduplicate overlapping members by resource type and ID.
2. For a named group, page through `list_groups`, check exact matches, then call `query_groups.get_group`. Compare membership using `query_groups.list_group_devices` and `query_groups.list_group_services`. With these membership operations, omitting the group means ungrouped objects. Pass the actual group ID to avoid that selection.
3. Resolve ambiguous device names by address and membership. Use `query_devices.get_device` and `query_devices.list_device_groups`. For services page through `list_applications` and compare environment and identity. Reuse IDs from the same deployment. Names can repeat or change.

## Read the summary and drill down

After selecting a group, call `get_workspace` with `{"groupId":"<group-id>"}`. Use `query_alerts.list_workspace_alerts` for Ping and application incidents within 31 days. Pass the following arguments to `query_alerts`, substituting the actual ID and time window.

```json
{"list_workspace_alerts":{"groupId":"<group-id>","from":"2026-12-01T08:00:00Z","until":"2026-12-01T09:00:00Z","page":1}}
```

- Report Ping, Agent and application health separately. Use returned totals and healthy counts. Highlights can be a subset. Preserve unknown counts and show when a source was last observed. Do not derive health by subtracting alerts from total objects.
- For a specific outage, use `list_events` with `query.groupId`, then the investigation guide. For alert episodes use `query_alerts.list_alerts`. For notification records use `query_alerts.list_notifications`. These two take a nested `query` with `page` and optional `start`, `end` and `source`. A notification and its triggering event can have different times.
- `query_groups.get_group_latency` supports 1 or 24 hours and reports five-minute averages across publicly visible devices. A private device can be absent even in an administrator's report.

## Reproduce what visitors see

Use the authenticated `query_published_status` tool for the public projection. Begin with `query_published_status.list_published_groups` and `query_published_status.get_published_summary`. Select the same group for `query_published_status.list_published_devices` and `query_published_status.list_published_applications`. Drill into `query_published_status.get_published_latency` for up to seven UTC days, `query_published_status.get_published_health` for up to 90 UTC days, or `query_published_status.get_published_health_periods` for at most one UTC day. Check the actual public projection before reporting visibility. Never fill a public report with private fields from an administrator query.

## Answer format

Lead with the selected group and observation time. Give one line per signal with healthy / total, unknowns and the most recent change. List affected objects, ongoing vs recovered episodes and the next useful check. If data is incomplete, explain exactly which source or page is missing.
