# Create a group and manage members

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/groups.md)

To monitor a switch, file server, and Orders API at the same site, start by creating a group called **Taipei office**.

Open **Platform settings**. Under **Resources and publication**, select **Groups and members**. You can also search for `group` at the top of the settings page.

![Platform settings with Groups and members at the lower left, and notifications and user management on the right](../images/platform-settings.jpg)

Select **Add group**, enter the group name and an optional description, then select **Save**.

![Add group form with Taipei office entered as the group name](../images/create-group.jpg)

## Add members and choose who can see the group

Select **Edit** in the group list. Save changes on each tab before switching tabs.

- **Group settings** lets you change the name, description, and visibility. The example shows a public group. Leave **Public group** unchecked to limit access to signed-in users. Select **Save**.
- **Devices** lists Ping devices, ESXi hosts and Agent hosts. Select the members and choose **Save members**.
- **Applications** lets you filter by **Non-members**. Select the applications to add and choose **Save members**.

![Group settings with the Public group checkbox selected and tabs showing two devices and no applications](../images/group-settings.jpg)

Return to **Overview**, choose **Taipei office**, and check the device and application counts. Before sharing the group, also check [device visibility](accounts.md#public-access).

---

[Add a Ping device](ping.md) · [Install an Agent on a host](agent.md) · [Add an application](application.md)
