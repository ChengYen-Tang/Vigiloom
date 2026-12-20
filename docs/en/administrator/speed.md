# Check network speed and schedule tests

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-Hant/administrator/speed.md)

Open **Network speed**, select a time range, and compare download and upload speeds on the same chart. The test measures the network connection used by the platform's speed test worker.

If the chart has a gap, find the corresponding entry in **Speed test history** and select **View**. Check whether a test phase timed out or returned too few samples. Treat partial results as indicative only. A missing value does not mean 0 Mbps.

![Download and upload speeds on a shared time axis, showing several drops in upload speed](../images/speed-trend.jpg)

To change the frequency, open **Speed test settings**, check **Enable automatic speed tests**, and set **Interval (hours)**, **Transfer limit (MiB)**, and **Timeout (seconds)**. Save and return to **Network speed** to check **Next run**. Select **View last successful test** to compare with the most recent complete result.

![Speed test schedule with automatic testing enabled at an interval of one hour](../images/speed-settings.jpg)

---

[Investigate incidents on the event timeline](events.md)
