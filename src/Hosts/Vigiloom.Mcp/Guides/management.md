# Manage resources and visibility

## Before any write

Use the current connection's tool schemas. A guide can describe administrator actions hidden from a read-only PAT. A missing tool may mean insufficient permissions or an older server. Never bypass that boundary through internal APIs. MCP does not administer users, roles, passwords, tokens or enrollment secrets.

1. Identify the exact object and requested change. If names collide, distinguish IDs, group, environment or address. For ambiguous or destructive requests, resolve uncertainty before proceeding.
2. Read the latest object and version. Preserve unchanged properties, including public visibility, group membership, monitoring flags and additional targets. Use the version or revision from that same object. Do not fabricate values for missing fields.
3. Confirm irreversible deletion, public disclosure, service interruption, broad policy changes or other high-impact actions with the user. Include scope and likely impact. Execute only the requested operation.
4. Check the business result and re-read the affected object. If there is a version conflict, compare the intervening change before trying again. If a write times out, check the current state or audit trail before resubmitting. Report partial completion precisely. Do not automatically undo other successful changes.

## Groups and devices

- Find existing targets with `list_groups` and `list_devices`, including archived devices when relevant. Use `add_monitoring_target.create_group` for a new group or `add_monitoring_target.create_device` for a device. A Ping-only device needs no Agent. For monitored hosts use the Agent guide before attempting to create another device.
- To edit a device read `query_devices.get_device` and `query_devices.list_device_groups`. Use `manage_device.update_device`. If following an adapter, use its returned adapter ID, not a guessed MAC or transient address. Check the resulting addresses and current Ping targets.
- To rename a group, read `query_groups.get_group`, then `manage_group.update_group`. To change membership, use `query_groups.list_group_devices` or `query_groups.list_group_services` in `query_groups`. Use `member=false` to find candidates. Apply only the intended additions and removals via `manage_group.change_group_devices` or `manage_group.change_group_services`. Re-read the group version between writes.
- For example, after resolving both IDs and obtaining authorization, call `manage_group` with the following shape to add one device.

```json
{"change_group_devices":{"id":"<group-id>","change":{"version":"<current-group-version>","add":["<device-id>"],"remove":[]}}}
```

Verify membership after saving. Use `manage_device.set_device_archived` for archive or restore. Confirm the exact device and loss of monitoring history before `delete_device`. Confirm `delete_group` separately. The Self group is protected. Removing membership does not require deleting the device.

## Applications and health checks

Use `list_applications` and `read_application_setup.get_application_registration` to avoid duplicates. For `add_monitoring_target.register_application` supply the intended display name, service key, namespace and environment. Verify receipt and health independently. Link an actual deployment with `create_deployment_link`. To end one, retrieve its ID and version through `query_applications.list_deployment_links` and call `manage_application.end_deployment_link`.

Choose the requested scope precisely. `manage_application.set_application_stopped` changes collection. `manage_application.set_application_archived` changes archive status. For an instance, find the current edit version in `read_application_setup.list_managed_instances` before `manage_application.set_instance_retired`. Missing heartbeats alone do not justify retirement. Confirm permanent removal of the selected instance and its dedicated history before `delete_application_instance`.

Inspect `read_health_checks.list_health_targets` and `read_health_checks.get_health_target`. Use `create_health_target` for a new target or `configure_health_checks.update_health_target` for an edit. Verify the next observation. If collection is network-denied, inspect `read_health_checks.get_health_networks` and `read_health_checks.list_health_network_revisions`. Only make an explicitly approved scope change via `configure_health_checks.update_health_networks`. Do not broaden access just to make a check pass.

## Public visibility

Use `read_publication.get_publication` with kind `Group`, `Device` or `Service` and its ID. Compare `read_publication.preview_publication` and, for a device, `read_publication.preview_published_latency`. Check the group's visibility and membership alongside each object's policy. Confirm what anonymous visitors will see. Use `update_publication` with the current version and policy version. Verify the public summary and lists via `query_published_status`. For removal check other public group memberships as well. Report what remains visible without exposing private fields.
