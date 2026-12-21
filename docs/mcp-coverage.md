# Vigiloom MCP · Web coverage

[English guide](en/administrator/mcp.md) · [繁體中文](zh-tw/administrator/mcp.md)

## Web routes and tool families

Every row requires a personal access token (PAT) with MCP access, including public views. The next table separates read-only access from administrator operations. The linked tool implementations show the exact inputs and per-operation API calls.

| Web routes | Tool families |
| --- | --- |
| `/settings/log-quota` · `/settings/trace-quota` | [Quota](../src/Hosts/Vigiloom.Mcp/Tools/QuotaTools.cs) |
| `/devices/{Id:guid}/agent-version` | [Package](../src/Hosts/Vigiloom.Mcp/Tools/PackageTools.cs) |
| `/devices/agent-install` · `/devices/agent/install` · `/settings/agent-packages` | [Package](../src/Hosts/Vigiloom.Mcp/Tools/PackageTools.cs), [File](../src/Hosts/Vigiloom.Mcp/Tools/FileTools.cs), [Host](../src/Hosts/Vigiloom.Mcp/Tools/HostTools.cs) |
| `/settings/agents` · `/devices/{Id:guid}/agent-settings` | [AgentPolicy](../src/Hosts/Vigiloom.Mcp/Tools/AgentPolicyTools.cs), [Inventory](../src/Hosts/Vigiloom.Mcp/Tools/InventoryTools.cs), [Inbox](../src/Hosts/Vigiloom.Mcp/Tools/InboxTools.cs) |
| `/services/discovery` | [Overview](../src/Hosts/Vigiloom.Mcp/Tools/OverviewTools.cs), [ApplicationManagement](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationManagementTools.cs) |
| `/services` | [ApplicationManagement](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationManagementTools.cs), [Application](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs), [Group](../src/Hosts/Vigiloom.Mcp/Tools/GroupTools.cs) |
| `/services/{Id:guid}` · `/services/{Id:guid}/instances` · `/services/{Id:guid}/health` · `/services/{Id:guid}/incident-evidence` | [Application](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationTools.cs), [ApplicationManagement](../src/Hosts/Vigiloom.Mcp/Tools/ApplicationManagementTools.cs), [Health](../src/Hosts/Vigiloom.Mcp/Tools/HealthTools.cs), [Export](../src/Hosts/Vigiloom.Mcp/Tools/ExportTools.cs), [Published](../src/Hosts/Vigiloom.Mcp/Tools/PublishedTools.cs) |
| `/devices/archived` | [Device](../src/Hosts/Vigiloom.Mcp/Tools/DeviceTools.cs) |
| `/settings/audit` | [Event](../src/Hosts/Vigiloom.Mcp/Tools/EventTools.cs), [Retention](../src/Hosts/Vigiloom.Mcp/Tools/RetentionTools.cs) |
| `/settings/collector` · `/settings/collector/sources` | [Overview](../src/Hosts/Vigiloom.Mcp/Tools/OverviewTools.cs), [Collector](../src/Hosts/Vigiloom.Mcp/Tools/CollectorTools.cs) |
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

Account setup, sign-in, roles, credential administration, OTLP keys, channel secrets, enrollment secrets, and error pages have no tools. The client supplies authentication outside of model arguments. Administrative settings that use a secret preserve it.

## Role and API map

Both roles can use the middle column. Administrator also has the right column. Each family links to its client implementation or HTTP endpoints. API paths are internal unless shown in the user guide.

| Family / API | Both roles | Administrator only |
| --- | --- | --- |
| [AgentPolicy](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | `get_agent_settings`, `update_agent_settings`, `get_agent_metric_settings`, `update_agent_metric_settings`, `get_agent_queue_capacity`, `update_agent_queue_capacity`, `get_agent_settings_status`, `get_agent_queue_capacity_status`, `get_inventory_settings_status` |
| [ApplicationManagement](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Management) | `list_applications`, `list_deployment_links` | `get_application_registration`, `register_application`, `relink_application`, `set_application_stopped`, `set_application_archived`, `get_instance_policy`, `update_instance_policy`, `list_managed_instances`, `set_instance_retired`, `delete_application_instance`, `create_deployment_link`, `end_deployment_link` |
| [Application](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Applications) | `get_application`, `list_application_instances`, `get_application_health`, `get_application_health_history`, `list_health_observations`, `get_application_metrics`, `list_application_logs`, `list_application_traces`, `list_application_incidents` | — |
| [Collector](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Management) | — | `list_collectors`, `get_collector`, `list_collector_routes`, `list_collector_observations`, `get_collector_counters`, `register_collector`, `set_collector_route`, `list_telemetry_reception`, `get_telemetry_rejections` |
| [Device](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Resources) | `list_devices`, `get_device`, `list_device_groups` | `create_device`, `update_device`, `set_device_archived`, `delete_device` |
| [Event](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Activity) | `list_events` | `list_audit_events` |
| [Export](../src/Hosts/Vigiloom.Web/Exports) | `export_monitoring_data`, `export_event_page` | — |
| [File](../src/Hosts/Vigiloom.Mcp/FileTransfers.cs) | — | `cache_agent_installer`, `get_agent_installer`, `prepare_kev_import` |
| [Finding](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | `list_vulnerabilities`, `get_vulnerability_history`, `get_device_baseline`, `list_sigma_events`, `list_sigma_gaps`, `list_ioc_detections` | `record_baseline_exception` |
| [Group](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Resources) | `list_groups`, `get_group`, `list_group_devices`, `list_group_services` | `create_group`, `update_group`, `change_group_devices`, `change_group_services`, `delete_group` |
| [Health](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Management) | — | `get_health_networks`, `list_health_network_revisions`, `update_health_networks`, `get_health_target`, `list_health_targets`, `list_latest_health_checks`, `create_health_target`, `update_health_target` |
| [Host](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | `get_agent_status`, `get_host_log_status`, `list_host_logs`, `get_host_log`, `list_host_metrics`, `list_host_metric_series`, `get_host_metric_trend` | — |
| [Inbox](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | `get_agent_inbox_settings`, `preview_agent_inbox_settings`, `update_agent_inbox_settings`, `activate_agent_inbox_cleanup`, `get_agent_replay_policy`, `change_agent_replay_phase` |
| [Integrity](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | `get_integrity`, `list_integrity_changes`, `get_integrity_chunk` | `list_integrity_scopes`, `create_integrity_scope`, `update_integrity_scope`, `retire_integrity_scope` |
| [Intelligence](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | — | `list_intelligence_sources`, `list_intelligence_revisions`, `get_advisory_import`, `list_signature_files`, `list_ioc_issues`, `get_signature_evidence`, `list_sigma_revision_rules`, `update_intelligence_policy`, `abandon_advisory_import`, `activate_intelligence_revision`, `revoke_intelligence_revision` |
| [Inventory](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | `get_host_inventory`, `list_host_software`, `list_host_runtime`, `list_inventory_changes`, `get_inventory_chunk`, `get_pending_updates` | `get_inventory_settings`, `update_inventory_settings` |
| [Line](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Platform) | — | `get_line_settings`, `update_line_settings`, `update_line_group`, `send_line_test`, `list_line_deliveries`, `get_line_delivery` |
| [LogSource](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | `list_host_log_sources`, `create_host_log_source`, `update_host_log_source`, `retire_host_log_source` |
| [MetricThreshold](../src/Infrastructure/Vigiloom.Infrastructure/Clients/HostMonitoring) | — | `get_metric_threshold`, `update_metric_threshold` |
| [Network](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Network) | `get_ping_status`, `list_ping_history`, `list_speed_tests`, `get_speed_test` | `cancel_speed_test` |
| [Overview](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Overview) | `get_workspace`, `list_workspace_alerts` | `list_telemetry_sources` |
| [Package](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Packages) | `list_agent_packages`, `get_device_agent`, `get_agent_version` | `list_agent_releases`, `cache_agent_package`, `remove_agent_package`, `assign_agent_version` |
| [PingSettings](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Network) | — | `get_ping_settings`, `update_ping_settings`, `get_ping_retention`, `preview_ping_retention`, `update_ping_retention` |
| [Platform](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Platform) | `list_notifications`, `list_alerts` | `get_platform_health`, `get_jobs` |
| [Publication](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Applications) | — | `get_publication`, `preview_publication`, `update_publication` |
| [Published](../src/Hosts/Vigiloom.Web/Api/PublicationEndpoints.cs) | `get_group_latency`, `get_published_summary`, `list_published_groups`, `list_published_devices`, `list_published_applications`, `get_published_latency`, `get_published_health`, `get_published_health_periods` | `preview_published_latency` |
| [Quota](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Platform) | — | `get_log_quota`, `update_log_quota`, `get_trace_quota`, `update_trace_quota` |
| [Retention](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Management) | — | `get_telemetry_retention`, `preview_telemetry_retention`, `update_telemetry_retention`, `get_audit_retention`, `preview_audit_retention`, `update_audit_retention`, `get_stability_settings`, `update_stability_settings` |
| [Rule](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | — | `list_sigma_rules`, `list_sigma_rule_states`, `get_sigma_test_evidence`, `test_sigma_rule`, `set_sigma_rule_state`, `get_baseline_check`, `get_baseline_draft`, `get_active_baseline`, `save_baseline_draft` |
| [Scan](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Security) | `list_yara_scans`, `get_yara_scan` | `preview_yara_rule`, `start_yara_scan`, `start_saved_yara_scan`, `cancel_yara_scan`, `list_yara_rules`, `get_yara_rule`, `list_yara_scopes`, `save_yara_rule`, `delete_yara_rule`, `set_yara_scope_rule` |
| [Schedule](../src/Hosts/Vigiloom.Web/Scheduling/ScheduleEndpoints.cs) | — | `list_schedules`, `get_scheduled_run`, `trigger_schedule`, `remove_schedule`, `requeue_scheduled_run`, `delete_scheduled_run` |
| [SpeedSettings](../src/Infrastructure/Vigiloom.Infrastructure/Clients/Network) | — | `get_speed_settings`, `update_speed_settings`, `get_speed_retention`, `preview_speed_retention`, `update_speed_retention` |

## Audit and verification

- Identity assigns an MCP actor ID to each MCP-enabled PAT. API requests use the credential ID. Audit names resolve each to its owner, token name and transport. Existing audited commands take it from the authenticated request. Tools do not accept a replacement actor. Credential issuance and revocation remain in Identity.
- Timeline access, host log reads, YARA evidence and CSV exports use the Operations audit flow. Each monitoring export records its kind, resource and time range. The scheduling dashboard records the credential, action, job identifier and result. Routine status reads keep the Web audit behavior.
- [Gateway discovery and access tests](../tests/Vigiloom.Mcp.Tests/GatewayToolTests.cs) compare the full SDK inventory against the registered tool methods, enforce reader restrictions, and exercise file endpoints.
- [SQL integration](../tests/Vigiloom.Web.Tests/McpIntegrationTests.cs) covers group writes and deletion, audit events, schedule actions, job status, credential expiry and revocation, and a paginated download. The scan and trace responses are fixtures. [Export tests](../tests/Vigiloom.Web.Tests/MonitoringExportTests.cs) exercise encoding, formula protection, retained Ping aggregates and ZIP.
