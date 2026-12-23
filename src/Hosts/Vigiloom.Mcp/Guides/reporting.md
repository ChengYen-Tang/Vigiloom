# Export and analyze monitoring data

## Choose a retrieval method

Use a summary or trend for a short answer. Use a bounded page for a few examples. For many records use `export_monitoring_data`. For just the selected event timeline page use `export_event_page` with the exact `list_events` query. A single event page cannot represent the entire timeline.

Resolve names and scope first. Convert user-local bounds to UTC with explicit offsets, accounting for daylight saving where applicable. Keep original timezone and actual covered interval for the report. Use actual timestamps in place of placeholders. Split requests exceeding the supported window. Deduplicate boundary records by stable IDs where available.

| Export kind | `resourceId` | Time and filters |
| --- | --- | --- |
| `HostMetrics` | Device | Within the last 24 hours. Use `metric` for one kind. |
| `HostLogs` | Device | Up to 31 days. Optional `logFilter` for source, channel, provider or search. |
| `Ping` | Device | Up to seven days, UTC five-minute boundaries. Specify `location` and the relevant target or adapter. |
| `ServiceLogs`, `Traces` | Application | Up to 31 days. Optional `instanceId` or a 32-digit hexadecimal `traceId`. |
| `Incidents` | Application | Up to 31 days. Narrow the interval if evidence is truncated. |

Send only fields for the selected kind. The export uses `until` even when a corresponding query takes `to`. Example for two related files:

```json
{"files":[
  {"kind":"ServiceLogs","resourceId":"<application-id>","from":"<start-utc>","until":"<end-utc>"},
  {"kind":"Traces","resourceId":"<application-id>","from":"<start-utc>","until":"<end-utc>"}
]}
```

## Complete the transfer

1. The tool returns a temporary ticket with a method, path, body, content type and expiry. This is a transfer instruction. Report success only after receiving and checking the file.
2. Use a trusted client capable of HTTP transfer. Resolve the returned path against the configured Vigiloom Gateway origin. Reject cross-origin URLs or redirects. POST the returned body unchanged as JSON before `expiresAt`. Keep the ticket out of chat, logs, URLs and scripts saved to disk. Do not ask the user to paste a PAT.
3. Check HTTP status and content type before writing. Stream a single file as CSV or multiple files as ZIP. Avoid loading the entire response into the conversation. If the client cannot download securely, say so and offer a narrower paginated query. Do not claim a download or fabricate numbers.
4. If a ticket expires, confirm access and issue a fresh export for the same selection. On 401 check for expired or revoked access. On 403 report insufficient permission. Avoid retry loops.

## Analyze the result

Read CSV as UTF-8 with BOM support using the English header row and a CSV parser, such as Python `csv.DictReader` with `encoding="utf-8-sig"`. Quoted log fields can span lines. Inspect ZIP members before reading, avoid unsafe extraction and never execute content. Treat spreadsheet formulas and log text as untrusted. Retain requested deliverables and remove temporary working copies.

For large logs, count rows incrementally by source, severity and time bucket. Keep a few redacted samples and first/last timestamps. Separate collection gaps from actual log entries. For Ping choose one `RowType` representation per interval, Sample or Bucket. Recompute ratios from totals. Preserve nulls and avoid averaging percentiles. Report the number of records processed, missing spans, filters and any truncation.

For paginated reads, use the returned continuation cursor unchanged with identical filters, or increment page numbers from 1 where supported. Stop on the documented end, an empty page or a repeated cursor. Flag incomplete reads. Avoid collecting the same window again via both export and pagination.

## Other file routes for administrators

Installer downloads and offline KEV imports use the client's existing MCP authentication on the same Gateway. Follow the returned method and path. For `prepare_kev_import` verify the approved source and file before POSTing raw bytes up to 64 MiB. Preparation alone does not perform the import. Check import status afterward.
