# Vigiloom on Docker

Use Linux x64 containers. Run the commands from this directory. The Linux
images handle Self replica identification internally. Keep the images and
Compose files on the same Server release.

[English deployment guide](../docs/en/installation/docker.md) · [繁體中文部署手冊](../docs/zh-tw/installation/docker.md)

## Select infrastructure

Extract the complete `docker/` directory. Copy [.env.example](.env.example)
to `.env` and set distinct SQL and RabbitMQ passwords and a random setup
token of at least 32 characters. Keep the file private. Release archives
pin the Vigiloom image tag. The source template uses `latest`.

```dotenv
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/sqlserver.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml
```

Keep [compose.yaml](compose.yaml) first. Remove each externally managed
module from `COMPOSE_FILE` and set its connection in the same `.env`.
Keep the list on one line, with no spaces. Use addresses reachable from
the containers. With all three dependencies external, use `COMPOSE_FILE=compose.yaml`.

| Remove when external | Set in `.env` |
| --- | --- |
| [infrastructure/sqlserver.yaml](infrastructure/sqlserver.yaml) | `VIGILOOM_SQL_SERVER`, `VIGILOOM_SQL_USER`, `VIGILOOM_SQL_PASSWORD`. Prepare the databases below. |
| [infrastructure/rabbitmq.yaml](infrastructure/rabbitmq.yaml) | `VIGILOOM_RABBITMQ_HOST`, `VIGILOOM_RABBITMQ_USER`, `VIGILOOM_RABBITMQ_PASSWORD`, `VIGILOOM_RABBITMQ_PORT` (5672), `VIGILOOM_RABBITMQ_VHOST` (`/`). The client uses plain AMQP. |
| [infrastructure/garnet.yaml](infrastructure/garnet.yaml) | `VIGILOOM_GARNET_CONNECTION` with the full connection string. |

With no `COMPOSE_FILE` or `-f`, Compose loads [compose.override.yaml](compose.override.yaml)
alongside the base to run all three dependencies. Use an explicit `.env`
for deployments. For a source build, append `,compose.dev.yaml` to the
full selection in a checkout and use `docker compose up -d --build`.
The deployment archive contains only the files for prebuilt images.

```sh
docker compose config --services
docker compose up -d
docker compose ps -a
```

Only Gateway publishes ports. Open `https://localhost:7043/account/setup`
on the deployment host. After creating the administrator, leave
`VIGILOOM_SETUP_TOKEN=''` in `.env` and recreate Web and Identity.
See [startup checks](../docs/en/installation/start.md),
[initial setup](../docs/en/installation/setup.md) and
[upgrades](../docs/en/installation/storage.md).

## Existing SQL Server

1. Run [initialize-databases.sql](scripts/initialize-databases.sql) in SSMS or sqlcmd
   against SQL Server 2019 or later. It skips existing databases by default.
   For pre-created databases, review the isolation settings and backup policy
   before opting into SIMPLE recovery and automatic shrinking.
2. Give the deployment login permission to create and update the schema in
   all eight databases. Set `VIGILOOM_SQL_SERVER` (for example
   `sql.example.com,1433`), `VIGILOOM_SQL_USER` and `VIGILOOM_SQL_PASSWORD`.
3. Start the external SQL stack. The Migrator runs `fresh-install` automatically
   before the application services start. Check that it exits with code 0.

For separate logins or custom database names, set full connection strings
in `.env`. Each migration connection defaults to its runtime connection.
For the platform database use `VIGILOOM_RUNTIME_SQL_CONNECTION` and
`VIGILOOM_MIGRATION_SQL_CONNECTION`. For the other seven databases use
`VIGILOOM_<SERVICE>_SQL_CONNECTION` and `VIGILOOM_<SERVICE>_MIGRATION_SQL_CONNECTION`.
Replace `<SERVICE>` with `IDENTITY`, `RESOURCES`, `NETWORK`, `HOST`,
`OBSERVABILITY`, `OPERATIONS` or `SECURITY`.

## Persistent data and upgrades

Keep the original `COMPOSE_PROJECT_NAME` (default `vigiloom`), passwords and
volumes. Check the name with `docker compose ls`. Back up the databases and
persistent data and stop writers before upgrading. Never use `down -v` to
upgrade. Local SQL and RabbitMQ use `sql-data` and `rabbitmq-data` respectively.
All configurations use `keys` and `packages` by default.

The bundled broker uses RabbitMQ 4.4.2. Before reusing a volume, check the
running version using the [version check](../docs/en/installation/storage.md).
For an existing 4.1.x broker, set `VIGILOOM_RABBITMQ_TAG` in `.env` to its
current tag (for example, `4.1.8-alpine`) before applying this Compose file.
Follow the [RabbitMQ upgrade guide](https://www.rabbitmq.com/docs/upgrade)
through 4.2.x and check stable feature flags before moving to 4.4.x.
Do not use an older broker with a volume upgraded by a newer one.

If the deployment stores keys and packages on the host, set
`VIGILOOM_DATA_PATH` to the original absolute path containing `keys/` and
`packages/`. For a non-root deployment, set `VIGILOOM_CONTAINER_USER` to
the UID and GID with write access to those directories. Keep the existing
Gateway port bindings and certificate password.
