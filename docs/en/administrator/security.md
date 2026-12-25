# Check vulnerabilities and fixes

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/security.md)

1. On the host's **Inventory** tab, check **Latest successful inventory**. Confirm that it includes the operating system, installed software, and updates.
2. Open **Integrity & security → Vulnerabilities and fixes**. For a listed vulnerability, choose **Details** to compare the package, installed version, and fixed version. If you see **Pending security updates**, check the data source and timestamp.
3. Once you update the host, wait for the next successful inventory and review the fix status and history.

## Windows

![Three Windows-VM vulnerability findings marked Fixed](../images/vulnerability-list.jpg)

All three visible findings are marked **Fixed**. The warning indicates incomplete Microsoft product mappings and update catalog checks. Other findings may still show **Unknown**.

## Linux

### Fedora security advisories

The platform retrieves official advisories by Fedora release and architecture. Hosts only need to report RPM inventory. Search by package, advisory ID, or a CVE mentioned in the advisory. Open **Details** to compare installed and fixed versions and review the remediation history.

- Each row represents one advisory for one package and architecture. Several packages can share an advisory. CVE references help you find an advisory but do not establish individual CVE applicability.
- Multiple installed versions, a vendor mismatch, or a missing advisory can leave a package without conclusive evidence.
- An archived release only has historical coverage. Installing every listed fix cannot rule out later vulnerabilities.

### Local DNF cache

While central assessment is unavailable, the platform can still display pending updates reported by the Agent.

![Pending security updates on Linux with a warning that recent advisories may be missing from the local DNF cache](../images/security-updates.jpg)

The Linux host shown here uses its local DNF cache. An empty list means that the cache listed no pending security updates at that time. If the vulnerability assessment is incomplete, open **Platform settings → Rules and sources**. Confirm that the relevant source is enabled, then review its active version and the time of its last successful check.

---

[Check files with YARA](yara.md) · [Change collection settings and update the Agent](agent-settings.md)
