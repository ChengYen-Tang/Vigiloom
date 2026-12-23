# Sign in and read the overview

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/overview.md)

Ask IT for your Vigiloom URL. If the first administrator account hasn't been created yet, complete [initial setup](../installation/setup.md). Open the console, select **Sign in** at the top of the page, and use an **Administrator** account. To match the screenshots, select **English** from the language menu.

In **Overview**, choose a group and time range at the top right. **All groups (excluding Self)** shows the resources you monitor. Select **Self** to check Vigiloom's own services.

[Check Self instances and dependencies](self.md) · [Investigate application errors](evidence.md)

![Overview with the group and time filters above the device, service, Agent, and security event cards](../images/monitoring-overview.jpg)

The first three cards compare reachable devices, healthy services, and online Agents with their respective totals. In this example, **Healthy services** shows **0 / 2** because both services are stopped or disabled. Select the card to see which services are affected. **Security events** counts events during the selected period.

A group can contain devices, hosts, and applications. Choose a starting point based on what you want to check.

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
