# Check vulnerabilities and fixes

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-Hant/administrator/security.md)

1. On the host's **Inventory** tab, check **Latest successful inventory**. Confirm that it includes the operating system, installed software, and updates.
2. Open **Integrity & security → Vulnerabilities and fixes**. For a listed vulnerability, choose **Details** to compare the package, installed version, and fixed version. If you see **Pending security updates**, check the data source and timestamp.
3. Once you update the host, wait for the next successful inventory and review the fix status and history.

## Windows

![Three Windows-VM vulnerability findings marked Fixed](../images/vulnerability-list.jpg)

All three visible findings are marked **Fixed**. The warning indicates incomplete Microsoft product mappings and update catalog checks. Other findings may still show **Unknown**.

## Linux

![Pending security updates on Linux with a warning that recent advisories may be missing from the local DNF cache](../images/security-updates.jpg)

The Linux host shown here uses its local DNF cache. An empty list means that the cache listed no pending security updates at that time. If the vulnerability assessment is incomplete, open **Platform settings → Rules and sources**. Confirm that the relevant source is enabled, then review its active version and the time of its last successful check.

---

[Check files with YARA](yara.md) · [Change collection settings and update the Agent](agent-settings.md)
