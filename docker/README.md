# Vigiloom on Docker

Use Linux x64 containers. Run the commands from this directory. The Linux
images handle Self replica identification internally. Keep the images and
Compose files on the same Server release.

[English deployment guide](../docs/en/installation/docker.md) · [繁體中文部署手冊](../docs/zh-tw/installation/docker.md)

| Deployment | Files | Start |
| --- | --- | --- |
| Bundled SQL Server 2025 Developer for evaluation | [compose.yaml](compose.yaml) and `.env` | `docker compose up -d` |
| Existing SQL Server | [compose.external-sql.yaml](compose.external-sql.yaml) and `.env` | `docker compose -f compose.external-sql.yaml up -d` |
| Build from a source checkout | `compose.yaml`, `compose.dev.yaml` and `.env` | `docker compose -f compose.yaml -f compose.dev.yaml up -d --build` |

Choose one row. The external SQL file runs alone. The development file is
an override and requires a full checkout. The deployment archive includes
only the two standalone stacks. In the repository, `tests/compose.rabbitmq.yaml`
starts an isolated broker for integration tests and has no role in deployment.

See [startup and log checks](../docs/en/installation/start.md),
[removing the setup token](../docs/en/installation/setup.md) and
[stop, resume and upgrade commands](../docs/en/installation/storage.md)
for each option.

For a new installation, copy [.env.example](.env.example) to `.env` and
fill in the SQL password, RabbitMQ password and a random setup token of at
least 32 characters. Use separate values. Keep the file private. The release
archive pins the image version. The source template uses `latest`.

Only Gateway publishes ports. Open `https://localhost:7043/account/setup` on
the deployment host. After creating the administrator, leave
`VIGILOOM_SETUP_TOKEN=''` in `.env` and recreate Web and Identity.
Keep the same `-f` arguments for all commands, including `ps -a` and `logs`.

## Existing SQL Server

1. Run [initialize-databases.sql](initialize-databases.sql) in SSMS or sqlcmd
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
upgrade. The bundled stack stores SQL data in `sql-data`. Both stacks use
`rabbitmq-data`, `keys` and `packages` by default.

New installations use RabbitMQ 4.4.2. Before reusing a volume, check the
running version using the [command for your stack](../docs/en/installation/storage.md).
For an existing 4.1.x broker, set `VIGILOOM_RABBITMQ_TAG` in `.env` to its
current tag (for example, `4.1.8-alpine`) before applying this Compose file.
Follow the [RabbitMQ upgrade guide](https://www.rabbitmq.com/docs/upgrade)
through 4.2.x and check stable feature flags before moving to 4.4.x.
Do not use an older broker with a volume upgraded by a newer one.

If the external SQL deployment stores keys and packages on the host, set
`VIGILOOM_DATA_PATH` to the original absolute path containing `keys/` and
`packages/`. For a non-root deployment, set `VIGILOOM_CONTAINER_USER` to
the UID and GID with write access to those directories. Keep the existing
Gateway port bindings and certificate password.
