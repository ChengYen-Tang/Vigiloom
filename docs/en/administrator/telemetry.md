# Configure the Collector and verify telemetry

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/telemetry.md)

First [create a source and register the application](application.md). This example continues with the Orders API.

The repository's root Compose file does not start a Collector for external applications. For applications with an OpenTelemetry SDK, see the [application environment example](../../../deploy/collector/application.env.example). The following steps use source A in the [two-source Collector example](../../../deploy/collector/isolated-sources.example.yaml). Replace the example hosts and credentials with your own.

| Connection | Configuration |
| --- | --- |
| Orders API → Collector | Use the application settings below. In your secret configuration, set `OTEL_EXPORTER_OTLP_HEADERS` so the outgoing `Authorization` header is `Bearer <source A ingress token>`. The token must match `VIGILOOM_INGRESS_A_TOKEN` on the Collector. |
| Collector → Gateway | Set `VIGILOOM_OTLP_ENDPOINT=https://monitor.example:7043/api/v1/otlp`. Set `VIGILOOM_SOURCE_A_TOKEN` to the source credential issued by Vigiloom. The example exporter adds the Bearer header. |

```dotenv
OTEL_SERVICE_NAME=orders-api
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=https://collector.example:4318
```

The Collector sends OTLP/HTTP protobuf to `/v1/metrics`, `/v1/logs`, and `/v1/traces` under the Gateway endpoint above. Keep the ingress token and the platform source credential separate. The example also includes source B, Collector self-monitoring, and TLS file settings. Configure these sections or remove unused sections and their references before starting the Collector.

Send a few normal requests to the Orders API and wait for one export interval. Under **Health & telemetry sources**, verify that **Latest telemetry** advances. Then open **Health & stability** to check the request count, HTTP error rate, and latency.

The example below shows **Vigiloom.Host** in the **Self** group. Check **Latest telemetry** first, then compare **P95 latency** with **Health history** for the same period. Expand **View data as a table** to inspect individual values.

![Vigiloom.Host showing 2,091 requests, a 0.00% HTTP error rate, P95 latency, the latest telemetry time, and health history](../images/service-health.jpg)

- **Telemetry arrives but health is unknown.** Confirm that the health check is enabled. If the application is behind NAT, verify the URL and allowed target networks from the Observability service's network. Sending OTLP alone does not report health.
- **Health is good but request statistics are empty.** Check the time range, source, service name, environment, and namespace. Verify that the application exports HTTP request metrics. Logs and traces alone may leave request statistics empty.
- **The source changed.** Open **Health & telemetry sources → Relink telemetry source** and choose an unassigned source. Existing history stays with the original application.

---

[Configure application health reports](push-health.md) · [Manage personal access tokens and OTLP credentials](credentials.md)
