# Choose a Docker Compose deployment

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/docker.md)

Use Linux x64 containers. Only Gateway publishes ports. Keep the entire `docker/` directory with its subdirectories. For a single-host trial, [generate credentials](#credentials) and [start the stack](start.md). For existing deployments, check [upgrade instructions](storage.md) first.

<a id="modules"></a>

## Choose which services run locally

In `docker/`, copy [.env.example](../../../docker/.env.example) to `.env`. Set distinct SQL and RabbitMQ passwords and a separate random `VIGILOOM_SETUP_TOKEN` of at least 32 characters. Keep the following two lines. **For each external dependency, remove its filename from the second line and set its connection.**

```dotenv
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/sqlserver.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml
```

Keep [compose.yaml](../../../docker/compose.yaml) first. Separate filenames with commas and no spaces. Without `COMPOSE_FILE` or `-f`, Compose also loads [compose.override.yaml](../../../docker/compose.override.yaml) and starts all three dependencies. Explicitly setting `COMPOSE_FILE=compose.yaml` places all three outside Compose. Use addresses reachable from the containers. Inside a container `localhost` refers to that container.

| Keep for local deployment | Configure when external |
| --- | --- |
| [infrastructure/sqlserver.yaml](../../../docker/infrastructure/sqlserver.yaml) | [Prepare eight databases](#external-sql) and configure the SQL endpoint and credentials. Every combination runs `migrator`. |
| [infrastructure/rabbitmq.yaml](../../../docker/infrastructure/rabbitmq.yaml) | Set `VIGILOOM_RABBITMQ_HOST`, `VIGILOOM_RABBITMQ_USER` and `VIGILOOM_RABBITMQ_PASSWORD`. Adjust `VIGILOOM_RABBITMQ_PORT` (default 5672) and `VIGILOOM_RABBITMQ_VHOST` (default `/`). Create the virtual host and grant configure, read and write access. Use a trusted network for plain AMQP. Selecting port 5671 does not enable TLS. |
| [infrastructure/garnet.yaml](../../../docker/infrastructure/garnet.yaml) | Set `VIGILOOM_GARNET_CONNECTION` to the full connection string, for example `'cache.example.com:6379,password=replace-me'`. |

For example, to use external SQL Server and RabbitMQ with bundled Garnet, change the following entries in `.env` and keep the other settings.

```dotenv
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/garnet.yaml
VIGILOOM_SQL_SERVER='sql.example.com,1433'
VIGILOOM_SQL_USER=vigiloom
VIGILOOM_SQL_PASSWORD='replace-sql-password'
VIGILOOM_RABBITMQ_HOST=mq.example.com
VIGILOOM_RABBITMQ_USER=vigiloom
VIGILOOM_RABBITMQ_PASSWORD='replace-mq-password'
VIGILOOM_RABBITMQ_VHOST=/vigiloom
```

<a id="source"></a>

## Choose files and image versions

- **Pinned release.** Download `vigiloom-deployment-<version>.tar.gz` from [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases), extract it and enter `docker/`. Keep the archive’s `VIGILOOM_IMAGE_TAG` in `.env.example` to use the matching version of all 11 Vigiloom images.
- **Track latest.** The repository template defaults to `latest`. This tag can move. Run `pull` followed by `up` to apply the downloaded images. For reproducible deployments, use the full release version without `server-v`.
- **Build from source.** Enter `docker/` in a full checkout. The deployment archive omits both `compose.dev.yaml` and the source. The development override builds `vigiloom-preview-*:local` from each service’s Dockerfile. `VIGILOOM_IMAGE_TAG` does not select these builds. SQL Server, RabbitMQ and Garnet still use prebuilt images.

**For source builds only**, append `,compose.dev.yaml` to `COMPOSE_FILE` after the selected modules. For local development with all dependencies bundled, use these lines and follow the [source build steps](start.md#source).

```dotenv
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/sqlserver.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml,compose.dev.yaml
```

The default project name is `vigiloom`. When running development alongside another deployment, give it a separate `.env` with distinct `COMPOSE_PROJECT_NAME`, `VIGILOOM_HTTP_PORT`, `VIGILOOM_HTTPS_PORT` and a non-overlapping subnet. Set `VIGILOOM_NETWORK_SUBNET`, `VIGILOOM_DYNAMIC_IP_RANGE` and `VIGILOOM_GATEWAY_IP` together. This keeps volumes and ports separate. For an existing deployment, review [storage and upgrades](storage.md) first.

`VIGILOOM_HTTP_BIND` and `VIGILOOM_HTTPS_BIND` take precedence over the corresponding port settings when set.

<a id="external-sql"></a>

## Use an existing SQL Server

1. Run [initialize-databases.sql](../../../docker/scripts/initialize-databases.sql) in SSMS or sqlcmd against SQL Server 2019 or later. It skips existing databases by default. For pre-created databases, check [isolation settings](databases.md). Review your backup policy before setting `@ConfigureExisting = 1`, which also applies SIMPLE recovery and automatic shrinking.
2. In `.env`, set `VIGILOOM_SQL_SERVER` to an address reachable from containers (such as `sql.example.com,1433`), then set `VIGILOOM_SQL_USER` and `VIGILOOM_SQL_PASSWORD`. The login needs schema migration permissions on all eight databases. To use separate migration and runtime accounts, set the per-database connections in the [Docker guide](../../../docker/README.md).
3. [Start the external SQL stack](start.md#external-sql) and verify that `migrator` exits successfully.

<a id="credentials"></a>

## Generate credentials for bundled SQL Server

If `.env` does not exist yet, run the following in `docker/` with Bash and OpenSSL. First set `version=<version>` in the same shell, replacing `<version>` with the Server version without `server-v`. For development, set `version=local` and [append the development override](#source) after generation.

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
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/sqlserver.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml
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
