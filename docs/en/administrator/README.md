# Administrator guide

[Documentation](../README.md) · [繁體中文](../../zh-tw/administrator/README.md)

If the platform has no administrator yet, [complete initial setup](../installation/setup.md).

## Getting started

- [Sign in and read the overview](overview.md)
- [Compare host load and service stability](overview.md#triage)
- [Check Self instances and dependencies](self.md)
- [Create a group and manage members](groups.md)
- [Manage accounts and public access](accounts.md)
- [Manage personal access tokens](credentials.md)
- [Connect an AI client with MCP](mcp.md)

## Devices and hosts

- [Add a Ping device](ping.md)
- [Monitor a VMware ESXi host](esxi.md)
- [Install an Agent on a host](agent.md)
- [Inspect host performance, processes and logs](hosts.md)
- [Check traffic and errors by adapter](hosts.md#traffic)
- [Find busy processes and listening ports](hosts.md#runtime)
- [Check current Hyper-V and KVM guests](hosts.md#vms)
- [Change collection settings and update one Agent](agent-settings.md)
- [Manage packages and update Agents in bulk](agent-updates.md)
- [Check vulnerabilities and fixes](security.md)
- [Check files with YARA](yara.md)
- [Archive, restore, or permanently delete a device](archive.md)

## Applications

- [Add an application](application.md)
- [Stop collection, archive, restore, or delete an application](application.md#manage)
- [Review health history and individual checks](telemetry.md#health-history)
- [Send OTLP and verify telemetry](telemetry.md)
- [Configure application health reports](push-health.md)
- [Investigate application errors and exceptions](evidence.md)

## Network and alerts

- [Check network speed and schedule tests](speed.md)
- [Investigate incidents on the event timeline](events.md)
- [Set up LINE notifications](notifications.md)
