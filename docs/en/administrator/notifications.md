# Set up LINE notifications

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-Hant/administrator/notifications.md)

1. Open **Platform settings → Alerts and LINE notifications**. Enter the **Channel access token** and **Channel secret**, set **Aggregation seconds**, check **Enable LINE notifications**, and save.
2. In your LINE channel settings, set the webhook URL to the externally reachable HTTPS Gateway URL followed by `/api/v1/line/webhook`. Make sure the bot has joined the intended LINE group.
3. Under **Recipient groups**, verify the group name, enable delivery, and save. Select **Send test** and check the LINE group for the message. A queued status confirms only that the platform scheduled delivery.

![LINE channel settings with a 10-second aggregation window, empty credential fields, and the Recipient groups panel](../images/line-settings.jpg)

---

[Investigate incidents on the event timeline](events.md)
