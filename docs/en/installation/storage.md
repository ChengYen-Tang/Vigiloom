# Preserve Docker data and prepare for upgrades

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/storage.md)

Use `docker compose stop` and `docker compose start` to pause and resume services. When recreating containers, keep the same Compose project name, configuration, and volumes.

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

Check the current RabbitMQ version with `docker compose exec rabbitmq rabbitmq-diagnostics -q server_version` before replacing the Compose file. New installations default to 4.4.2. If the volume uses 4.1.x, set `VIGILOOM_RABBITMQ_TAG` in `.env` to the current image tag (for example, `4.1.8-alpine`). Follow the [RabbitMQ upgrade guide](https://www.rabbitmq.com/docs/upgrade) to upgrade through 4.2.x and verify stable feature flags before moving to 4.4.x. Do not downgrade a broker using its existing volume.

1. Back up the eight SQL databases, other persistent data, keys and configuration. Check that you can restore them. Preserve the Compose project name, volumes, database passwords and RabbitMQ credentials.
2. Get the [Compose file](docker.md) for the same Server tag. Reapply your port, network and certificate settings. Keep `VIGILOOM_SETUP_TOKEN=''`. Update `VIGILOOM_IMAGE_TAG` in the existing `.env` without regenerating passwords.
3. Check `docker compose config --images`, then run `docker compose pull`. Schedule downtime, stop all writers and replicas, then run `docker compose up -d --no-build` with the same project name.
4. Verify the Migrator result in the [startup checks](start.md). Inspect instances, dependencies and timestamps in [Self](../administrator/self.md). Reconnect [MCP clients](../administrator/mcp.md) to refresh tools and guides.

For standalone packages, stop writers and run the matching [Migrator](databases.md) once with `fresh-install`. It applies pending migrations across the eight databases. [Start services](services.md) after it succeeds.
