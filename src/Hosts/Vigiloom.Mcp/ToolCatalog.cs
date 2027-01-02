using ModelContextProtocol.Server;

namespace Vigiloom.Mcp;

internal static class ToolCatalog
{
    public static void GroupTools(McpServerOptions options)
    {
        McpServerPrimitiveCollection<McpServerTool> tools = options.ToolCollection
            ?? throw new InvalidOperationException("Missing MCP tools.");
        Dictionary<string, McpServerTool> registered = tools.ToDictionary(tool => tool.ProtocolTool.Name);
        void Combine(string name, params string[] actions)
        {
            McpServerTool[] members = actions.Select(action => registered[action]).ToArray();
            ToolGroup group = new(name, members);
            foreach (McpServerTool member in members)
                if (!tools.Remove(member)) throw new InvalidOperationException($"Duplicate MCP action: {member.ProtocolTool.Name}");
            tools.Add(group);
        }

        Combine("query_applications", "get_application", "list_application_instances", "list_deployment_links");
        Combine("query_application_health", "get_application_health", "get_application_health_history", "list_health_observations", "list_application_incidents");
        Combine("query_application_telemetry", "get_application_metrics", "list_application_logs", "list_application_traces");
        Combine("query_devices", "get_device", "list_device_groups", "get_device_agent", "get_agent_status", "get_agent_version");
        Combine("query_groups", "get_group", "list_group_devices", "list_group_services", "get_group_latency");
        Combine("query_host_logs", "get_host_log_status", "list_host_logs", "get_host_log");
        Combine("query_virtualization", "list_virtual_machines", "get_esxi_host", "get_esxi_runtime", "list_esxi_logs", "list_esxi_performance");
        Combine("query_host_metrics", "list_host_metrics", "list_host_metric_series", "get_host_metric_trend", "list_host_network");
        Combine("query_host_inventory", "get_host_inventory", "list_host_software", "list_host_runtime", "list_inventory_changes", "get_inventory_chunk", "get_pending_updates");
        Combine("query_vulnerabilities", "list_vulnerabilities", "get_vulnerability_history", "get_device_baseline");
        Combine("query_detections", "list_sigma_events", "list_sigma_gaps", "list_ioc_detections");
        Combine("query_integrity", "get_integrity", "list_integrity_changes", "get_integrity_chunk");
        Combine("query_ping", "get_ping_status", "list_ping_history");
        Combine("query_speed_tests", "list_speed_tests", "get_speed_test");
        Combine("query_alerts", "list_workspace_alerts", "list_alerts", "list_notifications");
        Combine("query_published_status", "get_published_summary", "list_published_groups", "list_published_devices", "list_published_applications", "get_published_latency", "get_published_health", "get_published_health_periods");
        Combine("query_yara_scans", "list_yara_scans", "get_yara_scan");
        Combine("read_agent_settings", "get_agent_settings", "get_agent_metric_settings", "get_agent_queue_capacity", "get_inventory_settings", "get_metric_threshold");
        Combine("read_agent_sync", "get_agent_settings_status", "get_agent_queue_capacity_status", "get_inventory_settings_status");
        Combine("read_agent_inbox", "get_agent_inbox_settings", "preview_agent_inbox_settings", "get_agent_replay_policy");
        Combine("read_agent_releases", "get_agent_installer", "list_agent_releases");
        Combine("read_application_setup", "get_application_registration", "list_managed_instances", "get_telemetry_rejections");
        Combine("read_health_checks", "get_health_networks", "list_health_network_revisions", "get_health_target", "list_health_targets", "list_latest_health_checks");
        Combine("read_host_collection", "list_host_log_sources", "list_integrity_scopes");
        Combine("read_intelligence", "list_intelligence_sources", "list_intelligence_revisions", "get_advisory_import", "list_signature_files", "list_ioc_issues", "get_signature_evidence", "list_sigma_revision_rules");
        Combine("read_line", "get_line_settings", "list_line_deliveries", "get_line_delivery");
        Combine("read_network_settings", "get_ping_settings", "get_speed_settings", "get_ping_retention", "preview_ping_retention", "get_speed_retention", "preview_speed_retention");
        Combine("read_platform_status", "get_platform_health", "get_jobs");
        Combine("read_publication", "get_publication", "preview_publication", "preview_published_latency");
        Combine("read_monitoring_settings", "get_telemetry_retention", "preview_telemetry_retention", "get_audit_retention", "preview_audit_retention", "get_stability_settings");
        Combine("read_sigma_rules", "list_sigma_rules", "list_sigma_rule_states", "get_sigma_test_evidence");
        Combine("read_baseline", "get_baseline_check", "get_baseline_draft", "get_active_baseline");
        Combine("read_yara_rules", "preview_yara_rule", "list_yara_rules", "get_yara_rule", "list_yara_scopes");
        Combine("read_schedules", "list_schedules", "get_scheduled_run");
        Combine("configure_agent", "update_agent_settings", "update_agent_metric_settings", "update_agent_queue_capacity", "update_inventory_settings", "update_metric_threshold");
        Combine("configure_agent_inbox", "update_agent_inbox_settings", "activate_agent_inbox_cleanup", "change_agent_replay_phase");
        Combine("manage_application", "set_application_stopped", "set_application_archived", "set_instance_retired", "end_deployment_link");
        Combine("manage_device", "update_device", "set_device_archived");
        Combine("manage_group", "update_group", "change_group_devices", "change_group_services");
        Combine("configure_health_checks", "update_health_networks", "update_health_target");
        Combine("manage_integrity_scope", "update_integrity_scope", "retire_integrity_scope");
        Combine("manage_intelligence", "update_intelligence_policy", "abandon_advisory_import", "activate_intelligence_revision", "revoke_intelligence_revision");
        Combine("configure_line", "update_line_settings", "update_line_group");
        Combine("manage_host_log_source", "update_host_log_source", "retire_host_log_source");
        Combine("configure_network", "update_ping_settings", "update_ping_retention", "update_speed_settings", "update_speed_retention");
        Combine("configure_monitoring", "update_telemetry_retention", "update_audit_retention", "update_stability_settings");
        Combine("configure_baseline", "save_baseline_draft", "record_baseline_exception");
        Combine("configure_yara", "save_yara_rule", "set_yara_scope_rule");
        Combine("run_schedule", "trigger_schedule", "requeue_scheduled_run");
        Combine("add_monitoring_target", "create_device", "create_group", "register_application");
        Combine("add_host_collection", "create_integrity_scope", "create_host_log_source");
        Combine("cache_agent_release", "cache_agent_installer", "cache_agent_package");
        Combine("run_yara_scan", "start_yara_scan", "start_saved_yara_scan");
    }
}
