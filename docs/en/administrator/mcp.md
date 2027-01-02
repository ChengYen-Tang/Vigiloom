# Connect an AI client with MCP

[Administrator guide](README.md) · [Deployment](../installation/mcp.md) · [繁體中文](../../zh-tw/administrator/mcp.md)

1. Open the username menu and select **Personal access tokens → Create PAT**. Enter a name and a lifetime of 1–365 days (default 30). Enter `0` for a token that never expires. Select **MCP**. To use the same PAT for the API, select **API** too.
2. Choose the access level, enter your current password and select **Create PAT**. Copy the displayed MCP URL and save the PAT in the client’s secret store. The PAT appears only once.
3. Select **Streamable HTTP** and the displayed Gateway URL ending in `/mcp`. Configure the client to send `Authorization: Bearer <PAT>` with each request. Use HTTPS. Keep the token out of chat, URLs and tool arguments.
4. List tools and call `list_groups` with `{"page":1}`. Use a returned ID as `groupId` in `get_workspace`. See the [tool inventory](../../mcp-coverage.md).

Read only permits monitoring queries and exports. Administrator also permits configuration changes and operations. Both roles exclude account, permission and credential management. Require confirmation in the AI client before permanent deletion, disclosure, upgrades or rollbacks. Read the current resource version before editing.

## Read the built-in guides

Vigiloom supplies brief instructions and a guide index during MCP initialization. No separate Skill installation is required. In a client that supports MCP resources, list the guides with `resources/list` and read one with `resources/read`. For example, ask the agent to read `vigiloom://guides/host` and check why a computer stopped sending logs. The URI belongs to the MCP connection.

The English guides cover monitoring, operations, troubleshooting and issue reporting. Both roles can read them. Administrator actions still require the corresponding PAT permission. Some clients do not automatically read resources or pass instructions to the model. Reconnect after a server upgrade to refresh the instructions and tools. The [guide files](../../../src/Hosts/Vigiloom.Mcp/Guides/) are also available in the repository.

## Try a read-only check

Ask the assistant to “Check the Self group only. Report healthy and affected service counts, the observation time and instances needing attention. Make no changes.” Compare the result with [Self](self.md) in **Overview**. Calling `get_workspace` without `groupId` excludes Self. Use `list_groups` to find the group with `isSelf=true` and pass its ID.

<a id="compare"></a>

## Cross-check the overview with read-only queries

> For the Taipei group over the last hour, list the three hosts with the highest disk usage. Include volume, free space and sample time. Find the service with the longest affected time in that window and report coverage and individual checks. Flag missing data and make no changes.

1. Match the group and time range in [Overview](overview.md#triage). Omit both `hours` and `rankBy` for a summary and group list. For rankings, call `get_workspace` with `hours` (1 or 24) and `rankBy` (`Cpu` by default, or `Memory` or `Disk`). Use 1 and `Disk` here.
2. Check the UTC bounds in `insights`. Rankings include up to ten hosts and ten services. **Latest changes** shows three transitions overall. MCP returns up to three each for Agent, Ping and services. To reproduce the list, combine their `recentChanges`, sort by `at` descending and take the first three. Flag incomplete results if `unavailable` or `changesUnavailable` is true.
3. Use the application ID to inspect [individual checks](telemetry.md#health-history). Without time bounds, `list_health_observations` returns the latest result per target. For history, supply both `from` and `to` in UTC for up to seven days. Start at page 1 and keep the bounds fixed while `hasMore` is true. For [instance dependencies](self.md), check `checkedAt` and `dependenciesStale` before reporting current health.

## Diagnose Vigiloom and report a problem

**Start with a read-only diagnosis.** Ask the assistant to use the [platform diagnostics guide](../../../src/Hosts/Vigiloom.Mcp/Guides/diagnostics.md).

> Read `vigiloom://guides/diagnostics`. Today from 10:00 to 10:15 Taipei time, only one Network instance in Self was unhealthy. Compare its checks and logs with its peers over that interval. Give me confirmed facts, missing evidence and the next check. Make no changes.

If MCP itself is unavailable, open **Outside MCP** in `src/Hosts/Vigiloom.Mcp/Guides/diagnostics.md` in the source for your Server version. With Read only access, the assistant should identify administrator checks it could not perform.

**Prepare a draft.** Use the [issue reporting guide](../../../src/Hosts/Vigiloom.Mcp/Guides/issues.md).

> Read `vigiloom://guides/issues` and draft a GitHub issue from the diagnosis. Include versions, deployment, impact, reproduction steps, expected and actual results, UTC times and redacted evidence. Mark unknowns and do not submit.

[Vigiloom Issues](https://github.com/ChengYen-Tang/Vigiloom/issues) is public. Check the title, body and attachments for secrets, internal network details and personal information. Report suspected vulnerabilities or credential leaks privately.

Vigiloom MCP does not manage GitHub credentials. After you review and explicitly approve the content, the assistant can use a separately authorized GitHub integration, `gh`, browser or API. You can also copy the draft and file it in a browser without installing `gh`.

## Use grouped tools

Pass arguments directly to standalone tools. For grouped tools, choose one operation and place its arguments under its name. Use `{}` for an operation without arguments. See the [tool map](../../mcp-coverage.md#role-and-api-map) for operations and permissions.

| Task | Tool | Arguments |
| --- | --- | --- |
| Inspect a group | `query_groups` | `{"get_group":{"id":"<group-id>"}}` |
| Compare latest disk usage and service stability over 24 hours | `get_workspace` | `{"groupId":"<group-id>","hours":24,"rankBy":"Disk"}` |
| Find the active Agent ID | `query_devices` | `{"get_device_agent":{"deviceId":"<device-id>"}}` |
| Rank the latest processes by CPU | `query_host_inventory` | `{"list_host_runtime":{"deviceId":"<device-id>","agentId":"<agent-id>","source":"HostProcesses","sort":"-cpu"}}` |
| Check which process listens on TCP 443 | `query_host_inventory` | `{"list_host_runtime":{"deviceId":"<device-id>","agentId":"<agent-id>","source":"HostListeners","protocol":"tcp","port":443}}` |
| Inspect instances and dependency checks | `query_applications` | `{"list_application_instances":{"id":"<application-id>","page":1}}` |
| Inspect adapters and rates | `query_host_metrics` | `{"list_host_network":{"deviceId":"<device-id>"}}` |
| List individual health checks | `query_application_health` | `{"list_health_observations":{"id":"<application-id>","from":"<start-utc>","to":"<end-utc>"}}` |
| Find powered-off VMs | `query_virtualization` | `{"list_virtual_machines":{"deviceId":"<host-device-id>","power":"Off"}}` |
| Inspect standalone ESXi storage and services | `query_virtualization` | `{"get_esxi_host":{"deviceId":"<host-device-id>"}}` |
| Check an Agent version assignment | `query_devices` | `{"get_agent_version":{"agentId":"<agent-id>"}}` |
| Check a YARA scan | `query_yara_scans` | `{"get_yara_scan":{"deviceId":"<device-id>","scanId":"<scan-id>"}}` |
| List schedules (Administrator) | `read_schedules` | `{"list_schedules":{}}` |

For [process snapshots](hosts.md#runtime), prefix a sort field with `-` for descending order. Check `appliedSort` and keep filters and sorting fixed across pages. Restart at page 1 if `observedAt` changes. For [network traffic](hosts.md#traffic), match readings to inventory by adapter ID and verify the Agent ID and sample time. Leave missing rates unknown.

For [Hyper-V, KVM](hosts.md#vms) and [standalone ESXi](esxi.md#mcp), read `vigiloom://guides/virtualization`. Use the parent host's device ID. After a migration, compare collection status and snapshot times on both hosts. A stale or inaccessible snapshot cannot confirm that a VM disappeared.

## Download data

Call `export_monitoring_data` with an array of files. Substitute the application ID and UTC interval.

```json
{"files":[{"kind":"Traces","resourceId":"<application-id>","from":"2026-12-01T00:00:00Z","until":"2026-12-01T01:00:00Z"}]}
```

POST only the returned JSON `body` to the returned `path` on the same Gateway within five minutes. Keep the ticket private. Stream the response to a local file. One selection returns UTF-8 CSV with BOM and English headers. Multiple selections return ZIP. For Python use `encoding="utf-8-sig"` with `csv.DictReader`. Use `export_event_page` for one filtered timeline page.

| Kind | Scope |
| --- | --- |
| HostLogs, HostMetrics | Device ID. Host metrics are limited to the last 24 hours. |
| Ping | Device ID, location, UTC five-minute boundaries, up to seven days. Filter by target or adapter. Select either Sample or Bucket rows to avoid counting the same period twice. |
| ServiceLogs, Traces, Incidents | Application ID. Narrow the interval if the evidence query reaches its limit. |

Other intervals cover up to 31 days. For installer downloads and offline KEV uploads, use the returned method and path with the client's existing MCP authentication. These transfers require Administrator.

## Revocation and troubleshooting

Revoke the PAT under [Personal access tokens](credentials.md) in the username menu. This blocks new calls and unused download tickets. For HTTP 401, check the token, its lifetime and whether it allows MCP. If a tool is missing, check permissions and reconnect.
