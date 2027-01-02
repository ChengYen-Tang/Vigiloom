# Manage accounts and public access

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh/administrator/accounts.md)

## Give a colleague access

1. Open **Platform settings → Users and roles → Add account**. Choose **Read only** for monitoring access or **Administrator** for platform management, then save.
2. Under **One-time password setup code**, select **Copy code** and check for **Copied**. If the browser blocks clipboard access, click inside the code field and press <kbd>Ctrl</kbd>+<kbd>A</kbd>, then <kbd>Ctrl</kbd>+<kbd>C</kbd>.
3. Send the code privately to the account owner. Ask them to select **Activate account or reset password with a code** on the sign-in page and set their password.

Users can change their own passwords or [create personal access tokens](credentials.md) from the username menu in the upper right. Administrators manage other accounts under **Users and roles**.

![Add account form with the example username monitor-reader and the Read only role](../images/create-account.jpg)

<a id="public-access"></a>

## Share a device with visitors

In **Groups and members**, edit the group, check **Public group**, and save. Open **Devices & hosts → Edit**, verify group membership, and set **Visibility** to **Public**. Review the preview and save.

Open the same platform URL in a signed-out browser window. Check the visible groups, devices, and totals. When withdrawing public access, check any other public groups the device belongs to.

## Review administrative changes

Open **Platform settings → Audit log** and select a date range. Use the operator and timestamp to identify the changes recorded by the platform.

---

[Create a group and manage members](groups.md) · [Manage personal access tokens](credentials.md)
