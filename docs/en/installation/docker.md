# Download the Compose files and create .env

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/docker.md)

## Choose a deployment

Download `vigiloom-deployment-<version>.tar.gz` for your Server version from [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases). Extract it and enter `docker/`. Both stacks include RabbitMQ, Garnet and the platform services. The Linux images include the Self replica script.

| Deployment | File |
| --- | --- |
| Evaluate with SQL Server 2025 Developer | [compose.yaml](../../../docker/compose.yaml) |
| Connect to an existing SQL Server | [compose.external-sql.yaml](../../../docker/compose.external-sql.yaml) |

For a first installation, run `cp -n .env.example .env` to copy the [template](../../../docker/.env.example). Supply separate SQL and RabbitMQ passwords and a random setup token of at least 32 characters. Keep the image version pinned by the release. For an existing installation, see [storage and upgrades](storage.md).

<a id="external-sql"></a>

## Use an existing SQL Server

1. Run [initialize-databases.sql](../../../docker/initialize-databases.sql) in SSMS or sqlcmd against SQL Server 2019 or later. It skips existing databases by default. For pre-created databases, check [isolation settings](databases.md). Review your backup policy before setting `@ConfigureExisting = 1`, which also applies SIMPLE recovery and automatic shrinking.
2. In `.env`, set `VIGILOOM_SQL_SERVER` to an address reachable from containers (such as `sql.example.com,1433`), then set `VIGILOOM_SQL_USER` and `VIGILOOM_SQL_PASSWORD`. The login needs schema migration permissions on all eight databases. To use separate migration and runtime accounts, set the per-database connections in the [Docker guide](../../../docker/README.md).
3. Run `docker compose -f compose.external-sql.yaml up -d`. The Migrator creates the tables automatically. [Check startup](start.md) and keep the same `-f` option for subsequent commands.

<a id="credentials"></a>

## Generate credentials for bundled SQL Server

To generate passwords automatically, run the following instead of copying the template. In the directory containing `compose.yaml`, first set `version` to the exact Server version without the `server-v` prefix. For a source checkout, set `version=local` in `docker/` and use the [source build command](../../../README.en.md#build-from-source).

```bash
(
  umask 077
  set -eC
  : "${version:?Set the Server version in this shell first}"
  test -f compose.yaml || exit 1
  sql=$(openssl rand -hex 20)
  rabbit=$(openssl rand -hex 24)
  setup=$(openssl rand -hex 32)
  tls=$(openssl rand -hex 24)
  cat > .env <<EOF
VIGILOOM_IMAGE_TAG=$version
VIGILOOM_SQL_PASSWORD=Aa1!$sql
VIGILOOM_RABBITMQ_PASSWORD=$rabbit
VIGILOOM_SETUP_TOKEN=$setup
VIGILOOM_HTTP_PORT=127.0.0.1:5044
VIGILOOM_GATEWAY_AUTO_CERTIFICATE=true
VIGILOOM_TLS_CERT_PASSWORD=$tls
EOF
)
```

Keep `.env` private and out of Git. If the command reports that the file already exists, check whether it belongs to an existing deployment before proceeding. Generating new passwords in `.env` does not change the credentials stored by initialized databases or RabbitMQ.

---

[Start containers and check service health](start.md)
