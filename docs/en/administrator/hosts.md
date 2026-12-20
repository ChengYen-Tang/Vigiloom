# Inspect host performance and logs

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-Hant/administrator/hosts.md)

Open **Devices & hosts**, find the computer, and select **View**. If a user reports that a file server slowed down, start by narrowing the time range.

## Find the slowdown

Under **Performance**, select a range that covers the incident. Compare CPU, memory, and disk activity. In the example, CPU usage spikes just after 16:50 UTC. Check the logs a few minutes before and after that spike. If the whole range is empty, select **View Agent** and check the heartbeat and **Last reported (UTC)** time for each module.

![CPU usage over 30 minutes with a spike shortly after 16:50 UTC, the last heartbeat, and the View Agent link](../images/host-performance.jpg)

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
