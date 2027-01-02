# Inspect host performance and logs

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh/administrator/hosts.md)

Open **Devices & hosts**, find the computer, and select **View**. If a user reports that a file server slowed down, start by narrowing the time range.

For direct monitoring without an Agent, see [VMware ESXi](esxi.md).

## Find the slowdown

In **Performance**, choose the last 30 minutes or 1, 6, 12 or 24 hours. Find the CPU spike and check [host logs](#logs) a few minutes before and after it. If the range has no samples, select **View Agent** and check the heartbeat and **Last reported** for each module.

![Host performance showing CPU, memory, volumes and the time range](../images/host-performance.jpg)

Each row in the volume table represents a volume reported by the Agent. Compare the percentage used with the available space to identify the volume that is running low. A dash indicates a missing reading.

<a id="traffic"></a>

## Which adapter saw the traffic spike?

1. Under **Network traffic**, expand the adapter name. Verify your selection against its name, MAC or IP address. This changes the displayed data only. To track changing IP addresses, [edit the Ping targets](ping.md#adapters).
2. Check the sample time and rate unit, then compare **Receive** and **Send**. **Latest errors/s** shows errors per second at the most recent sample.
3. **Peak** is the highest sample within the selected range. The chart uses one-minute averages, or five-minute averages for 12 and 24 hours. A brief spike can exceed the plotted line. A gap does not establish zero traffic.

![Receive and send rates, peaks, errors per second and average traffic for one adapter](../images/host-traffic.jpg)

For the connection speed at the platform’s network exit, see [Network speed](speed.md). The adapter chart measures actual traffic on the monitored host.

<a id="runtime"></a>

## Find busy processes and listening ports

Open **Processes & connections** and check the snapshot time. If the spike predates the snapshot, cross-check the [host logs](#logs) from that time.

- **Start with high load.** In **Process snapshot**, select the **CPU** or **Memory** heading until the arrow points down. Expand the process name to inspect its executable path, parent process, listening endpoints and available disk read/write rates. Use **Copy path** to compare file locations.
- **Start with a port.** In **Listening ports**, select TCP or UDP, enter the port number and search. Read the process name, PID and account on the same row. If the port expands, check the process start time and process snapshot time.
- **Start with a service name.** In **OS services**, filter by name and state, then check the startup type.

![Processes sorted by CPU usage with snapshot.exe expanded to show the path, parent process and listening endpoint](../images/process-snapshot.jpg)

In this example, `snapshot.exe` uses 38% CPU and listens on `127.0.0.1:9000`. In **Listening ports**, expand TCP port 9000 and compare the executable path and start time. Both match the process snapshot.

![TCP port 9000 belongs to snapshot.exe running as svc-monitor. The owner of UDP port 9200 is unconfirmed.](../images/listening-ports.jpg)

For UDP port 9200, **Unconfirmed** means Vigiloom could not establish which process owns the port. PIDs can be reused, so a matching PID in another snapshot is insufficient. A **Partial snapshot** or a dash can indicate missing data. Neither establishes zero usage or the absence of listening endpoints.

<a id="vms"></a>

## Check virtual machines on a host

Install the matching Agent and Updater on a Hyper-V or KVM host and enable performance collection. **Virtual machines** appears in the host details after the first report. Hosts without a hypervisor have no such tab. On Linux, install `virsh` locally and give the Agent account read-only access to `qemu:///system`. On Windows, the Updater reads local Hyper-V information for the Agent.

The list refreshes about once a minute. Check power state and report time before comparing CPU, memory, virtual disk capacity and network rates. Disk capacity does not measure free space inside the guest. Unavailable values show **Unknown**. KVM CPU and network rates require two samples. Guest OS and uptime may be unavailable.

During cluster migration, expand **UUID** to distinguish guests with identical names. Each host reports independently, so both may briefly list the guest. It disappears from the source after the next successful inventory. A snapshot older than three minutes is marked stale. Do not use it to infer current placement. For an access or collection error, check the host permissions, services and tools.

Vigiloom keeps only the latest VM snapshot for each host. To see performance history for a guest, [install the Agent](agent.md) inside it and open that guest's host details.

![Hyper-V host with build-01 running and archive powered off. Expand UUID to identify the guest.](../images/virtual-machines.jpg)

<a id="logs"></a>

## Filter host logs

1. Open **Logs** and select the time range to the left of the search box. Enter start and end times in your browser’s time zone and select **Apply range**.
2. Expand **Log sources**. On Windows, try **Windows Logs → System** or **Applications and Services Logs**. On Linux, filter by **Services** or **System and other identifiers**.
3. Start with warnings and errors. Narrow the results with **Search logs** or **More filters**. Open a message to see details. For Windows events, check the source and event ID. For the Linux journal, you can filter by PID.

![Linux journal severity counts, time range, search field, and More filters control](../images/log-filters.jpg)

## Troubleshoot a failed Windows Update inventory

In **Logs → Log sources → Windows Logs → Application**, search for `Windows Update inventory failed`. If the platform does not collect this channel, check the **Application** log in Windows Event Viewer on the host.

Open the warning and note the failed step (`Stage`), cause (`Reason`), and elapsed time in milliseconds (`ElapsedMs`). Include the `HRESULT` or `ResultCode` if present.

- `WaitForPreviousSearch` means the previous search was still running when this attempt tried to start.
- `WaitForSearch` means the current search was waiting for Windows Update to respond.
- `UpdaterConnect` means the Agent could not connect to the local Updater. For `UpdaterResult`, look for a `Vigiloom.Updater` warning around the same time to see why the delegated read failed.

## Find missing log entries

Select **Reset**, then **All logs**. Open **Manage sources** and confirm the relevant channel or file is enabled.

To collect a text file, select **Add source** and choose **Text file**. Enter the full path on the monitored host. Choose **Single line** or **Indented continuation** to match the log format. Check **Enable collection** and save.

![Text file source for the Orders API using the path /var/log/orders/api.log and Single line parsing](../images/log-source.jpg)

Replace the example path with a file the Agent can read. After the application writes a new entry, return to the log list and verify that the entry appears.

---

[Change collection settings and update the Agent](agent-settings.md) · [Check vulnerabilities and fixes](security.md)
