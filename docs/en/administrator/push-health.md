# Configure application health reports

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/push-health.md)

This step only applies to [applications](application.md) using push health checks. For **Application push**, configure a trusted reporter to submit actual check results at the interval shown in **Edit health checks → Interval (s)**.

![Health checks panel showing Application push as Disabled and the Edit health checks button](../images/health-target.jpg)

The example shows a **Disabled** target. Open **Edit health checks**, select **Enable health check**, and save. Confirm the target is enabled before sending reports.

1. Copy the service ID from the application URL `/services/{serviceId}`. While signed in as an administrator, open `/api/v1/service-health/targets?serviceId={serviceId}` on the same Gateway in that browser. Replace the placeholder, including braces, with the actual ID.
2. Find the enabled push target (`enabled=true`, `mode=1`) in the response. Use its `id` as `targetId`. Append `&page=2` to the URL to check the next page if needed. If several targets match, check `instanceId`.
3. Open **Edit health checks** for this application and select **Reporting key**. Enter your administrator password, select **Generate key**, save the key shown once and configure the reporter to send it over HTTPS. Replacing a key invalidates the previous one for all reporters for this application. The example reports a healthy result.

```http
POST /api/v1/health-reports/{targetId} HTTP/1.1
Host: monitor.example:7043
Authorization: Bearer <reporting key>
Content-Type: application/json

{"reportId":"<UUID v7 for this report>","observedAt":"<UTC time of this check>","state":1}
```

Use an ISO 8601 UTC timestamp such as `2026-12-01T08:15:00Z` for `observedAt`. Generate a new `reportId` for each check and reuse it when retrying the same report. Set `state` to `1` for healthy, `2` for degraded, or `3` for unhealthy.

HTTP 204 means the platform accepted the report. Health status changes according to the configured failure and recovery thresholds. For HTTP 404, check that the target is enabled, the key belongs to the application, and the observation time is later than the previous check without being ahead of the platform clock.

---

[Send OTLP and verify telemetry](telemetry.md) · [Manage personal access tokens](credentials.md)
