# Vigiloom

English · [繁體中文](README.zh.md)

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Ask DeepWiki](https://img.shields.io/badge/Ask-DeepWiki-2160CD)](https://deepwiki.com/ChengYen-Tang/Vigiloom)

Vigiloom is an open-source, self-hosted platform for **network monitoring, host performance, application health, and vulnerability tracking**. Group resources by site or system, [compare host load and service stability](docs/en/administrator/overview.md#triage), and inspect logs, software versions, and patch status on individual hosts.

**[Installation and deployment](docs/en/installation/README.md)** · **[Administrator guide](docs/en/administrator/README.md)** · [Download Server and Agent releases](https://github.com/ChengYen-Tang/Vigiloom/releases)

![Vigiloom overview with recent alerts, host CPU rankings, CPU and memory usage, and a 24-hour service stability timeline](docs/en/images/monitoring-overview.jpg)

## Choose what to monitor

| Resource | How to connect it | What you can see |
| --- | --- | --- |
| Switches, routers, printers, and other network devices | [Add a Ping target](docs/en/administrator/ping.md). No Agent required. | Reachability, round-trip latency, and offline periods |
| VMware ESXi hosts | [Connect directly to ESXi](docs/en/administrator/esxi.md) without an Agent | Host performance, adapters, datastores, diagnostic logs and the current VM list |
| Windows and Linux hosts | [Install an Agent](docs/en/administrator/agent.md) | CPU, memory, disks, [traffic by adapter](docs/en/administrator/hosts.md#traffic), [processes and listening ports](docs/en/administrator/hosts.md#runtime), system services, logs, software inventory, and [vulnerability assessments](docs/en/administrator/security.md) |
| Hyper-V and KVM hosts | [Install an Agent on the virtualization host](docs/en/administrator/hosts.md#vms) | Latest guest list, power states and available resource readings |
| Websites, APIs, and background services | [Configure health checks and OpenTelemetry](docs/en/administrator/application.md) | Availability, request volume, error rate, P95 latency, logs, and traces |

Devices and applications can belong to multiple groups. Each application has its own identity and can span multiple hosts. Select the **Self** group to [check Vigiloom instances and their dependencies](docs/en/administrator/self.md).

## Which hosts should you patch first?

Open **Security** to prioritize outstanding findings by host and severity. In [Vulnerabilities and fixes](docs/en/administrator/security.md), check which Windows updates supersede earlier KBs or compare Fedora RPM versions with security advisories. After patching, wait for the next Agent inventory and select **Details → Remediation history** to verify the outcome.

![Windows-VM findings list showing two Important vulnerabilities and one Critical vulnerability, all marked Fixed](docs/en/images/vulnerability-list.jpg)

All three findings shown for Windows-VM are marked **Fixed**. The warning indicates incomplete Microsoft product mappings and update catalog checks. Other findings may be **Inconclusive** if evidence is missing.

Coverage depends on the operating system and advisory source. For example, Linux hosts using DNF list pending security updates from the local cache so you can check advisories against package versions.

## Where do you start when users report a slowdown?

Select the affected group and time range in **Overview**. Use the [event timeline](docs/en/administrator/events.md) to identify when the slowdown began, then compare application latency, host load, and network speed for that period.

| [Host performance](docs/en/administrator/hosts.md) | [Network speed](docs/en/administrator/speed.md) |
| --- | --- |
| ![Host CPU and memory usage and available space by volume](docs/en/images/host-performance.jpg) | ![Download and upload rates on a shared time axis](docs/en/images/speed-trend.jpg) |
| Find a CPU spike and check the host logs a few minutes before and after it. | Compare upload and download speeds. The test measures the internet connection used by the platform's speed test worker. |

You can also use the console for routine operations.

- **Host maintenance.** [Update Agents in bulk](docs/en/administrator/agent-updates.md), review package compatibility for each host, and track results.
- **Application health.** Use [health history](docs/en/administrator/telemetry.md#health-history) to compare availability and data coverage, find incidents, and inspect individual checks.
- **File security.** Check file integrity or [scan selected files with YARA rules](docs/en/administrator/yara.md).
- **Notifications.** [Set up LINE notifications](docs/en/administrator/notifications.md) to group incidents that occur close together into a single message.
- **Access and sharing.** [Manage accounts and public visibility](docs/en/administrator/accounts.md). Visitors see only public resources and their statistics.
- **AI and automation.** Use a [personal access token](docs/en/administrator/credentials.md) for the API or an [MCP client](docs/en/administrator/mcp.md) to compare group rankings, inspect VMs, investigate logs or export reports.

## Quick start

Use **Docker Compose** to try the full platform on one host. You'll need a host that can run Linux x64 containers, Bash, curl, and OpenSSL. No .NET SDK is required.

Already run SQL Server, RabbitMQ or Garnet? [Select each dependency independently](docs/en/installation/docker.md#modules).

1. Follow the [deployment guide](docs/en/installation/docker.md) to extract the entire `docker/` directory for your release. [Generate the initial `.env` file](docs/en/installation/docker.md#credentials).
2. Check that `VIGILOOM_IMAGE_TAG` matches your Server version. Run the following commands in the directory containing `compose.yaml`.

   ```bash
   docker compose pull
   docker compose up -d --no-build
   docker compose ps -a
   ```

3. Wait for `migrator` to show `Exited (0)`. If you use the bundled SQL Server, check that `sql-init` also shows `Exited (0)`. Open [initial setup](https://localhost:7043/account/setup) on the deployment host, then [create the first administrator and remove the setup key](docs/en/installation/setup.md).
4. Sign in and select **Self** in **Overview**. Check that the platform services are reporting, then [add your first Ping device](docs/en/administrator/ping.md).

To manage services individually on Windows or Linux, [install the packages from GitHub Releases](docs/en/installation/packages.md). Each package includes the .NET runtime. Before upgrading an existing deployment, review [persistent storage and backups](docs/en/installation/storage.md).

## Build from source

Use the .NET 11 SDK to build the solution from the repository root.

```sh
dotnet build Vigiloom.slnx --configuration Release
```

To run local changes in Docker, follow the [source build instructions](docs/en/installation/docker.md#source). Append `,compose.dev.yaml` to `COMPOSE_FILE` in `docker/.env` after the infrastructure you need.

```sh
cd docker
docker compose up -d --build
```

## License

Vigiloom is licensed under the [Apache License 2.0](LICENSE).
