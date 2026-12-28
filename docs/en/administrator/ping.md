# Add a Ping device

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/ping.md)

1. Open **Devices & hosts → Add device** and select **Ping**.
2. Enter a **Device name** and **Primary target**. Use an IP address or domain name reachable from the Network service. Replace the example address `192.0.2.10` with the real target.
3. Keep **Enable monitoring** checked. For a device with multiple addresses, enter one address per line under **Other targets**.
4. Scroll to **Groups**, select the [group](groups.md) you want to join, such as **Taipei office**, then select **Save**. If the target is already in use, check the address before confirming.
5. In the device list, check **Last measured (UTC)**. Select **View** to inspect Ping history and latency.

![Add Ping device form with Office switch, the example target 192.0.2.10, and monitoring enabled](../images/ping-device.jpg)

**Need to change an existing device's group?** Select **Edit** in the device list, update **Groups**, and save.

**Still no data?** Check that Ping is enabled and review the interval under **Platform settings → Ping scheduling and retention**. If the device has a measurement time but appears offline, verify the address, route, and ICMP rules from the network where the Network service runs.

<a id="adapters"></a>

## Track a host with changing IP addresses

Once the Agent reports its adapters, open **Edit device → Ping targets → Follow network adapters**. Select the adapters to track for IPv4. Choose **Also monitor IPv6** if needed. Save and verify the Ping targets after the next report. To inspect traffic without changing monitoring settings, use [Network traffic](hosts.md#traffic).

---

[Create a group and manage members](groups.md) · [Investigate incidents on the event timeline](events.md)
