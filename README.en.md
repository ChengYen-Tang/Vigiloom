# Vigiloom

[繁體中文](README.md) · English

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

Vigiloom is an open-source, self-hosted platform for **network monitoring, host performance, application health, and vulnerability tracking**. Group resources by site or system, spot issues in the overview, and inspect logs, software versions, and patch status on individual hosts.

**[Installation and deployment](docs/installation.en.md)** · **[Administrator guide](docs/administrator.en.md)** · [Download Server and Agent releases](https://github.com/ChengYen-Tang/Vigiloom/releases)

![Overview showing device reachability, service health, Agent heartbeats, and security events for the selected group](docs/images/en/monitoring-overview.jpg)

## Choose what to monitor

| Resource | How to connect it | What you can see |
| --- | --- | --- |
| Switches, routers, printers, and other network devices | [Add a Ping target](docs/administrator.en.md#ping). No Agent required. | Reachability, round-trip latency, and offline periods |
| Windows and Linux hosts | [Install an Agent](docs/administrator.en.md#agent) | CPU, memory, disks, processes, system services, logs, software inventory, and [vulnerability assessments](docs/administrator.en.md#security) |
| Websites, APIs, and background services | [Configure health checks and OpenTelemetry](docs/administrator.en.md#application) | Availability, request volume, error rate, P95 latency, logs, and traces |

Devices and applications can belong to multiple groups. Each application has its own identity and can span multiple hosts. Select the **Self** group to check the health of Vigiloom's own services.

## Which hosts should you patch first?

When a security advisory arrives, open **Security** to review outstanding findings by host and severity. Open [Vulnerabilities and fixes](docs/administrator.en.md#security) on an affected host to compare the installed package version with the fixed version listed in the advisory. After patching the host, check the remediation status and history once the Agent completes its next inventory.

![Windows-VM findings list showing two Important vulnerabilities and one Critical vulnerability, all marked Fixed](docs/images/en/vulnerability-list.jpg)

All three findings shown for Windows-VM are marked **Fixed**. Select **Details** to review the remediation history for each finding. The warning above the table indicates that Microsoft product mappings and update catalog checks are incomplete, so other findings may still show **Unknown**.

Coverage depends on the operating system and advisory source. For example, Linux hosts using DNF list pending security updates from the local cache so you can check advisories against package versions.

## Where do you start when users report a slowdown?

Select the affected group and time range in **Overview**. Use the [event timeline](docs/administrator.en.md#events) to identify when the slowdown began, then compare application latency, host load, and network speed for that period.

| [Host performance](docs/administrator.en.md#hosts) | [Network speed](docs/administrator.en.md#speed) |
| --- | --- |
| ![Host CPU usage spikes shortly after 16:50 UTC](docs/images/en/host-performance.jpg) | ![Upload speed drops sharply twice while download speed stays relatively steady](docs/images/en/speed-trend.jpg) |
| Find a CPU spike and check the host logs a few minutes before and after it. | Compare upload and download speeds. The test measures the internet connection used by the platform's speed test worker. |

You can also use the console for routine operations.

- **File security.** Check file integrity or [scan selected files with YARA rules](docs/administrator.en.md#security).
- **Notifications.** [Set up LINE notifications](docs/administrator.en.md#events) to group incidents that occur close together into a single message.
- **Access and sharing.** [Manage accounts, API credentials, and public visibility](docs/administrator.en.md#accounts). Signed-out visitors use the same interface and see only public resources and their statistics.

## Quick start

Use **Docker Compose** to try the full platform on one host. You'll need a host that can run Linux x64 containers, Bash, curl, and OpenSSL. No .NET SDK is required.

1. Follow the [deployment guide](docs/installation.en.md#docker) to download `compose.yaml` and `packaging/server/compose-instance.sh` from the same release. [Generate the initial `.env` file](docs/installation.en.md#credentials).
2. For [Server 0.1.0-preview.3](https://github.com/ChengYen-Tang/Vigiloom/releases/tag/server-v0.1.0-preview.3), check that `VIGILOOM_IMAGE_TAG=0.1.0-preview.3`. The `latest` tag tracks stable releases only. Run these commands in the directory containing `compose.yaml`.

   ```bash
   docker compose pull
   docker compose up -d --no-build
   docker compose ps -a
   ```

3. Wait for both `sql-init` and `migrator` to show `Exited (0)`. Open [initial setup](https://localhost:7043/account/setup) on the deployment host, then [create the first administrator and remove the setup key](docs/installation.en.md#setup).
4. Sign in and select **Self** in **Overview**. Check that the platform services are reporting, then [add your first Ping device](docs/administrator.en.md#ping).

To manage services individually on Windows or Linux, [install the packages from GitHub Releases](docs/installation.en.md#native). Each package includes the .NET runtime. Before upgrading an existing deployment, review [persistent storage and backups](docs/installation.en.md#storage).

## Build from source

Use the .NET 11 SDK to build the solution from the repository root.

```sh
dotnet build Vigiloom.slnx --configuration Release
```

To run local changes in Docker, keep your existing `.env` or [create one on first run](docs/installation.en.md#credentials). Load both [compose.yaml](compose.yaml) and [compose.dev.yaml](compose.dev.yaml) to build each service from its Dockerfile. Keep both `-f` options in subsequent Compose commands for this development environment.

```sh
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

## License

Vigiloom is licensed under the [Apache License 2.0](LICENSE).
