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

Send a few normal requests to the Orders API and wait for one export interval. Under **Health & telemetry**, verify that **Latest telemetry** advances. Then open **Health & stability** to check the request count, HTTP error rate, and latency.

The example below shows **Vigiloom.Host** in the **Self** group. Check **Latest telemetry** first, then compare **P95 latency** with **Health history** for the same period. Expand **View data as a table** to inspect individual values.

![Vigiloom.Host showing 2,091 requests, a 0.00% HTTP error rate, P95 latency, the latest telemetry time, and health history](../images/service-health.jpg)

**Health history** opens on the last hour. Select 6, 12 or 24 hours, or 7 days, to widen the window. Each segment spans the time spent in that state. Availability is healthy time divided by time with a known state. Data coverage is known time divided by the entire window. Consecutive degraded and unhealthy intervals count as one incident. Time affected uses hours, minutes and seconds. If the entire window is unknown, availability, incident count and time affected show a dash.

Expand **Recent health checks** to inspect individual results, newest first, 50 per page. Paging keeps the end time fixed. Select the range again to see new results. HTTP probes and pushed reports follow the **Health history** retention setting, which defaults to 365 days. The HTTP statistics and P95 chart above always cover the last 30 minutes.

- **Telemetry arrives but health is unknown.** Confirm that the health check is enabled. If the application is behind NAT, verify the URL and allowed target networks from the Observability service's network. Sending OTLP alone does not report health.
- **Health is good but request statistics are empty.** Check the time range, service name, environment, and namespace. Verify that the application exports HTTP request metrics. Logs and traces alone may leave request statistics empty.

## Restrict telemetry sources

In **Platform settings → Observability and retention → OTLP reception**, select **Custom** to restrict incoming traffic. You can also search for `OTLP` in platform settings. Enter one IPv4 address, IPv6 address or CIDR per row, such as `192.0.2.15` or `2001:db8::/48`. Save at least one valid entry. Switching back to **Allow all** (the default) keeps the last saved list.

Use the address seen by the Gateway, usually the outbound IP of the NAT or Collector. If a reverse proxy sits in front of the Gateway, set the Gateway's `Vigiloom:Gateway:TrustedProxies` only to proxies that overwrite or append the client address correctly. The Gateway trusts one hop. Keep Observability off the public network.

Each Gateway caches the policy for up to five seconds. External OTLP requests receive 403 for a denied source or 503 if a valid policy is unavailable. Internal Self telemetry, application registration, push health reports and outbound HTTP checks are unaffected.

To confirm that errors were stored, see [Investigate application errors and exceptions](evidence.md).

---

[Configure application health reports](push-health.md) · [Manage personal access tokens](credentials.md)
