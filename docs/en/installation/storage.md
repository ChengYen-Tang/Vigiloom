# Preserve Docker data and prepare for upgrades

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/storage.md)

Work in the original `docker/` directory with the same `.env`, project name and volumes. Use `stop` for temporary downtime and `start` to resume the same containers. Follow the update steps below to apply changed settings or images.

| Deployment | Stop | Resume |
| --- | --- | --- |
| Bundled SQL Server | `docker compose stop` | `docker compose start` |
| External SQL Server | `docker compose -f compose.external-sql.yaml stop` | `docker compose -f compose.external-sql.yaml start` |
| Build from source | `docker compose -f compose.yaml -f compose.dev.yaml stop` | `docker compose -f compose.yaml -f compose.dev.yaml start` |

The external SQL stack omits `sql-data`. If keys and packages are stored on the host, set `VIGILOOM_DATA_PATH` to the original absolute path containing `keys/` and `packages/`. When moving directories, set `COMPOSE_PROJECT_NAME` to the original project name.

| Named volumes | Contents |
| --- | --- |
| `sql-data` | Platform accounts, settings, monitoring data, and schedules |
| `rabbitmq-data` | RabbitMQ state |
| `keys`, `packages` | Shared keys, Gateway certificates, and downloaded Agent packages |

Before moving the deployment directory, note the project name in `docker compose ls`. A different project name can cause Compose to create empty volumes, making existing data appear to be missing.

**Do not run `docker compose down -v` if you need to keep your data.** A regular `docker compose down` preserves these named volumes. Back up the databases, keys, and deployment configuration separately before upgrading.

On Docker Desktop for Windows, keep the named volumes. Mounting a Windows folder directly as the SQL Server data directory can prevent SQL Server from starting.

## Update the deployment

Back up the eight SQL databases, other persistent data, keys and configuration. Verify that you can restore them. Preserve credentials, project name, port bindings, subnet, certificate settings and `VIGILOOM_SETUP_TOKEN=''`.

Check RabbitMQ before replacing any files.

| Deployment | Check RabbitMQ version |
| --- | --- |
| Bundled SQL Server | `docker compose exec rabbitmq rabbitmq-diagnostics -q server_version` |
| External SQL Server | `docker compose -f compose.external-sql.yaml exec rabbitmq rabbitmq-diagnostics -q server_version` |
| Build from source | `docker compose -f compose.yaml -f compose.dev.yaml exec rabbitmq rabbitmq-diagnostics -q server_version` |

New installations default to 4.4.2. If the volume uses 4.1.x, set `VIGILOOM_RABBITMQ_TAG` in `.env` to the current image tag (for example, `4.1.8-alpine`). Follow the [RabbitMQ upgrade guide](https://www.rabbitmq.com/docs/upgrade) to upgrade through 4.2.x and verify stable feature flags before moving to 4.4.x. Do not downgrade a broker using its existing volume.

Use one update sequence below. For Docker Hub, obtain the Compose file for the target Server release, update `VIGILOOM_IMAGE_TAG` in the existing `.env` and check the images before pulling. For development, check out the target source revision first. Schedule downtime before `stop` and stop any other services and replicas writing to the same databases.

### Bundled SQL Server

```bash
docker compose config --images
docker compose pull
docker compose stop
docker compose up -d --no-build
docker compose ps -a
docker compose logs --tail 80 migrator
```

### External SQL Server

```bash
docker compose -f compose.external-sql.yaml config --images
docker compose -f compose.external-sql.yaml pull
docker compose -f compose.external-sql.yaml stop
docker compose -f compose.external-sql.yaml up -d --no-build
docker compose -f compose.external-sql.yaml ps -a
docker compose -f compose.external-sql.yaml logs --tail 80 migrator
```

### Build from source

```bash
docker compose -f compose.yaml -f compose.dev.yaml config --images
docker compose -f compose.yaml -f compose.dev.yaml stop
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
docker compose -f compose.yaml -f compose.dev.yaml ps -a
docker compose -f compose.yaml -f compose.dev.yaml logs --tail 80 migrator
```

### After the update

Verify the Migrator result in the [startup checks](start.md). Inspect instances, dependencies and timestamps in [Self](../administrator/self.md). Reconnect [MCP clients](../administrator/mcp.md) to refresh tools and guides.

For standalone packages, stop writers and run the matching [Migrator](databases.md) once with `fresh-install`. It applies pending migrations across the eight databases. [Start services](services.md) after it succeeds.
