# Vigiloom MCP · Web coverage

[English guide](en/administrator/mcp.md) · [繁體中文](zh-tw/administrator/mcp.md)

## Web routes and tool families

Every row requires a personal access token (PAT) with MCP access, including public views. The next table separates read-only access from administrator operations. The linked tool implementations show the exact inputs and per-operation API calls.

| Web routes | Tool families |
| --- | --- |
| `/devices/{Id:guid}/agent-version` | [Package](../src/Hosts/Vigiloom.Mcp/Tools/PackageTools.cs) |
| `/devices/agent-install` · `/devices/agent/install` · `/settings/agent-packages` | [Package](../src/Hosts/Vigiloom.Mcp/Tools/PackageTools.cs), [File](../src/Hosts/Vigiloom.Mcp/Tools/FileTools.cs), [Host](../src/Hosts/Vigiloom.Mcp/Tools/HostTools.cs) |
| `/settings/agents` · `/devices/{Id:guid}/agent-settings` | [AgentPolicy](../src/Hosts/Vigiloom.Mcp/Tools/AgentPolicyTools.cs), [Inventory](../src/Hosts/Vigiloom.Mcp/Tools/InventoryTools.cs), [Inbox](../src/Hosts/Vigiloom.Mcp/Tools/InboxTools.cs) |
| `/services/discovery` | [Overview](../src/Hosts/Vigiloom.Mcp/Tools/OverviewTools.cs), [ApplicationManagement](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationManagementTools.cs) |
| `/services` | [ApplicationManagement](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationManagementTools.cs), [Application](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs), [Group](../src/Hosts/Vigiloom.Mcp/Tools/GroupTools.cs) |
| `/services/{Id:guid}` · `/services/{Id:guid}/instances` · `/services/{Id:guid}/health` · `/services/{Id:guid}/incident-evidence` | [Application](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationTools.cs), [ApplicationManagement](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationManagementTools.cs), [Health](../src/Hosts/Vigiloom.Mcp/Tools/HealthTools.cs), [Export](../src/Hosts/Vigiloom.Mcp/Tools/ExportTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs) |
| `/devices/archived` | [Device](../src/Hosts/Vigiloom.Mcp/Tools/DeviceTools.cs) |
| `/devices/{Id:guid}` · VM and ESXi tabs | [Virtualization](../src/Hosts/Vigiloom.Mcp/Tools/Virtualization/VirtualizationTools.cs) |
| `/settings/audit` | [Event](../src/Hosts/Vigiloom.Mcp/Tools/EventTools.cs), [Retention](../src/Hosts/Vigiloom.Mcp/Tools/RetentionTools.cs) |
| `/devices` | [Device](../src/Hosts/Vigiloom.Mcp/Tools/DeviceTools.cs), [Group](../src/Hosts/Vigiloom.Mcp/Tools/GroupTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs) |
| `/devices/{Id:guid}` · `/devices/{Id:guid}/ping` · `/devices/{Id:guid}/ping-history` | [Device](../src/Hosts/Vigiloom.Mcp/Tools/DeviceTools.cs), [Group](../src/Hosts/Vigiloom.Mcp/Tools/GroupTools.cs), [Host](../src/Hosts/Vigiloom.Mcp/Tools/HostTools.cs), [Inventory](../src/Hosts/Vigiloom.Mcp/Tools/InventoryTools.cs), [Integrity](../src/Hosts/Vigiloom.Mcp/Tools/IntegrityTools.cs), [Finding](../src/Hosts/Vigiloom.Mcp/Tools/FindingTools.cs), [Network](../src/Hosts/Vigiloom.Mcp/Tools/NetworkTools.cs), [Export](../src/Hosts/Vigiloom.Mcp/Tools/ExportTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs), [ApplicationManagement](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationManagementTools.cs) |
| `/groups` · `/groups/{Id:guid}` | [Group](../src/Hosts/Vigiloom.Mcp/Tools/GroupTools.cs), [Publication](../src/Hosts/Vigiloom.Mcp/Tools/PublicationTools.cs) |
| `/workspace/trends` | [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs), [Overview](../src/Hosts/Vigiloom.Mcp/Tools/OverviewTools.cs), [Network](../src/Hosts/Vigiloom.Mcp/Tools/NetworkTools.cs) |
| `/devices/{Id:guid}/host-logs/{AgentId:guid}/{MessageId:guid}` | [Host](../src/Hosts/Vigiloom.Mcp/Tools/HostTools.cs), [Export](../src/Hosts/Vigiloom.Mcp/Tools/ExportTools.cs) |
| `/devices/{Id:guid}/log-sources` · `/devices/{Id:guid}/log-sources/{SourceId:guid}` | [LogSource](../src/Hosts/Vigiloom.Mcp/Tools/LogSourceTools.cs), [Host](../src/Hosts/Vigiloom.Mcp/Tools/HostTools.cs) |
| `/devices/{Id:guid}/metric-threshold` | [MetricThreshold](../src/Hosts/Vigiloom.Mcp/Tools/MetricThresholdTools.cs) |
| `/devices/{Id:guid}/vulnerabilities` | [Finding](../src/Hosts/Vigiloom.Mcp/Tools/FindingTools.cs), [Inventory](../src/Hosts/Vigiloom.Mcp/Tools/InventoryTools.cs) |
| `/devices/{Id:guid}/integrity-scopes` · `/devices/{Id:guid}/integrity-scopes/{ScopeId:guid}` | [Integrity](../src/Hosts/Vigiloom.Mcp/Tools/IntegrityTools.cs), [Scan](../src/Hosts/Vigiloom.Mcp/Tools/ScanTools.cs) |
| `/settings/intelligence` | [Intelligence](../src/Hosts/Vigiloom.Mcp/Tools/IntelligenceTools.cs), [Rule](../src/Hosts/Vigiloom.Mcp/Tools/RuleTools.cs), [File](../src/Hosts/Vigiloom.Mcp/Tools/FileTools.cs) |
| `/events` · `/security` | [Event](../src/Hosts/Vigiloom.Mcp/Tools/EventTools.cs), [Finding](../src/Hosts/Vigiloom.Mcp/Tools/FindingTools.cs), [Host](../src/Hosts/Vigiloom.Mcp/Tools/HostTools.cs), [Application](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationTools.cs), [Scan](../src/Hosts/Vigiloom.Mcp/Tools/ScanTools.cs), [Export](../src/Hosts/Vigiloom.Mcp/Tools/ExportTools.cs) |
| `/settings/jobs` · `/settings/health` | [Platform](../src/Hosts/Vigiloom.Mcp/Tools/PlatformTools.cs), [Schedule](../src/Hosts/Vigiloom.Mcp/Tools/ScheduleTools.cs) |
| `/settings/line` | [Line](../src/Hosts/Vigiloom.Mcp/Tools/LineTools.cs) |
| `/notifications` | [Platform](../src/Hosts/Vigiloom.Mcp/Tools/PlatformTools.cs), [Line](../src/Hosts/Vigiloom.Mcp/Tools/LineTools.cs) |
| `/` · `/workspace` | [Overview](../src/Hosts/Vigiloom.Mcp/Tools/OverviewTools.cs), [Group](../src/Hosts/Vigiloom.Mcp/Tools/GroupTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs) |
| `/settings/ping/retention` | [PingSettings](../src/Hosts/Vigiloom.Mcp/Tools/PingSettingsTools.cs) |
| `/settings/ping` | [PingSettings](../src/Hosts/Vigiloom.Mcp/Tools/PingSettingsTools.cs), [Network](../src/Hosts/Vigiloom.Mcp/Tools/NetworkTools.cs) |
| `/settings/publication/{Kind}/{Id:guid}` | [Publication](../src/Hosts/Vigiloom.Mcp/Tools/PublicationTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs) |
| `/devices/{Id:guid}/yara-scans` | [Scan](../src/Hosts/Vigiloom.Mcp/Tools/ScanTools.cs) |
| `/settings` | [Platform](../src/Hosts/Vigiloom.Mcp/Tools/PlatformTools.cs), [AgentPolicy](../src/Hosts/Vigiloom.Mcp/Tools/AgentPolicyTools.cs), [Health](../src/Hosts/Vigiloom.Mcp/Tools/HealthTools.cs), [Inbox](../src/Hosts/Vigiloom.Mcp/Tools/InboxTools.cs), [Retention](../src/Hosts/Vigiloom.Mcp/Tools/RetentionTools.cs) |
| `/speed-tests` · `/speed` · `/speed-tests/{RunId:guid}` | [Network](../src/Hosts/Vigiloom.Mcp/Tools/NetworkTools.cs) |
| `/settings/speed/retention` | [SpeedSettings](../src/Hosts/Vigiloom.Mcp/Tools/SpeedSettingsTools.cs) |
| `/settings/speed` · `/settings/speed-tests` | [SpeedSettings](../src/Hosts/Vigiloom.Mcp/Tools/SpeedSettingsTools.cs), [Network](../src/Hosts/Vigiloom.Mcp/Tools/NetworkTools.cs) |
| `/settings/stability` | [Retention](../src/Hosts/Vigiloom.Mcp/Tools/RetentionTools.cs) |
| `/settings/telemetry-retention` | [Retention](../src/Hosts/Vigiloom.Mcp/Tools/RetentionTools.cs) |

### Web-only routes and scope

- Use `/settings/otlp-networks` to manage the [Gateway OTLP source list](en/administrator/telemetry.md). The health network tools control outbound HTTP probes.
- `/account/*` and `/services/{Id:guid}/report-key` handle identity and secrets. Keep sign-in, roles, PATs, application reporting keys, channel secrets and enrollment secrets out of model arguments.
- `/Error` and `/not-found` are presentation routes.

### Monitoring data

| Web task | MCP equivalent | Interpretation |
| --- | --- | --- |
| Compare host load and service stability | `get_workspace` with hours 1 or 24 | Latest CPU, memory or disk usage and affected service duration. Each ranking returns up to ten rows. Omitting groupId excludes Self. |
| Rank processes or resolve a listener | `query_host_inventory.list_host_runtime` | Check appliedSort, collection times and partial flags before comparing snapshots. |
| Compare adapter rates | `query_host_metrics.list_host_network` and `get_host_metric_trend` | Match by adapter ID. Rates are bytes/s or errors/s. |
| Check service dependencies and probes | `query_applications.list_application_instances` and `query_application_health.list_health_observations` | Omit bounds for latest checks or pass both from and to for up to seven days per request. |
| Inspect current guests and ESXi | [Virtualization guide](../src/Hosts/Vigiloom.Mcp/Guides/virtualization.md) | VM snapshots are host-scoped. Standalone ESXi exposes a diagnostic tail and 24 hours of host performance. |

Two actions on these pages have a narrower scope in MCP.

- Use the [web console for bulk Agent updates](en/administrator/agent-updates.md). `assign_agent_version` takes one Agent ID and revision per call.
- Use the [application list](en/administrator/application.md#manage) to permanently delete an entire application. `delete_application_instance` removes one instance. To archive or restore the application through MCP, use `manage_application` with `set_application_archived`.

## Role and API map

Both roles can use the middle column. Administrators also have the right column. A standalone name is called directly. A bold tool name groups the operations following it. Send exactly one operation per call.

For example, call `list_groups` with `{"page":1}`. Then call `query_groups` with `{"get_group":{"id":"<group-id>"}}`. For a parameterless operation use an empty object, such as `{"list_schedules":{}}` in `read_schedules`. Each result retains the selected operation’s fields.

For task examples, read the [built-in guides](../src/Hosts/Vigiloom.Mcp/Guides/) through `resources/list` and `resources/read`. Use `tools/list` to check the operations available to the connected PAT.

| Family / API | Both roles | Administrator only |
| --- | --- | --- |
| [AgentPolicy](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | **`read_agent_settings`** → `get_agent_settings`, `get_agent_metric_settings`, `get_agent_queue_capacity`<br>**`configure_agent`** → `update_agent_settings`, `update_agent_metric_settings`, `update_agent_queue_capacity`<br>**`read_agent_sync`** → `get_agent_settings_status`, `get_agent_queue_capacity_status`, `get_inventory_settings_status` |
| [ApplicationManagement](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Management) | `list_applications`<br>**`query_applications`** → `list_deployment_links` | **`read_application_setup`** → `get_application_registration`, `list_managed_instances`<br>**`add_monitoring_target`** → `register_application`<br>**`manage_application`** → `set_application_stopped`, `set_application_archived`, `set_instance_retired`, `end_deployment_link`<br>`delete_application_instance`, `create_deployment_link` |
| [Application](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Applications) | **`query_applications`** → `get_application`, `list_application_instances`<br>**`query_application_health`** → `get_application_health`, `get_application_health_history`, `list_health_observations`, `list_application_incidents`<br>**`query_application_telemetry`** → `get_application_metrics`, `list_application_logs`, `list_application_traces` | — |
| [Device](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Resources) | `list_devices`<br>**`query_devices`** → `get_device`, `list_device_groups` | **`add_monitoring_target`** → `create_device`<br>**`manage_device`** → `update_device`, `set_device_archived`<br>`delete_device` |
| [Event](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Activity) | `list_events` | `list_audit_events` |
| [Export](../src/Hosts/Vigiloom.Web/Exports) | `export_monitoring_data`, `export_event_page` | — |
| [File](../src/Hosts/Vigiloom.Mcp/FileTransfers.cs) | — | **`cache_agent_release`** → `cache_agent_installer`<br>**`read_agent_releases`** → `get_agent_installer`<br>`prepare_kev_import` |
| [Finding](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | **`query_vulnerabilities`** → `list_vulnerabilities`, `get_vulnerability_history`, `get_device_baseline`<br>**`query_detections`** → `list_sigma_events`, `list_sigma_gaps`, `list_ioc_detections` | **`configure_baseline`** → `record_baseline_exception` |
| [Group](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Resources) | `list_groups`<br>**`query_groups`** → `get_group`, `list_group_devices`, `list_group_services` | **`add_monitoring_target`** → `create_group`<br>**`manage_group`** → `update_group`, `change_group_devices`, `change_group_services`<br>`delete_group` |
| [Health](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Management) | — | **`read_health_checks`** → `get_health_networks`, `list_health_network_revisions`, `get_health_target`, `list_health_targets`, `list_latest_health_checks`<br>**`configure_health_checks`** → `update_health_networks`, `update_health_target`<br>`create_health_target` |
| [Host](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | **`query_devices`** → `get_agent_status`<br>**`query_host_logs`** → `get_host_log_status`, `list_host_logs`, `get_host_log`<br>**`query_host_metrics`** → `list_host_metrics`, `list_host_metric_series`, `get_host_metric_trend`, `list_host_network` | — |
| [Inbox](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | **`read_agent_inbox`** → `get_agent_inbox_settings`, `preview_agent_inbox_settings`, `get_agent_replay_policy`<br>**`configure_agent_inbox`** → `update_agent_inbox_settings`, `activate_agent_inbox_cleanup`, `change_agent_replay_phase` |
| [Integrity](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | **`query_integrity`** → `get_integrity`, `list_integrity_changes`, `get_integrity_chunk` | **`read_host_collection`** → `list_integrity_scopes`<br>**`add_host_collection`** → `create_integrity_scope`<br>**`manage_integrity_scope`** → `update_integrity_scope`, `retire_integrity_scope` |
| [Intelligence](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | — | **`read_intelligence`** → `list_intelligence_sources`, `list_intelligence_revisions`, `get_advisory_import`, `list_signature_files`, `list_ioc_issues`, `get_signature_evidence`, `list_sigma_revision_rules`<br>**`manage_intelligence`** → `update_intelligence_policy`, `abandon_advisory_import`, `activate_intelligence_revision`, `revoke_intelligence_revision` |
| [Inventory](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | **`query_host_inventory`** → `get_host_inventory`, `list_host_software`, `list_host_runtime`, `list_inventory_changes`, `get_inventory_chunk`, `get_pending_updates` | **`read_agent_settings`** → `get_inventory_settings`<br>**`configure_agent`** → `update_inventory_settings` |
| [Line](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Platform) | — | **`read_line`** → `get_line_settings`, `list_line_deliveries`, `get_line_delivery`<br>**`configure_line`** → `update_line_settings`, `update_line_group`<br>`send_line_test` |
| [LogSource](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | **`read_host_collection`** → `list_host_log_sources`<br>**`add_host_collection`** → `create_host_log_source`<br>**`manage_host_log_source`** → `update_host_log_source`, `retire_host_log_source` |
| [MetricThreshold](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | **`read_agent_settings`** → `get_metric_threshold`<br>**`configure_agent`** → `update_metric_threshold` |
| [Network](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Network) | **`query_ping`** → `get_ping_status`, `list_ping_history`<br>**`query_speed_tests`** → `list_speed_tests`, `get_speed_test` | `cancel_speed_test` |
| [Overview](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Overview) | `get_workspace`<br>**`query_alerts`** → `list_workspace_alerts` | **`read_application_setup`** → `get_telemetry_rejections` |
| [Package](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Packages) | `list_agent_packages`<br>**`query_devices`** → `get_device_agent`, `get_agent_version` | **`read_agent_releases`** → `list_agent_releases`<br>**`cache_agent_release`** → `cache_agent_package`<br>`remove_agent_package`, `assign_agent_version` |
| [PingSettings](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Network) | — | **`read_network_settings`** → `get_ping_settings`, `get_ping_retention`, `preview_ping_retention`<br>**`configure_network`** → `update_ping_settings`, `update_ping_retention` |
| [Platform](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Platform) | **`query_alerts`** → `list_notifications`, `list_alerts` | **`read_platform_status`** → `get_platform_health`, `get_jobs` |
| [Publication](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Applications) | — | **`read_publication`** → `get_publication`, `preview_publication`<br>`update_publication` |
| [Published](../src/Hosts/Vigiloom.Web/Api/PublicationEndpoints.cs) | **`query_groups`** → `get_group_latency`<br>**`query_published_status`** → `get_published_summary`, `list_published_groups`, `list_published_devices`, `list_published_applications`, `get_published_latency`, `get_published_health`, `get_published_health_periods` | **`read_publication`** → `preview_published_latency` |
| [Retention](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Management) | — | **`read_monitoring_settings`** → `get_telemetry_retention`, `preview_telemetry_retention`, `get_audit_retention`, `preview_audit_retention`, `get_stability_settings`<br>**`configure_monitoring`** → `update_telemetry_retention`, `update_audit_retention`, `update_stability_settings` |
| [Rule](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | — | **`read_sigma_rules`** → `list_sigma_rules`, `list_sigma_rule_states`, `get_sigma_test_evidence`<br>`test_sigma_rule`, `set_sigma_rule_state`<br>**`read_baseline`** → `get_baseline_check`, `get_baseline_draft`, `get_active_baseline`<br>**`configure_baseline`** → `save_baseline_draft` |
| [Scan](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | **`query_yara_scans`** → `list_yara_scans`, `get_yara_scan` | **`read_yara_rules`** → `preview_yara_rule`, `list_yara_rules`, `get_yara_rule`, `list_yara_scopes`<br>**`run_yara_scan`** → `start_yara_scan`, `start_saved_yara_scan`<br>`cancel_yara_scan`, `delete_yara_rule`<br>**`configure_yara`** → `save_yara_rule`, `set_yara_scope_rule` |
| [Schedule](../src/Hosts/Vigiloom.Web/Scheduling/ScheduleEndpoints.cs) | — | **`read_schedules`** → `list_schedules`, `get_scheduled_run`<br>**`run_schedule`** → `trigger_schedule`, `requeue_scheduled_run`<br>`remove_schedule`, `delete_scheduled_run` |
| [SpeedSettings](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Network) | — | **`read_network_settings`** → `get_speed_settings`, `get_speed_retention`, `preview_speed_retention`<br>**`configure_network`** → `update_speed_settings`, `update_speed_retention` |
| [Virtualization](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | **`query_virtualization`** → `list_virtual_machines`, `get_esxi_host`, `get_esxi_runtime`, `list_esxi_logs`, `list_esxi_performance` | — |

## Audit and verification

- Identity assigns an MCP actor ID to each MCP-enabled PAT. API requests use the credential ID. Audit names resolve each to its owner, token name and transport. Existing audited commands take it from the authenticated request. Tools do not accept a replacement actor. Credential issuance and revocation remain in Identity.
- Timeline access, host log reads, YARA evidence and CSV exports use the Operations audit flow. Each monitoring export records its kind, resource and time range. The scheduling dashboard records the credential, action, job identifier and result. Routine status reads keep the Web audit behavior.
- [Gateway discovery and access tests](../tests/Vigiloom.Mcp.Tests/GatewayToolTests.cs) compare the full SDK inventory against the registered tool methods, verify the server instructions and guide coverage for every operation, enforce reader restrictions and exercise file endpoints.
- [SQL integration](../tests/Vigiloom.Web.Tests/McpIntegrationTests.cs) covers group writes and deletion, audit events, schedule actions, job status, credential expiry and revocation, and a paginated download. The scan and trace responses are fixtures. [Export tests](../tests/Vigiloom.Web.Tests/MonitoringExportTests.cs) exercise encoding, formula protection, retained Ping aggregates and ZIP.
