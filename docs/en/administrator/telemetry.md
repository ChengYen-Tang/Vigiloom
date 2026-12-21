# Configure the Collector and verify telemetry

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/telemetry.md)

[Register the application](application.md) first. To send OTLP/HTTP protobuf directly to the Gateway, configure the SDK with these values.

```dotenv
OTEL_SERVICE_NAME=orders-api
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=https://monitor.example:7043/api/v1/otlp
```

The SDK appends `/v1/metrics`, `/v1/logs` or `/v1/traces`. No Vigiloom token is required. Limit access to trusted senders. Matching a registered identity does not authenticate the sender.

If you use a [Collector](../../../deploy/collector/README.md), point the SDK at its receiver and set `VIGILOOM_OTLP_ENDPOINT` on the Collector to the Gateway URL above. The example requires a separate ingress token between the SDK and the Collector only. Root Compose does not start an external Collector.

Send a few normal requests to the Orders API and wait for one export interval. Under **Health & telemetry sources**, verify that **Latest telemetry** advances. Then open **Health & stability** to check the request count, HTTP error rate, and latency.

The example below shows **Vigiloom.Host** in the **Self** group. Check **Latest telemetry** first, then compare **P95 latency** with **Health history** for the same period. Expand **View data as a table** to inspect individual values.

![Vigiloom.Host showing 2,091 requests, a 0.00% HTTP error rate, P95 latency, the latest telemetry time, and health history](../images/service-health.jpg)

- **Telemetry arrives but health is unknown.** Confirm that the health check is enabled. If the application is behind NAT, verify the URL and allowed target networks from the Observability service's network. Sending OTLP alone does not report health.
- **Health is good but request statistics are empty.** Check the time range, source, service name, environment, and namespace. Verify that the application exports HTTP request metrics. Logs and traces alone may leave request statistics empty.
- **The source changed.** Open **Health & telemetry sources → Relink telemetry source** and choose an unassigned source. Existing history stays with the original application.

---

[Configure application health reports](push-health.md) · [Manage personal access tokens](credentials.md)
