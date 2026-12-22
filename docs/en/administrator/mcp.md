# Connect an AI client with MCP

[Administrator guide](README.md) · [Deployment](../installation/mcp.md) · [繁體中文](../../zh-tw/administrator/mcp.md)

1. Open the username menu and select **Personal access tokens → Create PAT**. Enter a name and a lifetime of 1–365 days (default 30). Enter `0` for a token that never expires. Select **MCP**. To use the same PAT for the API, select **API** too.
2. Choose the access level, enter your current password and select **Create PAT**. Copy the displayed MCP URL and save the PAT in the client’s secret store. The PAT appears only once.
3. Select **Streamable HTTP** and the displayed Gateway URL ending in `/mcp`. Configure the client to send `Authorization: Bearer <PAT>` with each request. Use HTTPS. Keep the token out of chat, URLs and tool arguments.
4. List tools and call `list_groups` with `{"page":1}`. Use a returned ID as `groupId` in `get_workspace`. See the [tool inventory](../../mcp-coverage.md).

Read only permits monitoring queries and exports. Administrator also permits configuration changes and operations. Both roles exclude account, permission and credential management. Require confirmation in the AI client before permanent deletion, disclosure, upgrades or rollbacks. Read the current resource version before editing.

## Read the built-in guides

Vigiloom supplies brief instructions and a guide index during MCP initialization. No separate Skill installation is required. In a client that supports MCP resources, list the guides with `resources/list` and read one with `resources/read`. For example, ask the agent to read `vigiloom://guides/host` and check why a computer stopped sending logs. The URI belongs to the MCP connection.

The ten English guides cover monitoring, investigation, network, host, Agent, observability, security, reporting, management and operations. Both roles can read them. Administrator actions still require the corresponding PAT permission. Some clients do not automatically read resources or pass instructions to the model. Reconnect after a server upgrade to refresh the instructions and tools. The [guide files](../../../src/Hosts/Vigiloom.Mcp/Guides/) are also available in the repository.

## Use grouped tools

Refresh the client's tool list after upgrading. Choose one operation per call and put its arguments under the operation name. Use `{}` for an operation without arguments. Check the [tool map](../../mcp-coverage.md#role-and-api-map) to update existing calls.

| Task | Tool | Arguments |
| --- | --- | --- |
| Inspect a group | `query_groups` | `{"get_group":{"id":"<group-id>"}}` |
| Check an Agent version assignment | `query_devices` | `{"get_agent_version":{"agentId":"<agent-id>"}}` |
| Check a YARA scan | `query_yara_scans` | `{"get_yara_scan":{"deviceId":"<device-id>","scanId":"<scan-id>"}}` |
| List schedules (Administrator) | `read_schedules` | `{"list_schedules":{}}` |

## Download data

Call `export_monitoring_data` with an array of files. Substitute the application ID and UTC interval.

```json
{"files":[{"kind":"Traces","resourceId":"<application-id>","from":"2026-12-01T00:00:00Z","until":"2026-12-01T01:00:00Z"}]}
```

POST only the returned JSON `body` to the returned `path` on the same Gateway within five minutes. Keep the ticket private. Stream the response to a local file. One selection returns UTF-8 CSV with BOM and English headers. Multiple selections return ZIP. For Python use `encoding="utf-8-sig"` with `csv.DictReader`. Use `export_event_page` for one filtered timeline page.

| Kind | Scope |
| --- | --- |
| HostLogs, HostMetrics | Device ID. Metrics cover up to 24 hours. |
| Ping | Device ID, location, UTC five-minute boundaries, up to seven days. Filter by target or adapter. Select either Sample or Bucket rows to avoid counting the same period twice. |
| ServiceLogs, Traces, Incidents | Application ID. Narrow the interval if the evidence query reaches its limit. |

Other intervals cover up to 31 days. For installer downloads and offline KEV uploads, use the returned method and path with the client's existing MCP authentication. These transfers require Administrator.

Revoke a credential on the same API tab. New calls and pending download tickets are denied immediately. HTTP 401 indicates missing, invalid, expired or revoked authentication. A tool missing from discovery may require Administrator.
