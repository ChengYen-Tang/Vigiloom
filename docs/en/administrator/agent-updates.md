# Manage packages and update Agents in bulk

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh/administrator/agent-updates.md)

As an administrator, open **Platform settings → Agent packages & updates**. The same **Package library**, **Hosts & updates** and **Update history** tabs are available from **Devices & hosts → Install Agent**.

<a id="packages"></a>

## Download packages to the platform

1. Open **Package library → Sync GitHub releases**. This retrieves the list of releases.
2. Expand a release and select **Cache on platform** for the target OS, architecture and CPU edition. For a mixed fleet, download each required package for the same release.
3. Watch the row for connection, download and verification progress. The update and installer have separate progress indicators. Wait for **Downloaded** before returning to the library.

If the row says **Update saved, installer unavailable**, existing Agents can use the update. Select **Retry** to fetch the installer for [new hosts](agent.md). If it says **Download not confirmed**, reopen the library to check what was saved before retrying missing downloads.

When caching a Windows installer, Resources also fetches tools from GitHub and Microsoft into the `dependencies` subdirectory of the platform package cache. The installer and tools are cached separately. If a tool fails to download, Resources retries when a host requests it. Allow Resources to reach GitHub release assets, `download.sysinternals.com`, `aka.ms` and their download redirect destinations. Share the package directory across Resources replicas.

<a id="installers"></a>

## Choose an installer on GitHub

On [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases), open the desired `agent-v` release and choose one installer for the host. The platform extracts the update from that installer for enrolled hosts.

Choose **Standard** if the host or VM exposes SSE3, SSSE3, SSE4.1, SSE4.2, POPCNT and CX16. If any are missing, choose **Legacy CPU compatibility**.

| Target | Standard | Legacy CPU compatibility |
| --- | --- | --- |
| Windows x64 | `vigiloom-agent-win-x64.zip` | `vigiloom-agent-win-x64-compat.zip` |
| Windows x86 | `vigiloom-agent-win-x86.zip` | `vigiloom-agent-win-x86-compat.zip` |
| Linux x64 | `vigiloom-agent-linux-x64.tar.gz` | `vigiloom-agent-linux-x64-compat.tar.gz` |

`linux-tools-source.tar.gz` contains the source code for bundled Linux tools. You can skip it for installations and updates.

## Choose hosts

1. In the library, find the release and click **Select hosts**. You can also open **Hosts & updates** and choose a **Target version** there.
2. Filter by name or IP, group, OS, current version or connection state before selecting hosts. Changing a filter clears the selection.
3. Select individual hosts or check **Page**. Selections persist across pages. When results span multiple pages, **Select all matching hosts** includes every matching page.
4. Verify the target version and click **Review update**. Choose **Back to selection** if you need to adjust the list.

![Three selected hosts with two win-x64 matches and one host without a compatible package](../images/agent-update.jpg)

In this example, Host 1 has no compatible package. **Update 2 hosts** assigns the release to Host 0 and Host 2. To include Host 1, download the matching package and review the update again. The preview also flags hosts that already have the version installed or assigned, or have yet to report their platform.

## Verify the outcome

Check the assigned and unassigned counts, then open **Update history** for individual results. An assignment records the target version. Once the host reports back, verify that its current version matches the target and its heartbeat continues to update.

- **Awaiting report** — Check the connection state and last heartbeat in **Hosts & updates**.
- **Not assigned. Review again.** Refresh and compare the current and assigned versions before retrying.
- **Failed** — Select the host name to [open the Agent tab](agent-settings.md), review the reason and decide whether to roll back manually.

---

[Install an Agent](agent.md) · [Manage settings and versions on one host](agent-settings.md)
