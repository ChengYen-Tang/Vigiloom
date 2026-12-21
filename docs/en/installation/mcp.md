# Deploy Vigiloom.Mcp

[Installation](README.md) · [繁體中文](../../zh-tw/installation/mcp.md)

Use a Server build that includes **mcp** in its release assets. The older preview.3 example elsewhere in this guide predates MCP. Keep Gateway, Identity, Web, Resources, Operations and the remaining services on the same build. Run the matching Migrator before issuing credentials.

## Docker Compose

The default Compose file starts `vigiloom-mcp` from `kenneth850511/vigiloom-mcp` with the same image tag as the rest of the platform. Only Gateway needs an external port. From a source checkout, build the development stack with the following command.

```sh
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

## Windows or Linux packages

Add `mcp` to the [service download loop](packages.md) for a release that includes it. Start `Vigiloom.Mcp` from its extracted directory, after Identity is available. It needs no separate database. In the [single-host configuration](services.md) use these values.

| Component | Setting | Value |
| --- | --- | --- |
| MCP | `ASPNETCORE_URLS` | `http://127.0.0.1:5061` |
| MCP | `Services__Identity__Url` | `http://127.0.0.1:5054` |
| Gateway | `Services__vigiloom-mcp__http__0` | `localhost:5061` |

Configure the Resources, Network, Observability, Operations, HostMonitoring, Web and Security service URLs as in [the port table](databases.md). Use private addresses across machines. Keep internal service endpoints off the public network. Identity replicas must share their Data Protection key ring so any replica can validate a download ticket.

## Verify connectivity

1. Check `GET /health/ready` on the internal MCP address. This checks Identity readiness. Check the Self group for the MCP instance.
2. Send `POST /mcp` to the HTTPS Gateway without credentials. Expect HTTP 401.
3. [Create a read-only PAT with MCP access](../administrator/mcp.md), connect a Streamable HTTP client and list tools. Verify that `list_groups` is visible and `delete_group` is absent.
