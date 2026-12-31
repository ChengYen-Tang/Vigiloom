# Investigate application errors and exceptions

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/evidence.md)

A healthy endpoint can coexist with failed requests. For example, if an order submission failed, record the time, timezone and trace ID if available.

1. Open the Orders API under **Applications** and verify the environment. In **Health & stability**, compare request volume, HTTP error rate, P95 latency and health history around the failure.
2. Open **Related evidence**. Choose a range that covers the failure and check the start and end times in your browser’s time zone. Start with **All instances**. For a known replica, use **Related evidence** in its **Instances** row instead.
3. Find the error under **Related logs** by time, severity and message. Select **View log** and check the trace ID, span ID and instance. If **Show trace** is available, use it to compare retained spans, results and durations for that trace.
4. If the filtered view is empty, select **Clear instance and trace filters**. Check **Latest telemetry**, exporter configuration, [source networks and application identity](telemetry.md). A received log can refer to a trace that was never exported or retained.

## Which logs are retained?

The platform stores accepted error-level and higher logs and records with recognized exception fields even while the application is healthy. Retention settings still apply. With diagnostic buffering enabled, ordinary logs are buffered for a limited time and can be retained as evidence around incidents. The list may contain only part of the application's output.

Within one batch, resource and instrumentation scope, identical exceptions that differ only in timestamps may be summarized within the same minute. Different messages, attributes, traces and spans stay distinct. Use HTTP metrics to count failed requests. Counting log rows can give misleading results.

In **Platform settings → Observability and retention → Stability**, administrators can review HTTP error rate, mean latency and buffer duration. The P95 chart and the mean latency threshold measure different things. Check whether the application exports CPU or memory metrics before drawing conclusions about load.

For analysis over longer periods, [export](mcp.md) `ServiceLogs` and `Traces` via MCP and correlate them by application, time and trace ID.
