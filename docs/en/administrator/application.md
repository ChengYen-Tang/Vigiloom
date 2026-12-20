# Add an application

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-Hant/administrator/application.md)

This example uses an Orders API. A health check tells you whether the application is available. OpenTelemetry helps you investigate slow requests and errors. Configure and verify both separately.

## Create a source and register the application

Open **Platform settings → Collector and sources → Add source**. Enter a name and select **Issue credential**. The credential appears only once. Transfer it to the Collector operator through your secret manager. If an appropriate source already exists, reuse it.

![Add telemetry source form with Orders API · Production entered and the Issue credential button](../images/collector-source.jpg)

1. Open **Applications → Add application**. Select the telemetry source and fill in the identity fields using the table below.
2. If the Observability service can reach the application, choose **Platform HTTP check**. Enter a health URL reachable from the Observability network. You can leave the URL blank to create the application and add a check later. If the application only has outbound connectivity, choose **Application push** and [configure health reports](push-health.md).
3. Select **Add** to open the application. If the health check failed to save, select **Open application → Health & telemetry sources** to finish configuring it. To add the application to a group, open **Groups and members**, select **Edit** for the group, then open **Applications**.

| Field | Example | What to match |
| --- | --- | --- |
| Display name | Orders API | A name users will recognize in the console |
| Service name | `orders-api` | `service.name` |
| Environment | `production` | `deployment.environment.name` |
| Namespace (optional) | Leave blank | If the application sends `service.namespace`, enter the same value. |

![Add application with the Orders API identity fields and Platform HTTP check selected](../images/add-application.jpg)

The example still needs a **Telemetry source**. Select the correct source and enter your actual **Health URL** below **Health check mode** before selecting **Add**.

---

[Configure the Collector and verify telemetry](telemetry.md) · [Configure application health reports](push-health.md)
