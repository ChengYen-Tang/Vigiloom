# Check Self instances and dependencies

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/self.md)

When users report a slowdown, identify the affected Vigiloom service and replica before changing a setting.

1. Sign in and switch **Overview** from **All groups (excluding Self)** to **Self**. Vigiloom registers its own services automatically.
2. Open the service in the application list and choose **Instances**. Compare the health of each replica.
3. Expand **Dependencies** where available. A result of `2/3` means two of three checks passed. Note any **Unhealthy** or **Timeout** result, its duration in milliseconds and the check time in your browser’s time zone. This is the latest snapshot.
4. Select **Related evidence** in that row to compare [logs and traces](evidence.md) for the instance and time. If several services are affected, check shared dependencies and job status under **Platform settings → Platform health and jobs**.

![Expanded dependency checks with individual results and durations for a Self instance](../images/self-dependencies.jpg)

If **Dependencies** shows **Heartbeat expired**, expand it and check the timestamp beside **Last known results**. Healthy checks at that time do not confirm current connectivity. Check the count again after the next heartbeat.

## Interpret the results

| Observation | First check |
| --- | --- |
| SQL Server or scheduling database | Can the affected service reach its own database or the shared scheduling database? |
| RabbitMQ and Garnet | Check connectivity to the message broker and cache. |
| Web check on Gateway | Can Gateway reach `/health/live` on Web? |
| MCP connection failure | [Check MCP readiness and Identity](../installation/mcp.md), then verify that the PAT allows MCP. |

Each service reports the checks it runs. Self normally reports every 30 seconds. If the timestamp stops advancing, check that the instance is running and can reach Observability. Missing details or stale data cannot establish that a dependency is healthy.

## Multiple instances after deployment

Compare the list with the replicas that are running. For standalone deployments, keep `Vigiloom__SelfTelemetry__InstanceId` stable across restarts and unique for concurrent replicas. Use **Instances → Manage** to retire a replica only after confirming permanent removal. Keep a temporarily disconnected instance so you can follow its recovery.
