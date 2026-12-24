# Vigiloom central platform package

Each service has its own Linux x64 TAR.GZ and Windows x64 ZIP, with a SHA-256
checksum for each archive. The downloadable
service packages use ReadyToRun (R2R). Docker images use a separate publish
output without R2R for the service assemblies. Blazor browser code remains
WebAssembly.

The separate `vigiloom-deployment-<version>.tar.gz` contains the Docker
deployment files, systemd units and documentation. The self-contained
binaries include the .NET runtime but still require operating-system
dependencies such as ICU on Linux.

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

In the extracted deployment archive, open `docker/README.md`.
Choose either bundled SQL Server or an existing SQL Server. Use the matching
`.env.example`, which pins all eleven images to this release. Back up persistent
data and stop all writers before an upgrade.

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
