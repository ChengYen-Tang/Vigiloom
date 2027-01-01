# Analyze applications, instances and telemetry

## Resolve the service

Page through `list_applications`. Match display name, namespace, service key and environment where available. Read `query_applications.get_application` with `id` for current collection state and telemetry timestamps. Use `query_applications.list_application_instances` for the instance ID and retirement status, and `query_applications.list_deployment_links` with `serviceId` for explicit host associations. The application ID is distinct from a deployment link, an instance ID, an IP address and a trace ID.

## Explain an unhealthy or unknown status

1. Use `query_application_health.get_application_health`. Preserve the reported aggregate state, participant count, unknown participants and reasons. A degraded service can have only some instances affected. Unknown can mean unconfigured, disabled, waiting, expired or invalidated evidence.
2. Inspect `query_application_health.list_health_observations` for the check outcome and time. A timeout, denied destination, transport failure or invalid response has a different meaning from an application reporting unhealthy. Compare the affected instance with its peers.
3. Use `query_application_health.get_application_health_history` for the incident interval. Report availability with coverage. Never treat unknown time as successful observation. Use `query_application_health.list_application_incidents` for recorded stability episodes. Check the evidence window around each episode.
4. Administrators can compare `read_health_checks.list_health_targets` with `read_health_checks.list_latest_health_checks` and `read_health_checks.get_health_target`. HTTP probes require a reachable configured destination. Push targets depend on reports. A telemetry sender behind NAT need not be reachable at its observed address.

For the latest check per target, omit both time bounds. To page through individual checks call `query_application_health` with the input below. Use UTC intervals of at most seven days, following hasMore with the same bounds. For dependencies inspect checkedAt and dependenciesStale on the instance. Never describe a stale or missing dependency check as current.

```json
{"list_health_observations":{"id":"<application-id>","from":"<start-utc>","to":"<end-utc>","page":1}}
```

## Follow a slow or failing request

Use `query_application_telemetry.get_application_metrics` with actual UTC times. The end argument here is `to`, while monitoring exports use `until`.

```json
{"get_application_metrics":{"id":"<application-id>","from":"<start-utc>","to":"<end-utc>"}}
```

Compare request counts, errors and latency against a similar healthy window. Include the request denominator. Insufficient traffic, incomplete histograms or missing metrics can prevent a valid rate or percentile. Omit CPU or memory conclusions when there are no such measurements.

Use `query_application_telemetry.list_application_traces` for the narrowest relevant window, then correlate `query_application_telemetry.list_application_logs` with the same service, instance and trace ID. Use this shape for the log query.

```json
{"list_application_logs":{"id":"<application-id>","from":"<start-utc>","to":"<end-utc>","traceId":"<32-hex-trace-id>","page":1}}
```

Preserve the original trace ID. Check count, truncation and retention before concluding a trace is missing. Summaries may outlive detailed data. A single failed request does not by itself establish a sustained service outage. Quote only minimal, redacted evidence.

## Diagnose absent telemetry

Compare timestamps separately for metrics, logs, traces and health. A working health probe can coexist with missing OTLP. Check stopped collection, archived state, retired instances, registration and transport. With administrator access inspect `read_application_setup.get_application_registration`, `read_application_setup.list_managed_instances` and `read_application_setup.get_telemetry_rejections`. Rejection counts alone may cover multiple sources. Correlate them with the requested time and evidence before assigning blame. Do not change network policy or create a second registration as a diagnostic shortcut.
