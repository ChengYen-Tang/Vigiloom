# Installation and deployment

[Documentation](../README.md) · [繁體中文](../../zh-tw/installation/README.md)

This guide walks you through a fresh installation of Server `0.1.0-preview.3`. For another release, change the Git tag, image tags, and file names together. Both methods use prebuilt services and require no .NET SDK. If you already have an account, see the [administrator guide](../administrator/README.md).

[Deploy the MCP service](mcp.md)

| Deployment | Method | Prerequisites |
| --- | --- | --- |
| Evaluate the full platform on one host | [Docker Hub](docker.md) | Linux x64 containers, Docker Compose, Bash, curl, and OpenSSL |
| Manage service processes and databases individually | [GitHub Releases](packages.md) | A Windows or Linux x64 host, SQL Server, Temporal with PostgreSQL, RabbitMQ, and Garnet |

## Docker Compose

1. [Download the Compose files and create .env](docker.md)
2. [Start containers and check service health](start.md)
3. [Create the first administrator](setup.md)

## GitHub Releases

1. [Download and verify Windows or Linux service packages](packages.md)
2. [Prepare infrastructure and initialize the databases](databases.md)
3. [Configure and start the services](services.md)
4. [Create the first administrator](setup.md)

## Existing deployments

[Preserve Docker data and prepare for upgrades](storage.md)
