# Manage personal access tokens

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/credentials.md)

## Create a personal access token (PAT)

1. Sign in and open the username menu in the upper right. Select **Personal access tokens → Create PAT**.
2. Enter a name and a lifetime of 1–365 days (default 30). Enter `0` for a token that never expires. Select **API**, [**MCP**](mcp.md) or both. Selecting both lets the two clients use the same token.
3. Access defaults to read only. Administrators can also grant administrator access. Enter your own current password, select **Create PAT** and save the token in the client's secret store. It appears only once.
4. Send `Authorization: Bearer <PAT>` over HTTPS. Choose **Revoke** in the token list to stop access.

Each request requires both the owner's current permissions and the grant on the PAT. A downgrade applies on the next request. Locked or deleted accounts cannot use their tokens. API endpoints retain their own authorization policies. Account, role, credential and token management require web sign-in.

Administrators can revoke another user's PAT from **All users** without seeing its secret. The audit log identifies the owner, token name and API or MCP source for audited operations.

![Creating a read-only, MCP-only PAT valid for 30 days](../images/create-pat.jpg)

## Choose the right access method

| Task | Configuration |
| --- | --- |
| Call a platform API from a script | Select **API** on the PAT and check the endpoint's required permissions. |
| Query monitoring data with an AI assistant | Select **MCP** and connect to [`/mcp` on the Gateway](mcp.md) with read-only access first. |
| Send application metrics, logs or traces | [Register the application](application.md) and [allow its network at the Gateway](telemetry.md). No PAT is needed. |
| Push application health reports | Have an administrator generate an [application reporting key](push-health.md). Store it separately from your PAT. |

When retiring a client, open **Personal access tokens → My tokens**, check the name and allowed uses and revoke the token. Revoking a PAT shared by API and MCP clients disconnects both.

---

[Manage accounts and public access](accounts.md) · [Send OTLP and verify telemetry](telemetry.md)
