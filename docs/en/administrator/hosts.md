# Inspect host performance and logs

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/hosts.md)

Open **Devices & hosts**, find the computer, and select **View**. If a user reports that a file server slowed down, start by narrowing the time range.

## Find the slowdown

In **Performance**, choose the last 30 minutes or 1, 6, 12 or 24 hours. Find the CPU spike and check [host logs](#logs) a few minutes before and after it. If the range has no samples, select **View Agent** and check the heartbeat and **Last reported (UTC)** for each module.

![Host performance showing CPU, memory, volumes and the time range](../images/host-performance.jpg)

Each row in the volume table represents a volume reported by the Agent. Compare the percentage used with the available space to identify the volume that is running low. A dash indicates a missing reading.

<a id="traffic"></a>

## Which adapter saw the traffic spike?

1. Under **Network traffic**, expand the adapter name. Verify your selection against its name, MAC or IP address. This changes the displayed data only. To track changing IP addresses, [edit the Ping targets](ping.md#adapters).
2. Check the sample time and rate unit, then compare **Receive** and **Send**. **Latest errors/s** shows errors per second at the most recent sample.
3. **Peak** is the highest sample within the selected range. The chart uses one-minute averages, or five-minute averages for 12 and 24 hours. A brief spike can exceed the plotted line. A gap does not establish zero traffic.

![Receive and send rates, peaks, errors per second and average traffic for one adapter](../images/host-traffic.jpg)

For the connection speed at the platform’s network exit, see [Network speed](speed.md). The adapter chart measures actual traffic on the monitored host.

## Check processes and listening endpoints

Open **Processes & connections** and check the snapshot time. Search **Process snapshot** by name or PID. Look up that PID in **Listening endpoints** to check the address and protocol. Use **OS services** to filter system services by name and state.

A **Partial snapshot** can still list processes with missing details such as start times. Compare timestamps across snapshots because a PID may be reused.

<a id="logs"></a>

## Filter host logs

1. Open **Logs** and select the time range to the left of the search box. Enter start and end times in UTC and select **Apply range**.
2. Expand **Log sources**. On Windows, try **Windows Logs → System** or **Applications and Services Logs**. On Linux, filter by **Services** or **System and other identifiers**.
3. Start with warnings and errors. Narrow the results with **Search logs** or **More filters**. Open a message to see details. For Windows events, check the source and event ID. For the Linux journal, you can filter by PID.

![Linux journal severity counts, UTC range, search field, and More filters control](../images/log-filters.jpg)

## Find missing log entries

Select **Reset**, then **All logs**. Open **Manage sources** and confirm the relevant channel or file is enabled.

To collect a text file, select **Add source** and choose **Text file**. Enter the full path on the monitored host. Choose **Single line** or **Indented continuation** to match the log format. Check **Enable collection** and save.

![Text file source for the Orders API using the path /var/log/orders/api.log and Single line parsing](../images/log-source.jpg)

Replace the example path with a file the Agent can read. After the application writes a new entry, return to the log list and verify that the entry appears.

---

[Change collection settings and update the Agent](agent-settings.md) · [Check vulnerabilities and fixes](security.md)
