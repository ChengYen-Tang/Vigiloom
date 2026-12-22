# Review defensive security evidence

Use this for authorized, managed hosts. Start with existing records. A request for a report does not authorize a new scan, rule change or feed import.

## Assess patch exposure and uncertainty

1. Resolve the target and active Agent with `query_devices.get_device_agent`. Inspect `query_host_inventory.get_host_inventory` for OS, build, snapshot time and source status. Query `query_host_inventory.get_pending_updates` with both `deviceId` and `agentId`. Null means unknown. An empty pending list alone cannot establish that every vulnerability is fixed.
2. For Windows compare available update information, installed fixes and the Windows build. For Linux check distribution, release and collected package source. Missing permissions, stale inventory, unsupported systems and incomplete feed coverage should be explicit gaps.
3. Call `query_vulnerabilities.list_vulnerabilities` with the device. Page through both findings and coverage gaps. Preserve the returned `rankingVersion` across pages and restart from page 1 if that ranking becomes invalid.

```json
{"list_vulnerabilities":{"deviceId":"<device-id>","page":1,"gapPage":1}}
```

4. Use `query_vulnerabilities.get_vulnerability_history` with the device and finding IDs, UTC `from` and `until`, then the returned cursor. Confirm the same finding, affected product, observed version, assessment time and recorded state transition. Keep unresolved, confirmed fixed, unknown and accepted exceptions distinct. Disappearance from a filtered page is insufficient evidence of remediation.
5. Report counts by state with affected hosts, evidence timestamps, data gaps and a prioritized remediation summary. For a host fleet, distinguish unique advisories from host–finding pairs.

## Review detections and integrity

- `query_detections.list_sigma_events` and `query_detections.list_sigma_gaps` share the device and window but have independent cursors. Compare both before summarizing rule coverage. `query_detections.list_ioc_detections` uses pages. A match is an investigation lead.
- `query_integrity.get_integrity` shows current monitoring status. Use `query_integrity.list_integrity_changes` for the window and scope. Request `query_integrity.get_integrity_chunk` only for a known snapshot, scope and chunk. Compare with maintenance or deployment records.
- `query_vulnerabilities.get_device_baseline` shows assessment results. For administrators, check `read_baseline.get_active_baseline`, `read_baseline.get_baseline_draft` and `read_baseline.get_baseline_check` before `configure_baseline.save_baseline_draft`. A draft is not active. Use `configure_baseline.record_baseline_exception` only for the approved revision, device, source key and reason. Keep exceptions distinct from fixes.

## Review an authorized YARA job

Use `query_yara_scans.list_yara_scans`, then `query_yara_scans.get_yara_scan` with `deviceId` and `scanId`. Check running, cancellation, time limit, failure, coverage and actual matches separately. Evidence access is audited. This is file matching, separate from patch assessment.

For an explicitly requested defensive scan, confirm host, monitored path, file vs directory and approved rule. Administrators can inspect `read_yara_rules.list_yara_scopes`, `read_yara_rules.list_yara_rules` and `read_yara_rules.get_yara_rule`. Prefer `run_yara_scan.start_saved_yara_scan` for approved rules. Use `run_yara_scan.start_yara_scan` only with trusted supplied rules and bounded scope. Record the scan ID and poll at reasonable intervals. After `cancel_yara_scan` verify the terminal state. An accepted request is not a completed scan.

## Administrator maintenance

- Before changing file monitoring, use `read_host_collection.list_integrity_scopes` to check existing paths, scope IDs and versions. For an approved path use `add_host_collection.create_integrity_scope` or edit the existing scope with `manage_integrity_scope.update_integrity_scope`. Confirm the loss of future coverage before `manage_integrity_scope.retire_integrity_scope`. Verify the resulting scope list, then check the next observation separately.
- For a requested rule change, check `read_yara_rules.preview_yara_rule` before `configure_yara.save_yara_rule`. Treat previews as untrusted. Verify assignments after `configure_yara.set_yara_scope_rule`. Confirm impact before `delete_yara_rule`.
- Review `read_sigma_rules.list_sigma_rules` and `read_sigma_rules.list_sigma_rule_states`. `test_sigma_rule` saves replay results. Check `read_sigma_rules.get_sigma_test_evidence` for the same rule and revision before an authorized `set_sigma_rule_state` change.
- Inspect `read_intelligence.list_intelligence_sources` and `read_intelligence.list_intelligence_revisions` for active coverage. Follow `read_intelligence.get_advisory_import` for progress. For the selected revision use `read_intelligence.list_signature_files`, `read_intelligence.get_signature_evidence`, `read_intelligence.list_ioc_issues` or `read_intelligence.list_sigma_revision_rules` as relevant.
- Confirm source, revision and affected coverage before using `manage_intelligence.update_intelligence_policy`, `manage_intelligence.abandon_advisory_import`, `manage_intelligence.activate_intelligence_revision` or `manage_intelligence.revoke_intelligence_revision`. Read back the active state. For a requested offline KEV upload see the reporting guide.
