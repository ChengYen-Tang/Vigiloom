# Manage host Agents and verify delivery

## Determine what the Agent actually received

Call `query_devices` with `{"get_device_agent":{"deviceId":"<device-id>"}}`, then with `{"get_agent_version":{"agentId":"<agent-id>"}}`. Compare runtime version, target version, revision, update ID and latest result. A desired version can differ from the running version.

Use `query_devices.get_agent_status` to distinguish disabled monitoring, no registration, awaiting the first heartbeat, online, offline and uncertain clock. Compare `lastHeartbeatAt`, `offlineAfterSeconds`, `lastCommittedBatchAt`, queue pressure, replay issues and module failures. A heartbeat proves recent contact. It does not prove that every collector or data stream is working.

## Change collection settings as an administrator

Check whether the request concerns one device or platform defaults. Omitting `deviceId` on supported settings selects platform defaults. Never drop it just because the device lookup failed. Read current overrides and effective values. Preserve unrelated inputs and include the current version when required.

| Concern | Read | Write | Verify on the device |
| --- | --- | --- | --- |
| Heartbeat and modules | `read_agent_settings.get_agent_settings` | `configure_agent.update_agent_settings` | `read_agent_sync.get_agent_settings_status` |
| Performance sampling | `read_agent_settings.get_agent_metric_settings` | `configure_agent.update_agent_metric_settings` | Read back and check new samples at the intended cadence |
| Local queue | `read_agent_settings.get_agent_queue_capacity` | `configure_agent.update_agent_queue_capacity` | `read_agent_sync.get_agent_queue_capacity_status` |
| Inventory | `read_agent_settings.get_inventory_settings` | `configure_agent.update_inventory_settings` | `read_agent_sync.get_inventory_settings_status` |
| One metric series | `read_agent_settings.get_metric_threshold` | `configure_agent.update_metric_threshold` | Read back the same Agent, source and dimension |

Compare the applied revision and observation time when available. If the Agent is offline, report the change as saved and pending. Avoid resubmitting the same change while delivery is pending.

For host log sources use `read_host_collection.list_host_log_sources`. Match the existing channel, journal or file before using `add_host_collection.create_host_log_source`. Use `manage_host_log_source.update_host_log_source` for edits and `manage_host_log_source.retire_host_log_source` for retirement. Check collection status and fresh entries afterward. An idle channel might have no new events.

## Install, upgrade or roll back

1. Distinguish an installer for a new machine from an update package for an enrolled Agent. For administrators, `read_agent_releases.list_agent_releases` lists available builds. Match OS, architecture and CPU compatibility to the target. Do not guess from a version string.
2. For installation use `cache_agent_release.cache_agent_installer` when needed, then `read_agent_releases.get_agent_installer`. Use the authorized client's existing authentication to fetch the returned path on the same Gateway. Keep local administrator credentials outside the conversation. Downloading an installer does not enroll a host.
3. For a managed update or downgrade inspect `list_agent_packages`. With permission, use `cache_agent_release.cache_agent_package` for a missing compatible build. Re-read the local catalog for its package ID.
4. Confirm the exact host, current and requested versions and potential interruption. Pass `agentId`, `packageId` and current `revision` to `assign_agent_version`. Null package ID clears the assignment. It does not request a rollback.
5. Check `query_devices.get_agent_version` for the matching update ID and outcome. Allow time for reconnection and verify the runtime version plus a fresh heartbeat. If unfinished, return the ID and last state. On failure preserve diagnostic evidence and await the administrator's decision. Never roll back automatically.
6. Confirm before using `remove_agent_package`. Verify it is unused and that the administrator no longer needs it for offline rollback.

See the operations guide for server receipt retention and replay. Local buffering and server receipts have different lifecycles.
