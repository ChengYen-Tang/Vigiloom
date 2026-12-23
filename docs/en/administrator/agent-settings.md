# Change collection settings and update the Agent

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/agent-settings.md)

To update several hosts, see [Manage packages and update Agents in bulk](agent-updates.md). For a single host, find it in **Devices & hosts** and select **View**.

To override settings for one host, open **Agent → Edit collection settings**. After saving, check **Settings status**, **Last applied**, and each module's latest state on the **Agent** tab. The platform saves your changes first. The next report from the host confirms whether the Agent applied them.

Before upgrading, cache a compatible release in **Package library**. On the host, open **Agent → Assign version**, choose the package, and submit the job. Follow **Version jobs** until **Current version** matches the target and heartbeats resume. If the update fails, select **View reason**. An administrator can choose **Roll back manually** to return to a version available on the platform.

![Version jobs with Package library, Assign version, and Roll back manually](../images/version-jobs.jpg)

---

[Install an Agent on a host](agent.md) · [Inspect host performance and logs](hosts.md) · [Stop monitoring a device](archive.md)
