# Investigate incidents on the event timeline

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/events.md)

1. In **Overview**, select the affected group. Check whether the problem involves device reachability, Agent heartbeats, or application health.
2. Open **Events** and compare incidents from the same period. For a device, check Ping trends and host logs in **Devices & hosts**. For an application, compare health, error rate, and latency in **Applications**.
3. If the entire site seems slow, compare upload and download results under **Network speed** for that period. The test reflects the connection at the test location. Individual remote hosts may have different bandwidth.
4. If multiple resources stop reporting, open **Platform settings → Platform health and jobs**. Check the databases, scheduler, and recent Agent submissions. Select **Details** on a failed job to find out why it failed or is waiting for a retry.

![Event investigation filters for group, source, incidents and recoveries, and keyword search](../images/event-filters.jpg)

---

[Check Self instances and dependencies](self.md) · [Investigate application errors and exceptions](evidence.md)

[Set up LINE notifications](notifications.md) · [Inspect host performance and logs](hosts.md) · [Send OTLP and verify telemetry](telemetry.md)
