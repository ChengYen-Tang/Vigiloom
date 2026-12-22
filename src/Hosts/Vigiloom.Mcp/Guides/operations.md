# Operate the platform

Most reads here require an administrator PAT. For a read-only session use available workspace, alert, notification and event views. Report which checks could not be performed.

## A job did not run

1. Check `read_platform_status.get_platform_health` for affected dependencies and `read_platform_status.get_jobs` for background execution status. Note observation times. Distinguish a failing dependency from a missing worker or a disabled schedule.
2. Use `read_schedules.list_schedules` to find the recurring schedule ID, cron expression, last run and next due time. Pages start at 1. For a particular execution call `read_schedules` with `{"get_scheduled_run":{"jobId":"<job-id>"}}`. The execution ID differs from the recurring schedule ID.
3. Check whether the task was queued, running, failed or succeeded. For a successful trigger verify the domain outcome, such as a speed run or a cleanup result. Due checks can still suppress the underlying work.
4. If the user wants an immediate run, confirm any repeated side effects. Use `run_schedule.trigger_schedule` with `scheduleId` or `run_schedule.requeue_scheduled_run` with the specific `jobId`. Follow the returned run ID with `read_schedules.get_scheduled_run`. If still active report it as pending.
5. Confirm before `delete_scheduled_run` or `remove_schedule`. Marking a run deleted leaves completed effects intact. The owner may recreate a recurring schedule at startup.

## An alert did not reach LINE

Compare `query_alerts.list_alerts` with `query_alerts.list_notifications` over the same interval. Match source, affected objects and recovery times. Several incidents may contribute to one aggregated message.

Use `read_line.get_line_settings` to check enabled state, destination approval and aggregation interval. Inspect `read_line.list_line_deliveries` and `read_line.get_line_delivery` for the relevant ID. Distinguish pending, failed and accepted deliveries. Acceptance does not establish that someone read the message.

Preserve secrets when using `configure_line.update_line_settings`. Verify the destination before `configure_line.update_line_group`. Send a real message with `send_line_test` only with user confirmation of the approved group. Follow its delivery ID and avoid repeated test messages.

## Change retention safely

Confirm the dataset and old/new windows. Use a preview with the same requested values and version. Explain the estimated effect before reducing retention. Obtain explicit confirmation for history loss. Pass the returned confirmation token when required, without displaying it. If the version or parameters change, repeat the preview.

| Dataset | Read | Preview | Apply |
| --- | --- | --- | --- |
| Ping raw and rollup | `read_network_settings.get_ping_retention` | `read_network_settings.preview_ping_retention` | `configure_network.update_ping_retention` |
| Speed history | `read_network_settings.get_speed_retention` | `read_network_settings.preview_speed_retention` | `configure_network.update_speed_retention` |
| Logs, traces, health and application metrics | `read_monitoring_settings.get_telemetry_retention` | `read_monitoring_settings.preview_telemetry_retention` | `configure_monitoring.update_telemetry_retention` |
| Audit records | `read_monitoring_settings.get_audit_retention` | `read_monitoring_settings.preview_audit_retention` | `configure_monitoring.update_audit_retention` |
| Agent receipt history | `read_agent_inbox.get_agent_inbox_settings` | `read_agent_inbox.preview_agent_inbox_settings` | `configure_agent_inbox.update_agent_inbox_settings` |

Read back settings and distinguish policy persistence from cleanup completion. Do not promise immediate disk reclamation. Host performance history has its own 24-hour window.

For Agent replay, inspect `read_agent_inbox.get_agent_replay_policy` before an authorized `configure_agent_inbox.change_agent_replay_phase`. Confirm separately before `configure_agent_inbox.activate_agent_inbox_cleanup`. Preserve the intended replay window. These actions affect receipt handling across hosts.

For stability detection compare `read_monitoring_settings.get_stability_settings` with incident evidence before any requested `configure_monitoring.update_stability_settings`. Respect the input units and preserve disabled thresholds. Confirm saved values. Use `list_audit_events` for relevant changes with the UTC range and page. A successful settings write alone cannot prove a collector already applied it.
