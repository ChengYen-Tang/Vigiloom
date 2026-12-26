# Start containers and check service health

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/start.md)

After [choosing a deployment and creating `.env`](docker.md), enter its `docker/` directory. Use just one section below. Check `config --images` before continuing. If tags differ from what you expect, check the directory, `.env` and any `VIGILOOM_IMAGE_TAG` set in your shell.

<a id="bundled"></a>

## Bundled SQL Server

Check that all 11 `kenneth850511/vigiloom-` images have the intended tag. `sql-init` waits for the bundled SQL Server.

```bash
docker compose config --images
docker compose pull
docker compose up -d --no-build
docker compose ps -a
docker compose logs --tail 80 sqlserver sql-init migrator
docker compose logs --tail 80 rabbitmq garnet gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

<a id="external-sql"></a>

## External SQL Server

[Prepare the eight databases and connection settings](docker.md#external-sql) first. Check the tag on all 11 Vigiloom images. Keep `-f compose.external-sql.yaml` on every command.

```bash
docker compose -f compose.external-sql.yaml config --images
docker compose -f compose.external-sql.yaml pull
docker compose -f compose.external-sql.yaml up -d --no-build
docker compose -f compose.external-sql.yaml ps -a
docker compose -f compose.external-sql.yaml logs --tail 80 migrator
docker compose -f compose.external-sql.yaml logs --tail 80 rabbitmq garnet gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

<a id="source"></a>

## Build from source

Run from `docker/` in the checkout. Check for 11 Vigiloom images named `vigiloom-preview-*:local`. Keep both `-f` arguments in this order.

```bash
docker compose -f compose.yaml -f compose.dev.yaml config --images
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
docker compose -f compose.yaml -f compose.dev.yaml ps -a
docker compose -f compose.yaml -f compose.dev.yaml logs --tail 80 sqlserver sql-init migrator
docker compose -f compose.yaml -f compose.dev.yaml logs --tail 80 rabbitmq garnet gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

## Check the results

| Container | Expected result |
| --- | --- |
| `sql-init` | `Exited (0)` for bundled SQL and source builds. Absent for external SQL. |
| `migrator` | `Exited (0)` for every option. On failure, check the migration logs above and database permissions. |
| `rabbitmq`, `garnet` and the bundled `sqlserver` | Keep running. Services with health checks become `healthy`. |
| `gateway`, `vigiloom-web`, `vigiloom-mcp` and seven backend services | Keep running without repeated restarts. |

Open [initial setup](https://localhost:7043/account/setup) on the deployment host. Adjust the host name or port for remote access or a custom `VIGILOOM_HTTPS_PORT`. Your browser may not trust the generated certificate. Verify the host and certificate before entering credentials. Continue to [create the first administrator](setup.md).

If Docker reports a subnet conflict, update `VIGILOOM_NETWORK_SUBNET`, `VIGILOOM_DYNAMIC_IP_RANGE`, and `VIGILOOM_GATEWAY_IP` together in `.env`. Keep the dynamic range and the fixed Gateway IP inside the new subnet. Choose a fixed IP outside the dynamic range.

---

[Create the first administrator](setup.md) · [Preserve Docker data and prepare for upgrades](storage.md)
