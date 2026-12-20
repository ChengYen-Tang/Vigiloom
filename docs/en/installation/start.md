# Start containers and check service health

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-Hant/installation/start.md)

After [creating the .env file](docker.md#credentials), stay in the directory containing `compose.yaml` and check the image tags.

```bash
docker compose config --images
```

Check that all ten images whose names start with `kenneth850511/vigiloom-` use the tag `0.1.0-preview.3`. If you see `latest`, check your working directory, the `.env` file, and the value of `VIGILOOM_IMAGE_TAG` in your shell before starting the containers.

```bash
docker compose pull
docker compose up -d --no-build
docker compose ps -a
```

On first startup, initialization waits for SQL Server to become ready. Check the output of `docker compose ps -a`.

| Containers | Expected result |
| --- | --- |
| `sql-init`, then `migrator` | The first creates the databases and the second applies the schema. Both show `Exited (0)` on success. |
| `temporal`, `postgres`, and the other infrastructure services | They stay running. Containers with health checks become `healthy`. |
| `gateway`, `vigiloom-web`, and the seven backend services | They stay running without repeatedly restarting. |

Open [initial setup](https://localhost:7043/account/setup) on the deployment host. From another computer, replace `localhost` with the deployment host name. Your browser may not trust the generated certificate. Verify the host and certificate before entering credentials. Continue to [create the first administrator](setup.md).

If the page does not open, check which service failed to start.

```bash
docker compose logs --tail 80 sqlserver sql-init migrator
docker compose logs --tail 80 temporal gateway vigiloom-web vigiloom-identity
```

If Docker reports a subnet conflict, update `VIGILOOM_NETWORK_SUBNET`, `VIGILOOM_DYNAMIC_IP_RANGE`, and `VIGILOOM_GATEWAY_IP` together in `.env`. Keep the dynamic range and the fixed Gateway IP inside the new subnet. Choose a fixed IP outside the dynamic range.

---

[Create the first administrator](setup.md) · [Preserve Docker data and prepare for upgrades](storage.md)
