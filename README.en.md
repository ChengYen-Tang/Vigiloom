# Vigiloom

[繁體中文](README.md) · English

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

Vigiloom is an open-source, self-hosted platform for **network monitoring, host performance, application health, and vulnerability tracking**. Group resources by site or system, spot issues in the overview, and inspect logs, software versions, and patch status on individual hosts.

**[Installation and deployment](docs/en/installation/README.md)** · **[Administrator guide](docs/en/administrator/README.md)** · [Download Server and Agent releases](https://github.com/ChengYen-Tang/Vigiloom/releases)

![Overview showing device reachability, service health, Agent heartbeats, and security events for the selected group](docs/en/images/monitoring-overview.jpg)

## Choose what to monitor

| Resource | How to connect it | What you can see |
| --- | --- | --- |
| Switches, routers, printers, and other network devices | [Add a Ping target](docs/en/administrator/ping.md). No Agent required. | Reachability, round-trip latency, and offline periods |
| Windows and Linux hosts | [Install an Agent](docs/en/administrator/agent.md) | CPU, memory, disks, processes, system services, logs, software inventory, and [vulnerability assessments](docs/en/administrator/security.md) |
| Websites, APIs, and background services | [Configure health checks and OpenTelemetry](docs/en/administrator/application.md) | Availability, request volume, error rate, P95 latency, logs, and traces |

Devices and applications can belong to multiple groups. Each application has its own identity and can span multiple hosts. Select the **Self** group to [check Vigiloom instances and their dependencies](docs/en/administrator/self.md).

## Which hosts should you patch first?

When a security advisory arrives, open **Security** to review outstanding findings by host and severity. Open [Vulnerabilities and fixes](docs/en/administrator/security.md) on an affected host to compare the installed package version with the fixed version listed in the advisory. After patching the host, check the remediation status and history once the Agent completes its next inventory.

![Windows-VM findings list showing two Important vulnerabilities and one Critical vulnerability, all marked Fixed](docs/en/images/vulnerability-list.jpg)

All three findings shown for Windows-VM are marked **Fixed**. Select **Details** to review the remediation history for each finding. The warning above the table indicates that Microsoft product mappings and update catalog checks are incomplete, so other findings may still show **Unknown**.

Coverage depends on the operating system and advisory source. For example, Linux hosts using DNF list pending security updates from the local cache so you can check advisories against package versions.

## Where do you start when users report a slowdown?

Select the affected group and time range in **Overview**. Use the [event timeline](docs/en/administrator/events.md) to identify when the slowdown began, then compare application latency, host load, and network speed for that period.

| [Host performance](docs/en/administrator/hosts.md) | [Network speed](docs/en/administrator/speed.md) |
| --- | --- |
| ![Host CPU usage spikes shortly after 16:50 UTC](docs/en/images/host-performance.jpg) | ![Upload speed drops sharply twice while download speed stays relatively steady](docs/en/images/speed-trend.jpg) |
| Find a CPU spike and check the host logs a few minutes before and after it. | Compare upload and download speeds. The test measures the internet connection used by the platform's speed test worker. |

You can also use the console for routine operations.

- **Host maintenance.** [Update Agents in bulk](docs/en/administrator/agent-updates.md), review package compatibility for each host, and track results.
- **Application health.** Use [health history](docs/en/administrator/telemetry.md#health-history) to compare availability and data coverage, find incidents, and inspect individual checks.
- **File security.** Check file integrity or [scan selected files with YARA rules](docs/en/administrator/yara.md).
- **Notifications.** [Set up LINE notifications](docs/en/administrator/notifications.md) to group incidents that occur close together into a single message.
- **Access and sharing.** [Manage accounts and public visibility](docs/en/administrator/accounts.md). Visitors see only public resources and their statistics.
- **AI and automation.** Use a [personal access token](docs/en/administrator/credentials.md) for the API or an [MCP client](docs/en/administrator/mcp.md) to check health, investigate logs or export reports.

## Quick start

Use **Docker Compose** to try the full platform on one host. You'll need a host that can run Linux x64 containers, Bash, curl, and OpenSSL. No .NET SDK is required.

For an existing SQL Server or a local source build, [compare the three Compose options](docs/en/installation/docker.md). [External SQL Server](docs/en/installation/docker.md#external-sql) uses a standalone file.

1. Follow the [deployment guide](docs/en/installation/docker.md) to download `docker/compose.yaml` for your release. [Generate the initial `.env` file](docs/en/installation/docker.md#credentials).
2. Check that `VIGILOOM_IMAGE_TAG` matches your Server version. Run the following commands in the directory containing `compose.yaml`.

   ```bash
   docker compose pull
   docker compose up -d --no-build
   docker compose ps -a
   ```

3. Wait for both `sql-init` and `migrator` to show `Exited (0)`. Open [initial setup](https://localhost:7043/account/setup) on the deployment host, then [create the first administrator and remove the setup key](docs/en/installation/setup.md).
4. Sign in and select **Self** in **Overview**. Check that the platform services are reporting, then [add your first Ping device](docs/en/administrator/ping.md).

To manage services individually on Windows or Linux, [install the packages from GitHub Releases](docs/en/installation/packages.md). Each package includes the .NET runtime. Before upgrading an existing deployment, review [persistent storage and backups](docs/en/installation/storage.md).

## Build from source

Use the .NET 11 SDK to build the solution from the repository root.

```sh
dotnet build Vigiloom.slnx --configuration Release
```

To run local changes in Docker, keep your existing `.env` in `docker/` or [create one on first run](docs/en/installation/docker.md#credentials). Load both [compose.yaml](docker/compose.yaml) and [compose.dev.yaml](docker/compose.dev.yaml) to build each service from its Dockerfile. Keep both `-f` options in subsequent Compose commands for this development environment.

```sh
cd docker
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

## License

Vigiloom is licensed under the [Apache License 2.0](LICENSE).
