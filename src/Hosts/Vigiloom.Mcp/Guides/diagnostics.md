# Diagnose Vigiloom itself

Use this when the platform appears broken, including missing data, a stale page, failed upgrades, an unhealthy Self group or a failing MCP request. For a monitored workload incident, use `vigiloom://guides/investigation`. Keep diagnosis read-only. Never restart services, run jobs, change settings, run migrations or replay a write to reproduce a failure.

## Establish the symptom

1. Record the action, expected and observed results, first failure and last known good time in UTC. Clarify timezone only if ambiguous. Identify the deployment, release or commit, client, role, selected group, filters and affected scope. Ask only for missing details that change the next check.
2. For reports of data loss, first check retention, UTC boundaries, sampling, pagination and the last successful ingestion. Distinguish an absent record from a record hidden by role or scope. Compare one affected target with a healthy peer or an earlier healthy interval. Distinguish one browser, one instance, a whole service and multiple services. Note recent upgrades or configuration changes without assuming causation.
3. Use the current `tools/list` and only the permissions available. If the MCP connection itself fails, go to **Outside MCP**. If one read fails, record the failing stage, error category and timestamp, then use independent evidence.

## Trace the first failing step

- **Self and dependencies.** Page through `list_groups` to find `isSelf=true`. Pass its ID to `get_workspace` with `{"groupId":"<self-group-id>"}`. Omitting it excludes Self. Use `query_groups.list_group_services` with that group ID to resolve the application ID. Compare `query_application_health.get_application_health`, `query_applications.list_application_instances` and `query_application_health.list_health_observations`. Record fresh, stale, unknown and retired instances separately. Report a dependency failure only if the observation names it. A probe timeout with no details leaves dependency status unknown.
- **Timing.** Use `list_events` for the same group and window, including recoveries. Start with a few minutes around the failure. For example, replace the placeholders and times in this input.

```json
{"query":{"groupId":"<self-group-id>","from":"2026-12-01T07:55:00Z","until":"2026-12-01T08:05:00Z","excludeSelf":false,"page":1}}
```

- **Request path.** Compare Gateway, Web or MCP, then the affected backend. Use `query_application_telemetry.list_application_logs` and `query_application_telemetry.list_application_traces` for a narrow interval. Join by trace ID only where available. Check coverage, retention and later pages. See `vigiloom://guides/observability` for argument shapes. Keep timestamps and correlation IDs locally.
- **Jobs and ingestion.** If authorized, call `read_platform_status` with `{"get_platform_health":{}}`. Check its observation time, database, scheduler, worker and Agent intake signals. For missing scheduled output, compare `read_platform_status.get_jobs` with the last scheduled run and the actual output using `vigiloom://guides/operations`. A successful trigger alone does not establish that the work completed.
- **Missing host data.** Check `query_devices.get_agent_status` and `query_host_logs.get_host_log_status` for the same device. Compare heartbeat, source permissions, collection, queue and last accepted batch. For missing application data check the collection state and last telemetry separately from HTTP probe health. A quiet source or expired history can also yield an empty result.
- **Stale UI.** Compare the page and a fresh read at the same time, scope and permissions. Record whether navigation or a refresh changes the result, without discarding unsaved edits. Check for disconnected live updates. Distinguish an empty result from a failed request, a permission denial and a stale view.

## Outside MCP

Use only authorized access to the affected installation. If you lack it, give the operator the smallest applicable check. Never request a PAT, a full environment file, raw HTTP headers or an unfiltered diagnostic dump.

- For MCP failures, identify the last successful step among Gateway connectivity, TLS, `initialize`, `tools/list`, `resources/list`, `resources/read` and the tool call. Check the configured Gateway URL ending in `/mcp`, MCP access on the PAT, expiry and effective role. Record client version, HTTP status or JSON-RPC error code. If tools work but resources are missing, check client support and reconnect after an upgrade. Do not disable TLS checks.
- For Docker, confirm the deployment directory and project before reading status. Use `docker compose` from that directory with the deployment’s original `COMPOSE_FILE` selection. Check `config --services` before requesting logs. External SQL Server, RabbitMQ or Garnet will have no local container. Append `ps -a` and `images` separately. If a tag is `latest`, record an available image ID or digest. For one affected service append, for example, `logs --timestamps --since 10m --tail 80 vigiloom-mcp`. Adjust the interval to the incident and inspect locally. Avoid full `config` or `inspect` output.
- Successful `migrator` and bundled `sql-init` containers normally exit with code 0. External SQL has no `sqlserver` or `sql-init` container. A nonzero migration exit warrants checking its first error and database access before downstream symptoms. For standalone deployments inspect the configured service manager and the affected service's local logs.
- If Observability itself is unavailable, its missing observations cannot confirm a wider outage. Compare local service status and timestamps with Gateway responses. Report which checks remain unavailable.

## Return a diagnosis

Give the impact, UTC window, confirmed evidence, first observed failing step, competing explanations and one next check that distinguishes them. State what remains unknown and whether recovery was observed. If a product defect is plausible or the user asks to report it, read `vigiloom://guides/issues` and prepare a separate public-safe draft. Diagnosis alone never authorizes publication.
