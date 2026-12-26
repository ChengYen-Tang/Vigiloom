# Installation and deployment

[Documentation](../README.md) · [繁體中文](../../zh-tw/installation/README.md)

For a published build, choose a **Server** release with a `vigiloom-mcp-` asset on [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases). Use the part of the tag after `server-v`, including any prerelease suffix, for all services, images and configuration files. The host Agent has its own releases. Prebuilt images and service packages require no .NET SDK on the host.

| Deployment | Method | Prerequisites |
| --- | --- | --- |
| Evaluate the full platform on one host | [Docker Hub](docker.md) | Linux x64 containers, Docker Compose, Bash, curl, and OpenSSL |
| Reuse existing infrastructure | [Mix local and external services](docker.md#modules) | Container access to any externally managed SQL Server 2019+, RabbitMQ or Garnet |
| Test local changes | [Build from source](docker.md#source) | Full checkout, Linux x64 containers and Docker Compose |
| Manage service processes and databases individually | [GitHub Releases](packages.md) | A Windows or Linux x64 host, SQL Server, RabbitMQ, and Garnet |

## Docker Compose

1. [Choose a Compose deployment and create .env](docker.md)
2. [Start containers and check service health](start.md)
3. [Create the first administrator](setup.md)
4. [Stop, resume and update containers](storage.md)

## GitHub Releases

1. [Download and verify Windows or Linux service packages](packages.md)
2. [Prepare infrastructure and initialize the databases](databases.md)
3. [Configure and start the services](services.md)
4. [Create the first administrator](setup.md)

## After setup

[Check MCP connectivity and access](mcp.md) · [Check Self and its dependencies](../administrator/self.md)

## Existing deployments

[Preserve Docker data and prepare for upgrades](storage.md)
