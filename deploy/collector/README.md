# Collector configuration example

`isolated-sources.example.yaml` is an example for OpenTelemetry Collector Contrib **0.164.0**, not an automatic installer. It has two authenticated inputs that forward to the same Vigiloom Gateway.

## Set up the example

1. In **Applications → Add application**, register each application using its service name, environment and optional namespace. Register the Collector itself as `vigiloom-collector` in `monitoring` to collect its metrics.
2. Set `VIGILOOM_OTLP_ENDPOINT` to the Gateway URL followed by `/api/v1/otlp`. Set `VIGILOOM_COLLECTOR_METRICS_ENDPOINT` to that same URL followed by `/v1/metrics`. Neither exporter needs a Vigiloom token.
3. Set separate `VIGILOOM_INGRESS_A_TOKEN` and `VIGILOOM_INGRESS_B_TOKEN` secrets for the two Collector inputs. Give each application only its own input token.
4. In **Platform settings → Observability and retention → OTLP reception**, check the address the Gateway sees for the Collector. If you use **Custom**, include the Collector's egress IP or CIDR. Preserve other authorized senders.
5. Mount the TLS files below and start the Collector with the example configuration.

The example expects `/etc/vigiloom/tls/collector.crt` and `collector.key` for its HTTPS/gRPC listeners, and `/etc/vigiloom/tls/platform-ca.crt` to validate the Vigiloom server certificate. Supply a trusted certificate whose name matches the address used by applications, restrict access to its private key and the secrets, and expose only the ports required by trusted networks. Environment variables can be visible to privileged process or container administrators; use the deployment platform's controls and avoid command-line secret values, logs and screenshots.

Scope A listens on 4317 for OTLP/gRPC and 4318 for OTLP/HTTP; scope B listens on 4327 and 4328. Configure each application to trust the Collector certificate and use only its own scope's ingress token and port. The application must provide `service.name` and `deployment.environment.name`.

## Verify delivery

Use [the SDK settings](application.env.example) with matching identity fields and the correct ingress endpoint. Send requests to the application and verify **Latest telemetry** on its application page. Check the Collector’s own service separately. Health checks are configured independently. For direct SDK export or troubleshooting, see the [English guide](../../docs/en/administrator/telemetry.md) or [繁體中文手冊](../../docs/zh-tw/administrator/telemetry.md).

Vigiloom matches incoming OTLP records by application identity. Restrict access to the Gateway OTLP paths to trusted senders. A sender that can reach those paths can submit data using a registered external identity. The two input tokens protect the Collector listeners only. External records cannot target Vigiloom Self.

Collector Contrib is distributed under the [Apache License 2.0](https://github.com/open-telemetry/opentelemetry-collector-releases/blob/main/LICENSE).
