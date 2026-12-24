# Start containers and check service health

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/start.md)

After [creating the .env file](docker.md#credentials), stay in the directory containing `compose.yaml` and check the image tags.

For external SQL, add `-f compose.external-sql.yaml` after every `docker compose`. This stack starts the Migrator directly. Omit `sqlserver` and `sql-init` from log checks.

```bash
docker compose config --images
```

Check that all 11 `kenneth850511/vigiloom-` images use the selected version, including `vigiloom-mcp` and the one-time `vigiloom-migrator`. If any tag differs, check the working directory, `.env` and `VIGILOOM_IMAGE_TAG` in the shell.

```bash
docker compose pull
docker compose up -d --no-build
docker compose ps -a
```

On first startup, initialization waits for SQL Server to become ready. Check the output of `docker compose ps -a`.

| Containers | Expected result |
| --- | --- |
| `sql-init`, then `migrator` | The first creates the databases and the second applies the schema. Both show `Exited (0)` on success. |
| `rabbitmq` and other infrastructure services | They stay running. Containers with health checks become `healthy`. |
| `gateway`, `vigiloom-web`, `vigiloom-mcp`, and the seven backend services | They stay running without repeatedly restarting. |

Open [initial setup](https://localhost:7043/account/setup) on the deployment host. From another computer, replace `localhost` with the deployment host name. Your browser may not trust the generated certificate. Verify the host and certificate before entering credentials. Continue to [create the first administrator](setup.md).

If the page does not open, check which service failed to start.

```bash
docker compose logs --tail 80 sqlserver sql-init migrator
docker compose logs --tail 80 rabbitmq gateway vigiloom-web vigiloom-identity vigiloom-mcp
```

If Docker reports a subnet conflict, update `VIGILOOM_NETWORK_SUBNET`, `VIGILOOM_DYNAMIC_IP_RANGE`, and `VIGILOOM_GATEWAY_IP` together in `.env`. Keep the dynamic range and the fixed Gateway IP inside the new subnet. Choose a fixed IP outside the dynamic range.

---

[Create the first administrator](setup.md) · [Preserve Docker data and prepare for upgrades](storage.md)
