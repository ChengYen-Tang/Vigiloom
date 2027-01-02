# Preserve Docker data and prepare for upgrades

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/storage.md)

Work in the original `docker/` directory with the same `.env`, project name and volumes. Follow the update steps below to apply changed settings or images.

Use `docker compose stop` and `docker compose start` for every selection. Back up and maintain external services separately. Only local SQL and RabbitMQ create `sql-data` and `rabbitmq-data` respectively. If keys and packages are stored on the host, set `VIGILOOM_DATA_PATH` to the original absolute path containing `keys/` and `packages/`. When moving directories, set `COMPOSE_PROJECT_NAME` to the original project name.

| Named volumes | Contents |
| --- | --- |
| `sql-data` | Platform accounts, settings, monitoring data, and schedules |
| `rabbitmq-data` | RabbitMQ state |
| `keys`, `packages` | Shared keys, Gateway certificates, and downloaded Agent packages |
| `diagnostics` | Compressed Agent evidence maintained by Host Monitoring. Bind mounts use `diagnostics/` under `VIGILOOM_DATA_PATH`. |

### Agent diagnostic storage

Host Monitoring stores incident summaries in SQL and evidence in `/data/diagnostics` inside the container. Mount the same writable directory on all Host Monitoring replicas and configure the same capacity. Use shared storage across hosts. Restrict access and back up both files and summaries together.

Each device can contribute up to three automatic samples per UTC day. The platform keeps one automatic sample for a given fault fingerprint each day while retaining the other hosts' summaries. The 5 MB file limit and total capacity apply to manual collections too. Set `VIGILOOM_DIAGNOSTICS_BYTES` in `.env` to change the default 1 GiB capacity. When space runs out, the platform retains summaries only. Incidents expire after 14 days. Keep scheduling enabled so Host Monitoring can remove expired data and orphan files hourly.

For staged upgrades, migrate the database first, then update Operations, Host Monitoring, Gateway and Web before the Agent and Updater. Leave the new tables in place if you roll back application binaries. Schema rollback refuses to drop tables that still contain data.

Before moving the deployment directory, note the project name in `docker compose ls`. A different project name can cause Compose to create empty volumes, making existing data appear to be missing.

**Do not run `docker compose down -v` if you need to keep your data.** A regular `docker compose down` preserves these named volumes. Back up the databases, keys, and deployment configuration separately before upgrading.

On Docker Desktop for Windows, keep the named volumes. Mounting a Windows folder directly as the SQL Server data directory can prevent SQL Server from starting.

## Update the deployment

Back up the eight SQL databases, other persistent data, keys and configuration. Verify that you can restore them. Preserve credentials, project name, port bindings, subnet, certificate settings and `VIGILOOM_SETUP_TOKEN=''`.

Before replacing files, check a bundled broker with `docker compose exec rabbitmq rabbitmq-diagnostics -q server_version`. Skip the bundled broker upgrade below if RabbitMQ is external.

New installations default to 4.4.2. If the volume uses 4.1.x, set `VIGILOOM_RABBITMQ_TAG` in `.env` to the current image tag (for example, `4.1.8-alpine`). Follow the [RabbitMQ upgrade guide](https://www.rabbitmq.com/docs/upgrade) to upgrade through 4.2.x and verify stable feature flags before moving to 4.4.x. Do not downgrade a broker using its existing volume.

Keep the original `.env` and replace the complete `docker/` directory, including `infrastructure/`. When first adopting the modules, [set your selection](docker.md#modules) with `COMPOSE_PATH_SEPARATOR=,` and `COMPOSE_FILE` to match the existing deployment. For local SQL, remove any example external SQL host and username. For external SQL with bundled RabbitMQ and Garnet use `COMPOSE_FILE=compose.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml` and drop explicit `-f` arguments. Changing endpoints does not move data. Plan a separate migration before switching hosts.

Check `docker compose config --services` against the intended dependencies. Schedule downtime and stop any other writers to the same databases. For Docker Hub, update `VIGILOOM_IMAGE_TAG` in `.env`. For development, check out the target source revision first.

If you used `--scale`, check replica counts with `docker compose ps` before stopping the services. Keep the same `--scale` options on the `up` command below. For example, to keep two Network replicas with Docker Hub images, run `docker compose up -d --no-build --scale vigiloom-network=2`. For source builds, replace `--no-build` with `--build`.

### Docker Hub images

```bash
docker compose config --images
docker compose pull
docker compose stop
docker compose up -d --no-build
docker compose ps -a
docker compose logs --tail 80 migrator
```

### Build from source

```bash
docker compose config --images
docker compose stop
docker compose up -d --build
docker compose ps -a
docker compose logs --tail 80 migrator
```

### After the update

Verify the Migrator result in the [startup checks](start.md). Inspect instances, dependencies and timestamps in [Self](../administrator/self.md). Reconnect [MCP clients](../administrator/mcp.md) to refresh tools and guides.

For standalone packages, stop writers and run the matching [Migrator](databases.md) once with `fresh-install`. It applies pending migrations across the eight databases. [Start services](services.md) after it succeeds.
