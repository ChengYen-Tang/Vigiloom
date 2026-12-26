# Start containers and check service health

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/start.md)

After [selecting infrastructure and filling in `.env`](docker.md), run commands from `docker/`. Compose uses `COMPOSE_FILE` for every command. Explicit `-f` arguments replace this selection.

<a id="bundled"></a>
<a id="external-sql"></a>

## Check before starting

```sh
docker compose config --services
docker compose config --images
```

Expect ten application services plus `migrator`. Local SQL adds `sqlserver` and `sql-init`. Local RabbitMQ and Garnet add one container each. With one replica per service, expect 11 containers with all dependencies external or 15 with all bundled. If unexpected services appear, check `COMPOSE_FILE` in `.env` and your shell. For external SQL, [prepare eight databases](docker.md#external-sql) first.

## Docker Hub images

Check the tags of all 11 `kenneth850511/vigiloom-` images before proceeding.

```sh
docker compose pull
docker compose up -d --no-build
```

<a id="source"></a>

## Build from source

[Add the development override](docker.md#source) in a full checkout. Check for 11 images named `vigiloom-preview-*:local`. Run `docker compose up -d --build` and skip the Docker Hub commands above.

## Check the results

Use these commands for any combination. For bundled dependencies, use `docker compose logs --tail 80 SERVICE` with a name from `config --services`. Inspect external dependencies on their own hosts.

```sh
docker compose ps -a
docker compose logs --tail 80 migrator
docker compose logs --tail 80 gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

| Container | Expected result |
| --- | --- |
| `sql-init` | `Exited (0)` for bundled SQL. Absent for external SQL. |
| `migrator` | `Exited (0)` for every option. On failure, check the migration logs above and database permissions. |
| Bundled `rabbitmq`, `garnet` and `sqlserver` | Keep running. Services with health checks become `healthy`. |
| `gateway`, `vigiloom-web`, `vigiloom-mcp` and seven backend services | Keep running without repeated restarts. |

Open [initial setup](https://localhost:7043/account/setup) on the deployment host. Adjust the host name or port for remote access or a custom `VIGILOOM_HTTPS_PORT`. Your browser may not trust the generated certificate. Verify the host and certificate before entering credentials. Continue to [create the first administrator](setup.md).

If Docker reports a subnet conflict, update `VIGILOOM_NETWORK_SUBNET`, `VIGILOOM_DYNAMIC_IP_RANGE`, and `VIGILOOM_GATEWAY_IP` together in `.env`. Keep the dynamic range and the fixed Gateway IP inside the new subnet. Choose a fixed IP outside the dynamic range.

---

[Create the first administrator](setup.md) · [Preserve Docker data and prepare for upgrades](storage.md)
