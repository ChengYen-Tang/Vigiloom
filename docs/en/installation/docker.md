# Choose a Docker Compose deployment

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/docker.md)

All three options run Vigiloom, RabbitMQ and Garnet in Linux x64 containers. Only Gateway publishes ports. Choose based on where SQL Server runs and where the platform images come from.

| Goal | Files to use in `docker/` | Database setup |
| --- | --- | --- |
| [Evaluate on one host with Docker Hub images](start.md#bundled) | [compose.yaml](../../../docker/compose.yaml) alone | Bundled SQL Server 2025 Developer. `sql-init` creates missing databases. |
| [Run Docker Hub images against an existing SQL Server](start.md#external-sql) | [compose.external-sql.yaml](../../../docker/compose.external-sql.yaml) alone | Create eight databases first. This stack omits `sqlserver` and `sql-init`. |
| [Develop or test unreleased code](start.md#source) | Load `compose.yaml` followed by `compose.dev.yaml` | Uses the bundled SQL Server and `sql-init`. |

All three use `migrator` to apply schema changes. **Do not layer the external SQL file over the bundled stack.** That would retain the bundled SQL services. `compose.dev.yaml` overrides image and build settings only and cannot run the platform on its own.

<a id="source"></a>

## Choose files and image versions

- **Pinned release.** Download `vigiloom-deployment-<version>.tar.gz` from [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases), extract it and enter `docker/`. Keep the archive’s `VIGILOOM_IMAGE_TAG` in `.env.example` to use the matching version of all 11 Vigiloom images.
- **Track latest.** The repository template defaults to `latest`. This tag can move. Run `pull` followed by `up` to apply the downloaded images. For reproducible deployments, use the full release version without `server-v`.
- **Build from source.** Enter `docker/` in a full checkout. The deployment archive omits both `compose.dev.yaml` and the source. The development override builds `vigiloom-preview-*:local` from each service’s Dockerfile. `VIGILOOM_IMAGE_TAG` does not select these builds. SQL Server, RabbitMQ and Garnet still use prebuilt images.

## Create .env

For a new deployment, run `cp -n .env.example .env` in `docker/`. Set separate values for `VIGILOOM_SQL_PASSWORD`, `VIGILOOM_RABBITMQ_PASSWORD` and a random `VIGILOOM_SETUP_TOKEN` of at least 32 characters in your copy of the [template](../../../docker/.env.example). For bundled SQL, you can instead [generate the file](#credentials).

The default project name is `vigiloom`. When running development alongside another deployment, give it a separate `.env` with distinct `COMPOSE_PROJECT_NAME`, `VIGILOOM_HTTP_PORT`, `VIGILOOM_HTTPS_PORT` and a non-overlapping subnet. Set `VIGILOOM_NETWORK_SUBNET`, `VIGILOOM_DYNAMIC_IP_RANGE` and `VIGILOOM_GATEWAY_IP` together. This keeps volumes and ports separate. For an existing deployment, review [storage and upgrades](storage.md) first.

For external SQL, `VIGILOOM_HTTP_BIND` and `VIGILOOM_HTTPS_BIND` take precedence over the corresponding port settings when set.

For bundled SQL or development, once `.env` is ready, [start and check the stack](start.md).

<a id="external-sql"></a>

## Use an existing SQL Server

1. Run [initialize-databases.sql](../../../docker/initialize-databases.sql) in SSMS or sqlcmd against SQL Server 2019 or later. It skips existing databases by default. For pre-created databases, check [isolation settings](databases.md). Review your backup policy before setting `@ConfigureExisting = 1`, which also applies SIMPLE recovery and automatic shrinking.
2. In `.env`, set `VIGILOOM_SQL_SERVER` to an address reachable from containers (such as `sql.example.com,1433`), then set `VIGILOOM_SQL_USER` and `VIGILOOM_SQL_PASSWORD`. The login needs schema migration permissions on all eight databases. To use separate migration and runtime accounts, set the per-database connections in the [Docker guide](../../../docker/README.md).

3. [Start the external SQL stack](start.md#external-sql) and verify that `migrator` exits successfully.

<a id="credentials"></a>

## Generate credentials for bundled SQL Server

If `.env` does not exist yet, run the following in `docker/` with Bash and OpenSSL. First set `version=<version>` in the same shell, replacing `<version>` with the Server version without `server-v`. For development, set `version=local` and use the [source build commands](start.md#source).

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
