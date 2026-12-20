# Preserve Docker data and prepare for upgrades

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-Hant/installation/storage.md)

Use `docker compose stop` and `docker compose start` to pause and resume services. When recreating containers, keep the same Compose project name, configuration, and volumes.

| Named volumes | Contents |
| --- | --- |
| `sql-data` | Platform accounts, settings, monitoring data, and schedules |
| `postgres-data`, `rabbitmq-data` | Temporal workflow data and RabbitMQ state, respectively |
| `keys`, `packages` | Shared keys, Gateway certificates, and downloaded Agent packages |

Before moving the deployment directory, note the project name in `docker compose ls`. A different project name can cause Compose to create empty volumes, making existing data appear to be missing.

**Do not run `docker compose down -v` if you need to keep your data.** A regular `docker compose down` preserves these named volumes. Back up the databases, keys, and deployment configuration separately before upgrading.

On Docker Desktop for Windows, keep the named volumes. Mounting a Windows folder directly as the SQL Server data directory can prevent SQL Server from starting.

## What should I check before upgrading an older preview?

- **Data location.** Stop the deployment and make a backup. If the old version used `data` or `VIGILOOM_DATA_PATH`, migrate the contents of `sqlserver`, `postgres`, `keys`, and `packages` to `sql-data`, `postgres-data`, `keys`, and `packages`, respectively. Preserve file permissions. You can reuse existing named volumes. The upgrade does not move these files automatically.
- **Database version.** After upgrading SQL Server to 2025, you cannot switch the upgraded databases directly back to 2022. Verify that you can restore the earlier backup before upgrading.
- **Credentials.** Keep the original `VIGILOOM_SQL_PASSWORD`, `VIGILOOM_TEMPORAL_PASSWORD`, `VIGILOOM_RABBITMQ_USER`, and `VIGILOOM_RABBITMQ_PASSWORD`. To rotate credentials, change them in the corresponding database or RabbitMQ first, then update the deployment configuration.
- **Multiple Observability instances.** When upgrading to a release with compressed metric aggregates for the first time, stop all instances, migrate the database, then start all instances on the new version. Before downgrading, stop all instances and run the corresponding downgrade migration to restore the compressed aggregates before starting the older version.

---

[Start containers and check service health](start.md)
