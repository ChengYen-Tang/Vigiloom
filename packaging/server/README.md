# Vigiloom central platform package

Each service has its own Linux x64 TAR.GZ and Windows x64 ZIP, with a SHA-256
checksum for each archive. The downloadable
service packages use ReadyToRun (R2R). Docker images use a separate publish
output without R2R for the service assemblies. Blazor browser code remains
WebAssembly.

The separate `vigiloom-deployment-<version>.tar.gz`
contains `compose.microservices.yaml` and deployment configuration. Compose
starts the services, RabbitMQ, Temporal, PostgreSQL and Garnet. Garnet is an in-memory cache available
to services at `garnet:6379` through `ConnectionStrings:Garnet`.
SQL Server databases must be created separately with
compatibility level 150 or higher. The self-contained binaries include the .NET
runtime but still require operating-system dependencies such as ICU on Linux.

## Container deployment

The Server release publishes an image for each service, such as
`kenneth850511/vigiloom-gateway:<version>`. Every version tag includes images
for Linux x64 and Windows x64. Stable releases also update `latest`. The
Windows variant uses Nano Server LTSC 2025 and requires a compatible Windows
container host. Configure Windows service containers using
`C:/app/<service>/Vigiloom.<Service>.exe` and the matching working directory.
For example, Gateway runs `C:/app/gateway/Vigiloom.Gateway.exe` from
`C:/app/gateway`. Provide the platform dependencies and service configuration
when deploying on Windows.

The supplied Compose file runs on a Linux Docker engine and pulls the service
images using `VIGILOOM_IMAGE_TAG`. The release's `container.env.example`
includes the corresponding version tag.

Copy `container.env.example` to `.env` and configure the platform and service
SQL connections, Gateway options, setup token, Temporal database password, and
`VIGILOOM_RABBITMQ_PASSWORD`. Preserve the RabbitMQ volume during updates.
After initialization, change RabbitMQ credentials in the broker before updating `.env`.
RabbitMQ delivers events. Temporal runs tracked jobs.
Protect `.env`, certificates and the persistent data folder.
Web and Resources share the Agent package directory. Services using Data
Protection share the key ring and application name.

Set `VIGILOOM_GATEWAY_AUTO_CERTIFICATE=true` to enable HTTPS with a certificate
that Gateway creates when missing and renews when expired. Set it to `false`
for HTTP. To supply your own certificate, place its PFX at
`data/keys/gateway.pfx` and retain its `VIGILOOM_TLS_CERT_PASSWORD`.

Create the eight databases named in `container.env.example` and grant the
migration account permission to create and update the schema. Enable snapshot
isolation on the host database and read-committed snapshot isolation on both
the host and network databases. With the example database names, run the
following before starting any services.

```sql
ALTER DATABASE [VigiloomHost] SET ALLOW_SNAPSHOT_ISOLATION ON;
ALTER DATABASE [VigiloomHost] SET READ_COMMITTED_SNAPSHOT ON;
ALTER DATABASE [VigiloomNetwork] SET READ_COMMITTED_SNAPSHOT ON;
```

From the extracted deployment directory, run the following commands.

```sh
docker compose -f compose.microservices.yaml --profile setup pull
mkdir -p data/keys data/packages
vigiloom_uid=$(docker compose -f compose.microservices.yaml run --rm --no-deps -T --entrypoint id vigiloom-web -u)
vigiloom_gid=$(docker compose -f compose.microservices.yaml run --rm --no-deps -T --entrypoint id vigiloom-web -g)
sudo chown -R "$vigiloom_uid:$vigiloom_gid" data/keys data/packages
docker compose -f compose.microservices.yaml --profile setup run --rm migrator fresh-install
docker compose -f compose.microservices.yaml up -d
```

If `VIGILOOM_DATA_PATH` is customized, use that path when preparing permissions.
Restrict access to the persistent directories and preserve them during updates.

Open Gateway's `/account/setup` and create the first administrator using
the setup token. Remove the token from `.env` and recreate both `vigiloom-web`
and `vigiloom-identity`. Gateway is the only service with a published port.

The Migrator's `fresh-install` command applies pending migrations to all
eight databases in order. For updates, back up persistent data and stop all
writers before running it. Restart the services only after it exits successfully.

The deployment includes `vigiloom-mcp`. Connect to `/mcp` on the Gateway with
a personal access token that allows MCP. The MCP service checks Identity
readiness and uses the platform APIs. It needs no additional database.

After setup, select **Self** in **Overview** and check each instance under
**Applications → Instances**. Expand **Dependencies** where available and
check the UTC observation time.

## Self monitoring on Windows and in clusters

Self uses `Vigiloom:SelfTelemetry:InstanceId` to keep a service replica's history
across replacements. The supplied Compose files use Docker's replica name.
Keep the Compose project name stable during updates. Use distinct project names
when multiple Docker hosts report identically named services to the same platform.

For an active-active IIS farm, set the following variable under the
application's `aspNetCore/environmentVariables` in `web.config` on every node:

```xml
<environmentVariable name="Vigiloom__SelfTelemetry__InstanceId"
                     value="orders-site/{MachineName}" />
```

Vigiloom expands `{MachineName}` at startup. Use a distinct site/application label
for each independently monitored installation of the same service on one node.
An app pool recycle retains the node's history. Adding another server with the
same site configuration creates another monitored replica. This monitors each
site on each node as a unit, including during overlapped recycling.

For a single active role that moves between primary and standby, configure the
same fixed ID on its eligible nodes when its history should follow that role.
Only the current role owner should run the reporting service with that ID.
If both nodes run the service and report readiness, use the node-specific pattern
even when the load balancer sends traffic to only one of them.
For Kubernetes StatefulSets, inject the pod name using the Downward API and
include a cluster/namespace prefix if deployments share one monitoring platform.
