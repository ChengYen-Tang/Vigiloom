# Deploy Vigiloom.Mcp

[Installation](README.md) · [繁體中文](../../zh-tw/installation/mcp.md)

MCP and Web share the Gateway. Use the Gateway for `/mcp` and file transfers under `/mcp/files/…`. Preserve the `Authorization` header through any reverse proxy. Every MCP request requires a valid personal access token (PAT), including queries for public data.

For exports, also forward POST requests to `/api/v1/exports/download` on the same Gateway. This step uses the short-lived ticket body returned by the tool. Omit the PAT.

## Docker Compose

The default Compose file starts `vigiloom-mcp` from `kenneth850511/vigiloom-mcp` with the same image tag as the rest of the platform. Only Gateway needs an external port. For a source build, [create the local configuration](docker.md#credentials) in the checkout’s `docker/` directory and start the development stack.

```sh
cd docker
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

## Windows or Linux packages

Extract the [mcp service package](packages.md). Once Identity is ready, start `Vigiloom.Mcp` from its directory. It needs no database of its own. Use these settings for a [single host](services.md).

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
4. List resources and read `vigiloom://guides/monitoring`. If tools work but the guides are missing, verify client support for MCP Resources and reconnect.
