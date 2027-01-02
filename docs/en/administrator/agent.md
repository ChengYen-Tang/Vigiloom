# Install an Agent on a host

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh/administrator/agent.md)

Open **Devices & hosts → Install Agent**. The installer registers the host with Vigiloom. You can skip creating a Ping device and entering a device ID.

## Hosts without internet access

The monitored host only needs to reach the Vigiloom Gateway. Update Gateway and Resources first, then get the new installer from the package library.

- **Windows** verifies the administrator, retrieves any required YARA, Sysmon and Visual C++ runtime files through Gateway, then registers the device. If a download fails, check outbound access and logs on Resources before rerunning setup.
- **Linux x64** installers and update archives include ICU, YARA and `ss`. Setup uses no host package manager. The host still needs systemd, glibc and the basic system libraries required by .NET.

## Choose a package

If the version is missing from **Install**, open **Platform settings → Agent packages & updates → Package library** and [cache the package](agent-updates.md#packages). For direct downloads, [match the GitHub installer to the host and CPU](agent-updates.md#installers).

Return to **Install**. Choose the platform, architecture, CPU compatibility, and version for the target host. For older processors, expand **Which CPU edition?** for guidance. Click **Select package**. If **Cache installer** appears, select it and wait for the transfer to finish. Select **Download** to save the installer on the target host. The version shown below is an example. Agent and Server releases have independent version numbers.

![Install Agent with Windows x64 and the Standard CPU edition selected on the left and a copyable PowerShell command on the right](../images/agent-install.jpg)

## Run the installer on the target host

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

### Gateway certificate verification

By default, Agent and Updater skip Gateway certificate verification during registration, reporting, persistent connections and update downloads. HTTPS still encrypts traffic, but an impersonator could obtain administrator credentials or interfere with updates.

To verify the Gateway, use HTTPS with a trusted certificate matching the host name. Append `-VerifyCertificate` on Windows or `--verify-certificate` on Linux to the installation command. On an existing HTTPS installation, set `VIGILOOM_AGENT_VERIFY_CERTIFICATE=true` in each service's environment and restart both services.

## Verify that the Agent is reporting

On Active Directory domain controllers, the Agent reads per-core CPU usage and disk I/O through the local Vigiloom Updater. Installation, upgrades and removal leave domain group membership unchanged. If only these metrics are missing, check that the Updater is up to date and running, then allow two sampling cycles before checking again.

Open **Hosts & updates** and search by host name or IP. Check the connection state, heartbeat time and current version. Select the host name to open its **Agent** tab. Find the host in **Devices & hosts**, select **Edit** to add it to a group, then **View** to check performance and logs.

![The Agent tab compares the current and assigned versions and shows when settings were last applied](../images/agent-status.jpg)

- If the host is missing, verify that it can reach the Gateway, installation finished, and the Agent service is running.
- If heartbeats arrive but a data category is empty, check the host's collection settings, log sources, and selected time range. Platform defaults are under **Platform settings → Agent settings**.

## Investigate a missing heartbeat

Open the host under **Devices and hosts → Agent → Agent diagnostics**. Compare the timestamps. The platform measures Ping, the Agent sends heartbeats, and the Updater observes the local service independently. An Updater report never advances the Agent heartbeat.

| Observation | What to check |
| --- | --- |
| Ping succeeds, the heartbeat is lost and the service failed | Check the occurrence count and the number of hosts with the same fault. If recovery is paused, download the evidence before deciding whether to restart. |
| Stopped | Check whether an operator stopped the service. A clean stop does not trigger automatic recovery. |
| Unresponsive | The Updater still sees the process, but both its previously active local pulse and server heartbeat have expired. This triggers evidence collection only. It cannot trigger an automatic restart on its own. |
| Gateway communication failed | Check the Gateway, connectivity and registration. Communication failures alone do not trigger a restart. |
| No report, a report older than 3 minutes or insufficient evidence | Check the Updater version, service and network. Older versions may lack diagnostics. An expired local heartbeat file alone cannot establish that the Agent crashed. |

The Updater checks roughly every 10 seconds and reports independently every minute. After a confirmed service failure or sustained heartbeat stall it can attempt recovery immediately, then after 30 seconds and 2 minutes. Recovery is limited to three attempts in 10 minutes. Another failure pauses recovery until the service runs normally for 30 minutes. The Updater defers to OS recovery and avoids interfering with maintenance or upgrades.

Administrators can select **Collect diagnostics**. Allow a minute of observation after the Updater picks up the command, then refresh to check the history. **Restart Agent** requires confirmation and briefly interrupts collection. Pending commands expire after 10 minutes. Manual requests and downloads are audited. Treat downloaded `.json.gz` files as internal data. Decompress and review them before sharing.

The Agent keeps up to four 5 MB JSONL files covering at most three UTC calendar days. Routine reports contain status only. Fault samples include available service observations, resource usage and events from five minutes before detection through one minute afterward. Repeated faults increment a count. Offline storage holds up to three automatic samples, one manual sample and 16 summaries. If the Updater also loses connectivity, reports must wait until it reconnects.

## Change the server URL of an installed Agent

When the same Vigiloom deployment changes IP address, host name or port, extract a new bundle for the host's OS and CPU. Run the command from the extracted directory. You don't need the installation path or a new registration. This also works with an installed 1.0.3 Agent and an offline old URL. Use the complete new bundle containing the script.

**Windows** (PowerShell as Administrator)

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\change-server.ps1
```

**Linux**

```bash
sudo bash ./change-server.sh
```

The script displays the current URL and prompts for the new one. For unattended changes, append `-Server https://monitor.example.com:7043/` on Windows or `--server https://monitor.example.com:7043/` on Linux.

Check that you trust the new URL first. The script uses the existing certificate policy and sends the Agent credential to the new Gateway to check the Agent and device IDs. It stops the Agent and Updater, updates both service settings and restarts them. Identity verification and rebinding share a four-minute deadline. The Windows script waits up to five minutes for each maintenance operation. If verification fails, the settings stay unchanged. If startup fails, the script attempts to restore the previous configuration. Device history and queued data are preserved.

Under **Hosts & updates**, verify that the original host's heartbeat continues to advance. Moving to an unrelated platform requires a separate registration.

<a id="uninstall"></a>

## Uninstall the Agent

To uninstall locally, open **Uninstall** on the installation page. The default procedure keeps local data. For a full local cleanup, add `-Purge` on Windows or `--purge` on Linux. Uninstalling the Agent leaves the device and its history on the platform.

---

[Inspect host performance and logs](hosts.md) · [Change collection settings and update the Agent](agent-settings.md)
