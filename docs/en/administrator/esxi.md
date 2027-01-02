# Monitor a VMware ESXi host

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh/administrator/esxi.md)

Vigiloom reads a single ESXi host through its management API. No Agent installation is required. Use the host's own management address. vCenter endpoints are unsupported.

## Connect and test

1. Check that every HostMonitoring instance can reach the host over HTTPS on port 443. Both connection tests and scheduled polls accept self-signed certificates by default.
2. Sign in as an administrator. Open **Devices & hosts → Add device** and select **VMware ESXi**. To reuse an existing Ping device, select **Edit**.
3. Enter the device name and **Primary target**, such as `esx01.example.org`. Enter only a hostname or IP address. Additional targets are used for Ping only.
4. Enter ESXi credentials with read access and select **Test connection**. This checks sign-in and inventory access. The scheduled collection also checks access to traffic counters and diagnostic logs.
5. Select **Enable monitoring**, choose groups and select **Save**. Open **View** after the first successful collection. The platform polls about once a minute.

When editing, leave both credential fields blank to keep the existing credentials. Re-enter both fields to change the management address or rotate the password. Web, Resources and HostMonitoring need the same persistent Data Protection key ring. Back up the keys along with the database.

## Certificate verification

Direct ESXi connections skip server certificate verification by default, including trust chain, expiration and hostname checks. HTTPS still encrypts traffic, but the client cannot authenticate the host. Use this mode only on a trusted management network to avoid sending credentials to an impersonator.

To enable verification, set `Vigiloom__Esxi__VerifyCertificate=true` on every HostMonitoring instance and restart the service. Each instance must trust the host certificate, and the primary target must match a hostname or IP on the certificate.

## Read the host page

- **Ping** shows reachability from Network. **ESXi API** shows the result of the direct connection. If Ping succeeds but the API fails, check the status for a credential, certificate or connectivity issue. Check **Last collected** before relying on a stale snapshot.
- **Performance** retains CPU, memory and adapter traffic samples for 24 hours. Datastore capacity reflects the latest inventory. A remote datastore can appear on several hosts. Count it only once when assessing capacity.
- **Inventory** separates physical adapters and VMkernel interfaces. Look for IP addresses on VMkernel interfaces. Inspect traffic by interface to avoid double counting.
- **Virtual machines** shows only the latest complete guest list for this host. After a migration each host updates on its next successful poll. A failed poll leaves the previous list marked as stale. For guest history, [install an Agent](agent.md) inside the guest.
- **System services** and **Logs** depend on host support and permissions. ESXi requires [Global.Diagnostics](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.DiagnosticManager.html) to read logs. Each supported diagnostic source shows up to 100 recent lines. Each snapshot replaces the previous one. The remaining data stays available if one source fails.

Agent management, integrity checks and vulnerability assessments are disabled on ESXi. Publishing a device exposes only the usual public Ping information. Disabling or archiving stops collection. Permanent deletion removes the device's monitoring data and preserves the operation audit.

![ESXi inventory lists vmnic0 under Physical adapters and the IP address of vmk0 under VMkernel](../images/esxi-inventory.jpg)

In this example, **ESXi API** is connected even though **Ping** has no data. To find the IP address, look under **VMkernel** for `vmk0`. The physical adapter `vmnic0` has its own MAC address.

<a id="mcp"></a>

## Investigate ESXi load with MCP

**System services** in the console lists service states. To inspect CPU usage and listening ports for ESXi execution units (worlds), [connect an MCP client](mcp.md) and find the ESXi host's device ID with `list_devices`. Call `query_virtualization` once per row, replacing IDs and timestamps.

| Step | Arguments |
| --- | --- |
| 1. Check collection time and find the physical or VMkernel adapter ID | `{"get_esxi_host":{"deviceId":"<host-device-id>","page":1}}` |
| 2. Check CPU, used memory and adapter rates for an interval in the last 24 hours | `{"list_esxi_performance":{"deviceId":"<host-device-id>","from":"<start-utc>","until":"<end-utc>","adapterId":"<adapter-id>","page":1}}` |
| 3. Inspect the latest worlds ranked by CPU and the listening ports | `{"get_esxi_runtime":{"deviceId":"<host-device-id>","page":1}}` |
| 4. Search the most recent diagnostic lines | `{"list_esxi_logs":{"deviceId":"<host-device-id>","search":"timeout","page":1}}` |

In step 3, check `processStatus`, `cpuStatus` and `listenerStatus` separately. World IDs apply only to that snapshot. Per-world memory usage is unavailable. If a spike predates the snapshot, current CPU rankings alone cannot establish its cause. Step 4 searches only the retained lines.
