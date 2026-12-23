# Send OTLP and verify telemetry

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/telemetry.md)

[Register the application](application.md) first. To send OTLP/HTTP protobuf directly to the Gateway, configure the SDK with these values.

```dotenv
OTEL_SERVICE_NAME=orders-api
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production,service.instance.id=orders-01
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=https://monitor.example:7043/api/v1/otlp
```

Give each replica its own `service.instance.id`, such as `orders-02` for a second instance. Enable the OpenTelemetry exporters for the signals you need.

The SDK appends `/v1/metrics`, `/v1/logs` or `/v1/traces`. No Vigiloom token is required. Limit access to trusted senders. Matching a registered identity does not authenticate the sender.

If you use a [Collector](../../../deploy/collector/README.md), point the SDK at its receiver and set `VIGILOOM_OTLP_ENDPOINT` on the Collector to the Gateway URL above. The example requires a separate ingress token between the SDK and the Collector only. Root Compose does not start an external Collector.

Send a few normal requests to the Orders API and wait for one export interval. Under **Health & telemetry**, verify that **Latest telemetry** advances. Then open **Health & stability** to check request count, HTTP error rate and latency. Expand **View data as a table** below the P95 chart to inspect individual values.

<a id="health-history"></a>

## Review health history and individual checks

In **Applications**, select the application and open **Health & stability**. Under **Health history**, choose the last 1, 6, 12 or 24 hours, or 7 days. The default is 1 hour. The HTTP statistics and P95 chart above always cover the last 30 minutes.

![Seven days with 84 healthy hours, 42 degraded or unhealthy hours, and 42 hours of unknown status](../images/service-health.jpg)

The example covers 168 hours. Check **Data coverage** before interpreting **Availability**.

| Metric | How to read this example |
| --- | --- |
| Data coverage 75% | The state was known for 126 hours. The 42 hours in gray are unknown. |
| Availability 66.67% | The application was healthy for 84 of the 126 known hours. Unknown time is excluded from the denominator. |
| Incidents 1 | The application went from degraded (yellow) to unhealthy (red) without recovering in between. This counts as one incident. |
| Time affected 42:00:00 | The degraded and unhealthy intervals total 42 hours. |

When the entire window is unknown, coverage is 0% and the other three metrics show a dash. Expand **Recent health checks** to inspect individual results, newest first, 50 per page. Paging keeps the end time fixed. Select the range again to see new results.

Administrators can set **Platform settings → Observability and retention → Data retention → Health history**. The default is 365 days for HTTP probes, application health reports and health state intervals. After changing the number of days, select **Preview changes** to review the affected record counts, then **Confirm changes**.

## Troubleshoot missing data

- **Telemetry arrives but health is unknown.** Confirm that the health check is enabled. If the application is behind NAT, verify the URL and allowed target networks from the Observability service's network. Sending OTLP alone does not report health.
- **Health is good but request statistics are empty.** Check the time range, service name, environment, and namespace. Verify that the application exports HTTP request metrics. Logs and traces alone may leave request statistics empty.

## Restrict telemetry sources

In **Platform settings → Observability and retention → OTLP reception**, select **Custom** to restrict incoming traffic. You can also search for `OTLP` in platform settings. Enter one IPv4 address, IPv6 address or CIDR per row, such as `192.0.2.15` or `2001:db8::/48`. Save at least one valid entry. Switching back to **Allow all** (the default) keeps the last saved list.

Use the address seen by the Gateway, usually the outbound IP of the NAT or Collector. If a reverse proxy sits in front of the Gateway, set the Gateway's `Vigiloom:Gateway:TrustedProxies` only to proxies that overwrite or append the client address correctly. The Gateway trusts one hop. Keep Observability off the public network.

Each Gateway caches the policy for up to five seconds. External OTLP requests receive 403 for a denied source or 503 if a valid policy is unavailable. Internal Self telemetry, application registration, push health reports and outbound HTTP checks are unaffected.

To confirm that errors were stored, see [Investigate application errors and exceptions](evidence.md).

---

[Configure application health reports](push-health.md) · [Manage personal access tokens](credentials.md)
