# Add an application

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/application.md)

This example uses an Orders API. A health check tells you whether the application is available. OpenTelemetry helps you investigate slow requests and errors. Configure and verify both separately.

## Register the application

1. Sign in as an administrator and open **Applications → Add application**. Keep **Create automatically** selected or choose an existing external source. Enter the identity fields below.
2. If the Observability service can reach the application, choose **Platform HTTP check**. Enter a health URL reachable from the Observability network. You can leave the URL blank to create the application and add a check later. If the application only has outbound connectivity, choose **Application push** and [configure health reports](push-health.md).
3. Select **Add** to open the application. If the health check failed to save, select **Open application → Health & telemetry sources** to finish configuring it. To add the application to a group, open **Groups and members**, select **Edit** for the group, then open **Applications**.

| Field | Example | What to match |
| --- | --- | --- |
| Display name | Orders API | A name users will recognize in the console |
| Service name | `orders-api` | `service.name` |
| Environment | `production` | `deployment.environment.name` |
| Namespace (optional) | Leave blank | If the application sends `service.namespace`, enter the same value. |

Selecting **Add** authorizes collection. Data sent before registration is discarded. Use a unique combination of service name, environment and namespace. Multiple instances of one application should share those values and use distinct `service.instance.id` values.

---

[Configure the Collector and verify telemetry](telemetry.md) · [Configure application health reports](push-health.md)
