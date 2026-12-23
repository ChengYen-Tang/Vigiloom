# Add an application

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/application.md)

This example uses an Orders API. A health check tells you whether the application is available. OpenTelemetry helps you investigate slow requests and errors. Configure and verify both separately.

## Register the application

1. Sign in as an administrator and open **Applications → Add application**. Enter the identity fields below.
2. If the Observability service can reach the application, choose **Platform HTTP check**. Enter a health URL reachable from the Observability network. You can leave the URL blank to create the application and add a check later. If the application only has outbound connectivity, choose **Application push** and [configure health reports](push-health.md).
3. Select **Add** to open the application. If the health check failed to save, select **Open application → Health & telemetry** to finish configuring it. To add the application to a group, open **Groups and members**, select **Edit** for the group, then open **Applications**.

| Field | Example | What to match |
| --- | --- | --- |
| Display name | Orders API | A name users will recognize in the console |
| Service name | `orders-api` | `service.name` |
| Environment | `production` | `deployment.environment.name` |
| Namespace (optional) | Leave blank | If the application sends `service.namespace`, enter the same value. |

Selecting **Add** authorizes collection. Data sent before registration is discarded. Use a unique combination of service name, environment and namespace. Multiple instances of one application should share those values and use distinct `service.instance.id` values.

![Registering Orders API with a service name, deployment environment and health URL](../images/add-application.jpg)

## Check both connection directions

- **Application to platform.** Send [OTLP](telemetry.md) from the application or Collector to the Gateway. For push health checks, send the results separately with the application's reporting key.
- **Platform to application.** For an HTTP check, confirm that Observability resolves the hostname to an IP in an allowed destination network. Replace the sample URL with the actual endpoint. It can differ from the NAT address seen by the Gateway.

As an administrator, open `/api/v1/service-health/networks` on the Gateway in your signed-in browser to review permitted HTTP destinations. Alternatively, call [MCP](mcp.md) tool `read_health_checks` with `{"get_health_networks":{}}`. To change the list, read the current version and networks first. Use `update_health_networks` under `configure_health_checks` to add the target IP or CIDR while preserving required entries. Gateway OTLP source filtering is independent of this policy.

<a id="manage"></a>

## Stop collection, archive, restore, or permanently delete

As an administrator, open **Applications** and select **⋯** next to **Health checks** in the application's row. If collection has stopped, filter by **Inactive** to narrow the list.

- **Stop collection** keeps the application in the list and preserves its history. Select **Resume collection** to start monitoring again.
- **Archive** stops collection and public access while preserving history. Filter by **Archived**, select **Search**, then choose **Restore** from **⋯**. Restored applications stay private with collection stopped.
- **Permanently delete** is available directly and after archiving. Check the application name and environment, tick the confirmation box, and select **Permanently delete**. This removes the application, all its instances, and their monitoring history. The platform retains audit records. Deletion cannot be undone. Running Self services register again automatically.

---

[Send OTLP and verify telemetry](telemetry.md) · [Configure application health reports](push-health.md)
