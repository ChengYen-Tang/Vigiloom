# Sign in and read the overview

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh/administrator/overview.md)

Ask IT for your Vigiloom URL. If the first administrator account hasn't been created yet, complete [initial setup](../installation/setup.md). Open the console, select **Sign in** at the top of the page, and use an **Administrator** account. To match the screenshots, select **English** from the language menu.

In **Overview**, choose a group and time range at the top right. **All groups (excluding Self)** shows the resources you monitor. Select **Self** to check Vigiloom's own services.

[Check Self instances and dependencies](self.md) · [Investigate application errors](evidence.md)

![Overview with all six services healthy now and 57 minutes of degraded or unhealthy time for Orders API over the last 24 hours](../images/monitoring-overview.jpg)

In this example, **Healthy services** shows 6/6 now. Under **Service stability**, Orders API still shows 57 minutes of degraded or unhealthy time over the last 24 hours. Select that row to check when the problem occurred.

The first three cards show reachable devices, healthy services, and Agents with a current heartbeat as a fraction of each total. Select a card to open the corresponding list. **Security events** counts events during the selected period. Check the group and time range before comparing counts.

<a id="triage"></a>

## Decide which host or service to check first

After signing in, select **Last 1 hour** for a current issue. For a slowdown reported overnight, select **Last 24 hours** and match the incident time to the time zone on the page.

1. **Locate the incident.** Compare the five-minute intervals in **Resources with new alerts** with **Latest changes**. An ongoing outage can span several intervals without a new alert. The list shows up to three recent transitions across signals. Agent entries summarize first contact and recent heartbeat losses and recoveries. Routine heartbeats do not add entries. Use [All events](events.md) to correlate Ping and application events. It does not contain a complete heartbeat history.
2. **Find busy hosts.** Under **Host load**, select CPU, Memory or Disk. Each Agent host ranks by its latest reading for that metric within the range. Hosts without a reading are omitted. Check the sample time and expand **More hosts** to see up to ten. For disk pressure, check the volume and free space together. To find an overnight peak, select the host to inspect its [performance history](hosts.md).
3. **Compare affected time.** **Service stability** ranks up to ten observed services by total time degraded or unhealthy. Hover over a cell for its interval and worst state. A brief failure can color a whole cell. Read the duration on the right, then select the row to [check health history and individual results](telemetry.md#health-history).

Each point in the scatter plot represents one host. CPU usage increases to the right and memory usage increases upwards. The plot appears when at least two hosts have paired readings taken within one minute of each other. It shows up to 60 hosts. Select a point in the upper right to inspect a host with high usage on both axes.

## Choose a starting point

| Question | Where to start | What to verify |
| --- | --- | --- |
| Can I reach a switch or router? | [Add a Ping device](ping.md) | The measurement time advances. |
| How can I see CPU, memory, logs, and software on a host? | [Install an Agent](agent.md) | Find the host in **Hosts & updates** and check its heartbeat time. |
| Why are logs missing when the Agent is online? | [Inspect host logs](hosts.md) | The source is enabled and the time range includes new events. |
| Is a host missing security updates? | [Check vulnerabilities and fixes](security.md) | Inventory and vulnerability assessment have both completed. |
| Is an application healthy? Are requests slowing down? | [Add an application](application.md) | Health checks and telemetry each show results. |
| Is the platform's internet connection slowing down? | [Check network speed](speed.md) | Compare download and upload speeds for the same test. |
| What happened during an incident? | [Investigate events](events.md) | Match the time of the incident to a device or application. |
| How can I share monitoring data? | [Manage access](accounts.md) | Check what the intended audience can see. |

---

[Create a group and manage members](groups.md)
