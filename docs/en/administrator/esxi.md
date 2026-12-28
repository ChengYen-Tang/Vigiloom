# Monitor a VMware ESXi host

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/esxi.md)

Vigiloom reads a single ESXi host through its management API. No Agent installation is required. Use the host's own management address. vCenter endpoints are unsupported.

## Connect and test

1. Check that every HostMonitoring instance can reach TCP port 443 on the host and trusts its TLS certificate. Use a name or IP covered by that certificate.
2. Sign in as an administrator. Open **Devices & hosts → Add device** and select **VMware ESXi**. To reuse an existing Ping device, select **Edit**.
3. Enter the device name and **Primary target**, such as `esx01.example.org`. Enter only a hostname or IP address. Additional targets are used for Ping only.
4. Enter ESXi credentials with read access and select **Test connection**. This checks sign-in and inventory access. The scheduled collection also checks access to traffic counters and diagnostic logs.
5. Select **Enable monitoring**, choose groups and select **Save**. Open **View** after the first successful collection. The platform polls about once a minute.

When editing, leave both credential fields blank to keep the existing credentials. Re-enter both fields to change the management address or rotate the password. Web, Resources and HostMonitoring need the same persistent Data Protection key ring. Back up the keys along with the database.

## Read the host page

- **Ping** shows reachability from Network. **ESXi API** shows the result of the direct connection. If Ping succeeds but the API fails, check the status for a credential, certificate or connectivity issue. Check **Last collected** before relying on a stale snapshot.
- **Performance** retains CPU, memory and adapter traffic samples for 24 hours. Datastore capacity reflects the latest inventory. A remote datastore can appear on several hosts. Count it only once when assessing capacity.
- **Inventory** separates physical adapters and VMkernel interfaces. Look for IP addresses on VMkernel interfaces. Inspect traffic by interface to avoid double counting.
- **Virtual machines** shows only the latest complete guest list for this host. After a migration each host updates on its next successful poll. A failed poll leaves the previous list marked as stale. For guest history, [install an Agent](agent.md) inside the guest.
- **System services** and **Logs** depend on host support and permissions. ESXi requires [Global.Diagnostics](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.DiagnosticManager.html) to read logs. Each supported diagnostic source shows up to 100 recent lines. Each snapshot replaces the previous one. The remaining data stays available if one source fails.

Agent management, integrity checks and vulnerability assessments are disabled on ESXi. Publishing a device exposes only the usual public Ping information. Disabling or archiving stops collection. Permanent deletion removes the device's monitoring data and preserves the operation audit.
