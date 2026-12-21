# Manage personal access tokens and OTLP credentials

[Documentation](../README.md) › [Administrator guide](README.md) · [繁體中文](../../zh-tw/administrator/credentials.md)

## Create a personal access token (PAT)

1. Sign in and open the username menu in the upper right. Select **Personal access tokens → Create PAT**.
2. Enter a name and a lifetime of 1–365 days. Select **API**, [**MCP**](mcp.md) or both. Selecting both lets the two clients use the same token.
3. Access defaults to read only. Administrators can also grant administrator access. Enter your own current password, select **Create PAT** and save the token in the client's secret store. It appears only once.
4. Send `Authorization: Bearer <PAT>` over HTTPS. Choose **Revoke** in the token list to stop access.

Each request requires both the owner's current permissions and the grant on the PAT. A downgrade applies on the next request. Locked or deleted accounts cannot use their tokens. API endpoints retain their own authorization policies. Account, role, credential and token management require web sign-in.

Administrators can revoke another user's PAT from **All users** without seeing its secret. The audit log identifies the owner, token name and API or MCP source for audited operations. Existing API credentials belong to their creators and retain API-only access.

## Rotate a Collector credential

Open **Platform settings → Collector and sources → Manage OTLP credentials**. Find the source and select **Rotate OTLP credential**. Update the corresponding Collector and any health reporters immediately. Confirm that **Latest telemetry** and health checks continue to update.

---

[Manage accounts and public access](accounts.md) · [Configure the Collector and verify telemetry](telemetry.md)
