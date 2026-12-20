# Vigiloom

[繁體中文](README.md) · English

**Monitor network devices, servers, and applications in one place.**

[![CI](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/ChengYen-Tang/Vigiloom/actions/workflows/ci.yml)

Vigiloom is an open-source monitoring platform. Use the web console to check the health of a site or service, investigate an incident, configure notifications, and share selected status information with users.

> To try [Server 0.1.0-preview.3](https://github.com/ChengYen-Tang/Vigiloom/releases/tag/server-v0.1.0-preview.3) from Docker Hub, specify the full version tag. The `latest` tag tracks stable releases only.

[Installation and deployment guide](docs/installation.en.md) · [Administrator guide](docs/administrator.en.md)

## What you can monitor

### Network devices and connectivity

Track reachability, Ping latency, and status changes for switches, routers, and servers. Ping monitoring works without an Agent. Use the network speed history to compare upload and download speeds over time.

### Servers and inventory

Install the Windows or Linux Agent to monitor CPU, memory, disks, processes, and operating system services. Review installed software, patches, host logs, and file integrity. Manage Agent settings, upgrades, and rollbacks from the console.

### Applications

Configure a telemetry source and a health check for each application. Use OpenTelemetry and a Collector to investigate changes in metrics, logs, and traces alongside health history. An application has its own identity and can run across hosts without being tied to any one of them.

### Security and vulnerabilities

Compare software and patch inventories with known vulnerabilities, review configuration drift, and investigate suspicious activity. Examine the events and evidence behind detections from Sigma rules, indicators of compromise (IOCs), and optional YARA scans.

### Events and notifications

Follow status changes on a shared timeline and inspect the evidence for each event. Administrators can configure notifications, including LINE, to reach the people responsible for responding.

### Public visibility

Choose which groups and devices to publish. Visitors who open the console without signing in see only public resources and statistics calculated from those resources.

### Groups, roles, and integrations

Organize resources by site, environment, or system. A device or application can belong to multiple groups. Assign the **Administrator** or **Read only** role to each user and use the Web API to integrate other tools.

## Get started

- **Try the platform on one host.** [Deploy with Docker Compose](docs/installation.en.md#docker) to generate credentials and start the full stack from Docker Hub.
- **Manage services individually.** [Install the Windows or Linux packages](docs/installation.en.md#native) from GitHub Releases.
- **Use an existing deployment.** Follow the [administrator guide](docs/administrator.en.md) to add a device, install an Agent, or receive application telemetry.

## Run a development environment from source

From the repository root, [create the initial `.env` file](docs/installation.en.md#credentials) or keep your existing one. With Docker Compose set to use Linux containers, build the services from their Dockerfiles.

```sh
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
```

Once `sql-init` and `migrator` both exit successfully, [create the first administrator](docs/installation.en.md#setup). Include both `-f compose.yaml -f compose.dev.yaml` options in subsequent Compose commands. Review [persistent storage](docs/installation.en.md#storage) before rebuilding or upgrading.

## Build the solution

Install the .NET 11 SDK or later and run this command from the repository root.

```sh
dotnet build Vigiloom.slnx --configuration Release
```
