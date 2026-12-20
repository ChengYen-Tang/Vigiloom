# Vigiloom administrator guide

[繁體中文](administrator.md) · English

Ask IT for your Vigiloom URL. If the first administrator account hasn't been created yet, complete [initial setup](installation.en.md#setup). Open the console, select **Sign in** at the top of the page, and use an **Administrator** account. To match the screenshots, select **English** from the language menu.

In **Overview**, choose a group and time range at the top right. **All groups (excluding Self)** shows the resources you monitor. Select **Self** to check Vigiloom's own services.

![Overview with the group and time filters above the device, service, Agent, and security event cards](images/en/monitoring-overview.jpg)

The first three cards compare reachable devices, healthy services, and online Agents with their respective totals. In this example, **Healthy services** shows **0 / 2** because both services are stopped or disabled. Select the card to see which services are affected. **Security events** counts events during the selected period.

A group can contain devices, hosts, and applications. Choose a starting point based on what you want to check.

| Question | Where to start | What to verify |
| --- | --- | --- |
| Can I reach a switch or router? | [Add a Ping device](#ping) | The measurement time advances. |
| How can I see CPU, memory, logs, and software on a host? | [Install an Agent](#agent) | The computer appears under recently reporting hosts. |
| Why are logs missing when the Agent is online? | [Inspect host logs](#hosts) | The source is enabled and the time range includes new events. |
| Is a host missing security updates? | [Check vulnerabilities and fixes](#security) | Inventory and vulnerability assessment have both completed. |
| Is an application healthy? Are requests slowing down? | [Add an application](#application) | Health checks and telemetry each show results. |
| Is the platform's internet connection slowing down? | [Check network speed](#speed) | Compare download and upload speeds for the same test. |
| What happened during an incident? | [Investigate events](#events) | Match the time of the incident to a device or application. |
| How can I share monitoring data? | [Manage access](#accounts) | Check what the intended audience can see. |

## Create a group

To monitor a switch, file server, and Orders API at the same site, start by creating a group called **Taipei office**.

Open **Platform settings**. Under **Resources and publication**, select **Groups and members**. You can also search for `group` at the top of the settings page.

![Platform settings with Groups and members at the lower left, and notifications and user management on the right](images/en/platform-settings.jpg)

Select **Add group**, enter the group name and an optional description, then select **Save**.

![Add group form with Taipei office entered as the group name](images/en/create-group.jpg)

### Add members and choose who can see the group

Select **Edit** in the group list. Save changes on each tab before switching tabs.

- **Group settings** lets you change the name, description, and visibility. The example shows a public group. Leave **Public group** unchecked to limit access to signed-in users. Select **Save**.
- **Devices** lists Ping devices and Agent hosts. Select the members and choose **Save members**.
- **Applications** lets you filter by **Non-members**. Select the applications to add and choose **Save members**.

![Group settings with the Public group checkbox selected and tabs showing two devices and no applications](images/en/group-settings.jpg)

Return to **Overview**, choose **Taipei office**, and check the device and application counts. Before sharing the group, also check [device visibility](#accounts).

<a id="ping"></a>
## Add a Ping device

1. Open **Devices & hosts → Add Ping device**.
2. Enter a **Device name** and **Primary target**. Use an IP address or domain name reachable from the Network service. Replace the example address `192.0.2.10` with the real target.
3. Keep **Enable Ping** checked. For a device with multiple addresses, enter one address per line under **Other targets**.
4. Scroll to **Groups**, select **Taipei office**, then select **Save**. If the target is already in use, check the address before confirming.
5. In the device list, check **Last measured (UTC)**. Select **View** to inspect Ping history and latency.

![Add Ping device form with Office switch, the example target 192.0.2.10, and Enable Ping selected](images/en/ping-device.jpg)

**Need to change an existing device's group?** Select **Edit** in the device list, update **Groups**, and save.

**Still no data?** Check that Ping is enabled and review the interval under **Platform settings → Ping scheduling and retention**. If the device has a measurement time but appears offline, verify the address, route, and ICMP rules from the network where the Network service runs.

<a id="agent"></a>
## Install an Agent on a host

Open **Devices & hosts → Install Agent**. The installer registers the host with Vigiloom. You can skip creating a Ping device and entering a device ID.

### Choose a package

If **Install** already lists the version you need, download it there. Otherwise, open **Package library → Sync GitHub releases**, find the release for the target OS, and select **Cache on platform**. Syncing retrieves the release list. Caching downloads the package for installation.

Return to **Install**. Choose the platform, architecture, CPU compatibility, and version for the target host. For older processors, expand **Which CPU edition?** for guidance. Click **Select package**, then use the download link. The version shown below is an example. Agent and Server releases have independent version numbers.

![Install Agent with Windows x64 and the Standard CPU edition selected on the left and a copyable PowerShell command on the right](images/en/agent-install.jpg)

### Run the installer on the target host

Extract the package and open a terminal in the extracted directory. Select **Copy install command** on the installation page.

On Windows, open PowerShell as an administrator.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

On Linux, use an account with sudo access.

```bash
sudo bash ./install.sh
```

When prompted, enter **a Gateway URL reachable from the target host** and your Vigiloom administrator credentials. If Vigiloom runs on another computer, use that computer's URL. On the target host, `localhost` refers to the computer where you are installing the Agent.

### Verify that the Agent is reporting

Open **Agent status → Recently reporting hosts**. Check the host name and report time. Find the host in **Devices & hosts**, select **Edit** to add it to a group, then **View** to check performance and logs.

![The Agent tab compares the current and assigned versions and shows when settings were last applied](images/en/agent-status.jpg)

- If the host is missing, verify that it can reach the Gateway, installation finished, and the Agent service is running.
- If heartbeats arrive but a data category is empty, check the host's collection settings, log sources, and selected time range. Platform defaults are under **Platform settings → Agent settings**.
- To uninstall locally, open **Uninstall** on the installation page. The default procedure keeps local data. For a full local cleanup, add `-Purge` on Windows or `--purge` on Linux. Uninstalling the Agent leaves the device and its history on the platform.

<a id="hosts"></a>
## Inspect host performance, logs, and Agent status

Open **Devices & hosts**, find the computer, and select **View**. If a user reports that a file server slowed down, start by narrowing the time range.

### Find the slowdown

Under **Performance**, select a range that covers the incident. Compare CPU, memory, and disk activity. In the example, CPU usage spikes just after 16:50 UTC. Check the logs a few minutes before and after that spike. If the whole range is empty, select **View Agent** and check the heartbeat and **Last reported (UTC)** time for each module.

![CPU usage over 30 minutes with a spike shortly after 16:50 UTC, the last heartbeat, and the View Agent link](images/en/host-performance.jpg)

### Filter host logs

1. Open **Logs** and select the time range to the left of the search box. Enter start and end times in UTC and select **Apply range**.
2. Expand **Log sources**. On Windows, try **Windows Logs → System** or **Applications and Services Logs**. On Linux, filter by **Services** or **System and other identifiers**.
3. Start with warnings and errors. Narrow the results with **Search logs** or **More filters**. Open a message to see details. For Windows events, check the source and event ID. For the Linux journal, you can filter by PID.

![Linux journal severity counts, UTC range, search field, and More filters control](images/en/log-filters.jpg)

### Find missing log entries

Select **Reset**, then **All logs**. Open **Manage sources** and confirm the relevant channel or file is enabled.

To collect a text file, select **Add source** and choose **Text file**. Enter the full path on the monitored host. Choose **Single line** or **Indented continuation** to match the log format. Check **Enable collection** and save.

![Text file source for the Orders API using the path /var/log/orders/api.log and Single line parsing](images/en/log-source.jpg)

Replace the example path with a file the Agent can read. After the application writes a new entry, return to the log list and verify that the entry appears.

### Change collection settings or update the Agent

To override settings for one host, open **Agent → Edit collection settings**. After saving, check **Settings status**, **Last applied**, and each module's latest state on the **Agent** tab. The platform saves your changes first. The next report from the host confirms whether the Agent applied them.

Before upgrading, cache a compatible release in **Package library**. On the host, open **Agent → Assign version**, choose the package, and submit the job. Follow **Version jobs** until **Current version** matches the target and heartbeats resume. If the update fails, select **View reason**. An administrator can choose **Roll back manually** to return to a version available on the platform.

![Version jobs with Package library, Assign version, and Roll back manually](images/en/version-jobs.jpg)

### Stop monitoring a device

Choose **Manage → Archive** to keep the history. To bring a device back, open **Platform settings → Archived devices** and select **Restore**. **Permanently deleting a device also deletes its monitoring history.** Platform audit records remain available.

<a id="security"></a>
## Check vulnerabilities and fixes

1. On the host's **Inventory** tab, check **Latest successful inventory**. Confirm that it includes the operating system, installed software, and updates.
2. Open **Integrity & security → Vulnerabilities and fixes**. For a listed vulnerability, choose **Details** to compare the package, installed version, and fixed version. If you see **Pending security updates**, check the data source and timestamp.
3. Once you update the host, wait for the next successful inventory and review the fix status and history.

![Pending security updates on Linux with a warning that recent advisories may be missing from the local DNF cache](images/en/security-updates.jpg)

The Linux host shown here uses its local DNF cache. An empty list means that the cache listed no pending security updates at that time. If the vulnerability assessment is incomplete, open **Platform settings → Rules and sources**. Confirm that the relevant source is enabled, then review its active version and the time of its last successful check.

### Check files with YARA

![Detections and scans with links to scan history, YARA scans and rules, and vulnerabilities and fixes](images/en/security-tools.jpg)

Open **Integrity & security → YARA scans & rules**. Select a **Rule set** and enter the **Absolute path on the host**. Check **Scan directory and subdirectories** only when you intend to inspect the entire directory tree. Select **Start scan**, then **View scan history** to review the result and matching rules. A match means the file content met the rule's conditions. Check the file's purpose and origin before drawing conclusions.

<a id="application"></a>
## Add an application

This example uses an Orders API. A health check tells you whether the application is available. OpenTelemetry helps you investigate slow requests and errors. Configure and verify both separately.

### Create a source and register the application

Open **Platform settings → Collector and sources → Add source**. Enter a name and select **Issue credential**. The credential appears only once. Transfer it to the Collector operator through your secret manager. If an appropriate source already exists, reuse it.

![Add telemetry source form with Orders API · Production entered and the Issue credential button](images/en/collector-source.jpg)

1. Open **Applications → Add application**. Select the telemetry source and fill in the identity fields using the table below.
2. If the Observability service can reach the application, choose **Platform HTTP check**. Enter a health URL reachable from the Observability network. You can leave the URL blank to create the application and add a check later. If the application only has outbound connectivity, choose **Application push** and [configure health reports](#push-health).
3. Select **Add** to open the application. If the health check failed to save, select **Open application → Health & telemetry sources** to finish configuring it. To add the application to a group, open **Groups and members**, select **Edit** for the group, then open **Applications**.

| Field | Example | What to match |
| --- | --- | --- |
| Display name | Orders API | A name users will recognize in the console |
| Service name | `orders-api` | `service.name` |
| Environment | `production` | `deployment.environment.name` |
| Namespace (optional) | Leave blank | If the application sends `service.namespace`, enter the same value. |

![Add application with the Orders API identity fields and Platform HTTP check selected](images/en/add-application.jpg)

The example still needs a **Telemetry source**. Select the correct source and enter your actual **Health URL** below **Health check mode** before selecting **Add**.

### Verify the first telemetry export

The repository's root Compose file does not start a Collector for external applications. For applications with an OpenTelemetry SDK, see the [application environment example](../deploy/collector/application.env.example). The following steps use source A in the [two-source Collector example](../deploy/collector/isolated-sources.example.yaml). Replace the example hosts and credentials with your own.

| Connection | Configuration |
| --- | --- |
| Orders API → Collector | Use the application settings below. In your secret configuration, set `OTEL_EXPORTER_OTLP_HEADERS` so the outgoing `Authorization` header is `Bearer <source A ingress token>`. The token must match `VIGILOOM_INGRESS_A_TOKEN` on the Collector. |
| Collector → Gateway | Set `VIGILOOM_OTLP_ENDPOINT=https://monitor.example:7043/api/v1/otlp`. Set `VIGILOOM_SOURCE_A_TOKEN` to the source credential issued by Vigiloom. The example exporter adds the Bearer header. |

```dotenv
OTEL_SERVICE_NAME=orders-api
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=https://collector.example:4318
```

The Collector sends OTLP/HTTP protobuf to `/v1/metrics`, `/v1/logs`, and `/v1/traces` under the Gateway endpoint above. Keep the ingress token and the platform source credential separate. The example also includes source B, Collector self-monitoring, and TLS file settings. Configure these sections or remove unused sections and their references before starting the Collector.

Send a few normal requests to the Orders API and wait for one export interval. Under **Health & telemetry sources**, verify that **Latest telemetry** advances. Then open **Health & stability** to check the request count, HTTP error rate, and latency.

The example below shows **Vigiloom.Host** in the **Self** group. Check **Latest telemetry** first, then compare **P95 latency** with **Health history** for the same period. Expand **View data as a table** to inspect individual values.

![Vigiloom.Host showing 2,091 requests, a 0.00% HTTP error rate, P95 latency, the latest telemetry time, and health history](images/en/service-health.jpg)

- **Telemetry arrives but health is unknown.** Confirm that the health check is enabled. If the application is behind NAT, verify the URL and allowed target networks from the Observability service's network. Sending OTLP alone does not report health.
- **Health is good but request statistics are empty.** Check the time range, source, service name, environment, and namespace. Verify that the application exports HTTP request metrics. Logs and traces alone may leave request statistics empty.
- **The source changed.** Open **Health & telemetry sources → Relink telemetry source** and choose an unassigned source. Existing history stays with the original application.

<a id="push-health"></a>
### Configure application health reports

Skip this section if you use **Platform HTTP check**. For **Application push**, configure a trusted reporter to submit actual check results at the interval shown in **Edit health checks → Interval (s)**.

![Health checks panel showing Application push as Disabled and the Edit health checks button](images/en/health-target.jpg)

The example shows a **Disabled** target. Open **Edit health checks**, select **Enable health check**, and save. Confirm the target is enabled before sending reports.

1. Copy the service ID from the application URL `/services/{serviceId}`. While signed in as an administrator, open `/api/v1/service-health/targets?serviceId={serviceId}` on the same Gateway in that browser. Replace the placeholder, including braces, with the actual ID.
2. Find the enabled push target (`enabled=true`, `mode=1`) in the response. Use its `id` as `targetId`. If several targets match, check `instanceId`.
3. Configure the reporter to send the following request over HTTPS to the Gateway with the application's source credential. Replace the host, IDs, timestamp, and state. The sample reports a healthy result.

```http
POST /api/v1/health-reports/{targetId} HTTP/1.1
Host: monitor.example:7043
Authorization: Bearer <platform source credential>
Content-Type: application/json

{"reportId":"<UUID v7 for this report>","observedAt":"<UTC time of this check>","state":1}
```

Use an ISO 8601 UTC timestamp such as `2026-12-01T08:15:00Z` for `observedAt`. Generate a new `reportId` for each check and reuse it when retrying the same report. Set `state` to `1` for healthy, `2` for degraded, or `3` for unhealthy.

HTTP 204 means the platform accepted the report. Health status changes according to the configured failure and recovery thresholds. For HTTP 404, check that the target is enabled, the source matches, and the observation time is later than the previous check without being ahead of the platform clock.

<a id="speed"></a>
## Check network speed

Open **Network speed**, select a time range, and compare download and upload speeds on the same chart. The test measures the network connection used by the platform's speed test worker.

If the chart has a gap, find the corresponding entry in **Speed test history** and select **View**. Check whether a test phase timed out or returned too few samples. Treat partial results as indicative only. A missing value does not mean 0 Mbps.

![Download and upload speeds on a shared time axis, showing several drops in upload speed](images/en/speed-trend.jpg)

To change the frequency, open **Speed test settings**, check **Enable automatic speed tests**, and set **Interval (hours)**, **Transfer limit (MiB)**, and **Timeout (seconds)**. Save and return to **Network speed** to check **Next run**. Select **View last successful test** to compare with the most recent complete result.

![Speed test schedule with automatic testing enabled at an interval of one hour](images/en/speed-settings.jpg)

<a id="events"></a>
## Investigate incidents and configure notifications

### Trace an incident from the overview

1. In **Overview**, select the affected group. Check whether the problem involves device reachability, Agent heartbeats, or application health.
2. Open **Events** and compare incidents from the same period. For a device, check Ping trends and host logs in **Devices & hosts**. For an application, compare health, error rate, and latency in **Applications**.
3. If the entire site seems slow, compare upload and download results under **Network speed** for that period. The test reflects the connection at the test location. Individual remote hosts may have different bandwidth.
4. If multiple resources stop reporting, open **Platform settings → Platform health and jobs**. Check the databases, scheduler, and recent Agent submissions. Select **Details** on a failed job to find out why it failed or is waiting for a retry.

![Event investigation filters for group, source, incidents and recoveries, and keyword search](images/en/event-filters.jpg)

### Set up LINE notifications

1. Open **Platform settings → Alerts and LINE notifications**. Enter the **Channel access token** and **Channel secret**, set **Aggregation seconds**, check **Enable LINE notifications**, and save.
2. In your LINE channel settings, set the webhook URL to the externally reachable HTTPS Gateway URL followed by `/api/v1/line/webhook`. Make sure the bot has joined the intended LINE group.
3. Under **Recipient groups**, verify the group name, enable delivery, and save. Select **Send test** and check the LINE group for the message. A queued status confirms only that the platform scheduled delivery.

![LINE channel settings with a 10-second aggregation window, empty credential fields, and the Recipient groups panel](images/en/line-settings.jpg)

<a id="accounts"></a>
## Manage accounts and public access

### Give a colleague access

Open **Platform settings → Users and roles → Add account**. Choose **Read only** for monitoring access or **Administrator** for platform management. After saving, send the one-time password setup code securely to the user. Ask them to select **Activate account or reset password with a code** on the sign-in page.

![Add account form with the example username monitor-reader and the Read only role](images/en/create-account.jpg)

### Share a device with visitors

In **Groups and members**, edit the group, check **Public group**, and save. Open **Devices & hosts → Edit**, verify group membership, and set **Visibility** to **Public**. Review the preview and save.

Open the same platform URL in a signed-out browser window. Check the visible groups, devices, and totals. When withdrawing public access, check any other public groups the device belongs to.

### Allow another system to call the API

Open **Platform settings → API and OTLP credentials → Issue credential**. Enter a name describing the purpose and the number of days the credential should remain valid. For read-only access, leave **Allow writes** unchecked. Enter your administrator password, issue the credential, and deliver it securely to the intended system. When it is no longer needed, select **Revoke** and confirm. Revocation takes effect immediately.

### Rotate a Collector credential

Open **Platform settings → Collector and sources → Manage OTLP credentials**. Find the source and select **Rotate OTLP credential**. Update the corresponding Collector and any health reporters immediately. Confirm that **Latest telemetry** and health checks continue to update.

### Review administrative changes

Open **Platform settings → Audit log** and select a date range. Use the operator and timestamp to identify the changes recorded by the platform.
