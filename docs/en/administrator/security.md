# Check vulnerabilities and fixes

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/security.md)

1. On the host's **Inventory** tab, check **Latest successful inventory**. Confirm that it includes the operating system, installed software, and updates.
2. Open **Integrity & security → Vulnerabilities and fixes**. Search by advisory ID or package name and select **Details** to check the evidence. If you see **Pending security updates**, check the data source and timestamp.
3. After patching the host, wait for the next successful inventory. Open **Details → Remediation history** for the finding to check how its status changed.

## Read the finding details

Select **Details** to read the advisory and its impact. Under **Remediation on this host**, check the package, version or installed updates. The advisory guidance applies to the products it lists and remains available after remediation.

Vendor severity, CVSS, EPSS and CISA KEV reflect the available sources. A dash means there is no single value to display, for example when the advisory lists different CVSS scores. Absence from KEV does not establish that the host is safe. When no description is available, follow the CVE or vendor link to the original publication.

## Windows

![Three Windows-VM vulnerability findings marked Fixed](../images/vulnerability-list.jpg)

All three visible findings are marked **Fixed**. **Installed updates** lists the KBs on the host. **Superseded updates** lists the earlier KBs they cover. If the installed KB differs from the advisory, open **Details** to check which KB it replaces or compare build numbers in **Cumulative update chain**.

The warning indicates incomplete Microsoft product mappings and update catalog checks. Review each finding’s status. A dash alone cannot establish that an update is missing.

- **Manual review required** means Microsoft identifies the product as affected and requires additional action, but the platform cannot confirm remediation. Open the details and check the settings and updates specified in the advisory.
- **Inconclusive** means the evidence is insufficient, for example when product applicability is unclear or a restart is pending. Open the details to see why.
- **Fixed** indicates evidence of an installed or superseding update. The details still show any additional action required by the vendor.

## Linux

### Fedora security advisories

The platform retrieves official advisories by Fedora release and architecture. Hosts only need to report RPM inventory. Search by package, advisory ID, or a CVE mentioned in the advisory. Choose **Details → Remediation history** to compare versions across inventories.

- Each row represents one advisory for one package and architecture. Several packages can share an advisory. CVE references help you find an advisory but do not establish individual CVE applicability.
- **No known security advisory** means the current catalog has no match for the package name and architecture. These packages count toward inventory only. This does not guarantee safety.
- **Inconclusive** means reliable evidence is missing, for example because of multiple installed versions, a vendor mismatch, or conflicting fix versions.
- An archived release only has historical coverage. Installing every listed fix cannot rule out later vulnerabilities.

### Local DNF cache

While central assessment is unavailable, the platform can still display pending updates reported by the Agent.

![Pending security updates on Linux with a warning that recent advisories may be missing from the local DNF cache](../images/security-updates.jpg)

The Linux host shown here uses its local DNF cache. An empty list means that the cache listed no pending security updates at that time. If the vulnerability assessment is incomplete, open **Platform settings → Rules and sources**. Confirm that the relevant source is enabled, then review its active version and the time of its last successful check.

---

[Check files with YARA](yara.md) · [Change collection settings and update the Agent](agent-settings.md)
