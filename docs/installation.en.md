# Install and deploy Vigiloom

[繁體中文](installation.md) · English

This guide walks you through a fresh installation of Server `0.1.0-preview.3`. For another release, change the Git tag, image tags, and file names together. Both methods use prebuilt services and require no .NET SDK. If you already have an account, see the [administrator guide](administrator.en.md).

| Deployment | Method | Prerequisites |
| --- | --- | --- |
| Evaluate the full platform on one host | [Docker Hub](#docker) | Linux x64 containers, Docker Compose, Bash, curl, and OpenSSL |
| Manage service processes and databases individually | [GitHub Releases](#native) | A Windows or Linux x64 host, SQL Server, Temporal with PostgreSQL, RabbitMQ, and Garnet |

<a id="docker"></a>
## Deploy from Docker Hub

### 1. Download the configuration for your release

Open Bash on the deployment host. The commands below download just two files. This [Compose configuration](https://github.com/ChengYen-Tang/Vigiloom/blob/server-v0.1.0-preview.3/compose.yaml) starts SQL Server 2025 Developer, PostgreSQL, Temporal, RabbitMQ, Garnet, and Vigiloom for evaluation in an isolated environment.

```bash
mkdir vigiloom && cd vigiloom && (
  set -e
  mkdir -p packaging/server
  base=https://raw.githubusercontent.com/ChengYen-Tang/Vigiloom/server-v0.1.0-preview.3
  curl -fsSL "$base/compose.yaml" -o compose.yaml
  curl -fsSL "$base/packaging/server/compose-instance.sh" -o packaging/server/compose-instance.sh
)
```

If you already run SQL Server, you can use `vigiloom-deployment-0.1.0-preview.3.tar.gz` from the same release instead. Its `compose.microservices.yaml` expects you to create the external databases first. Follow the included `README.md` and `container.env.example` for that setup. The remaining Docker instructions use the `compose.yaml` downloaded above.

<a id="credentials"></a>
### 2. Create the initial configuration

After both downloads finish, run the following once in the directory containing `compose.yaml`. It pins the preview version, binds HTTP to the local host, and enables automatic HTTPS certificate generation on the Gateway. The `latest` tag tracks stable releases only.

```bash
umask 077
(
  set -eC
  sql=$(openssl rand -hex 20)
  temporal=$(openssl rand -hex 24)
  rabbit=$(openssl rand -hex 24)
  setup=$(openssl rand -hex 32)
  tls=$(openssl rand -hex 24)
  cat > .env <<EOF
VIGILOOM_IMAGE_TAG=0.1.0-preview.3
VIGILOOM_SQL_PASSWORD=Aa1!$sql
VIGILOOM_TEMPORAL_PASSWORD=$temporal
VIGILOOM_RABBITMQ_PASSWORD=$rabbit
VIGILOOM_SETUP_TOKEN=$setup
VIGILOOM_HTTP_PORT=127.0.0.1:5044
VIGILOOM_GATEWAY_AUTO_CERTIFICATE=true
VIGILOOM_TLS_CERT_PASSWORD=$tls
EOF
)
```

Keep `.env` private and out of Git. If the command reports that the file already exists, check whether it belongs to an existing deployment before proceeding. Generating new passwords in `.env` does not change the credentials stored by initialized databases or RabbitMQ.

### 3. Pull the images and start the platform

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

Open [initial setup](https://localhost:7043/account/setup) on the deployment host. From another computer, replace `localhost` with the deployment host name. Your browser may not trust the generated certificate. Verify the host and certificate before entering credentials. Continue to [create the first administrator](#setup).

If the page does not open, check which service failed to start.

```bash
docker compose logs --tail 80 sqlserver sql-init migrator
docker compose logs --tail 80 temporal gateway vigiloom-web vigiloom-identity
```

If Docker reports a subnet conflict, update `VIGILOOM_NETWORK_SUBNET`, `VIGILOOM_DYNAMIC_IP_RANGE`, and `VIGILOOM_GATEWAY_IP` together in `.env`. Keep the dynamic range and the fixed Gateway IP inside the new subnet. Choose a fixed IP outside the dynamic range.

<a id="storage"></a>
### 4. Keep your data across container changes

Use `docker compose stop` and `docker compose start` to pause and resume services. When recreating containers, keep the same Compose project name, configuration, and volumes.

| Named volumes | Contents |
| --- | --- |
| `sql-data` | Platform accounts, settings, monitoring data, and schedules |
| `postgres-data`, `rabbitmq-data` | Temporal workflow data and RabbitMQ state, respectively |
| `keys`, `packages` | Shared keys, Gateway certificates, and downloaded Agent packages |

Before moving the deployment directory, note the project name in `docker compose ls`. A different project name can cause Compose to create empty volumes, making existing data appear to be missing.

**Do not run `docker compose down -v` if you need to keep your data.** A regular `docker compose down` preserves these named volumes. Back up the databases, keys, and deployment configuration separately before upgrading.

On Docker Desktop for Windows, keep the named volumes. Mounting a Windows folder directly as the SQL Server data directory can prevent SQL Server from starting.

<details>
<summary>What should I check before upgrading an older preview?</summary>

- **Data location.** Stop the deployment and make a backup. If the old version used `data` or `VIGILOOM_DATA_PATH`, migrate the contents of `sqlserver`, `postgres`, `keys`, and `packages` to `sql-data`, `postgres-data`, `keys`, and `packages`, respectively. Preserve file permissions. You can reuse existing named volumes. The upgrade does not move these files automatically.
- **Database version.** After upgrading SQL Server to 2025, you cannot switch the upgraded databases directly back to 2022. Verify that you can restore the earlier backup before upgrading.
- **Credentials.** Keep the original `VIGILOOM_SQL_PASSWORD`, `VIGILOOM_TEMPORAL_PASSWORD`, `VIGILOOM_RABBITMQ_USER`, and `VIGILOOM_RABBITMQ_PASSWORD`. To rotate credentials, change them in the corresponding database or RabbitMQ first, then update the deployment configuration.
- **Multiple Observability instances.** When upgrading to a release with compressed metric aggregates for the first time, stop all instances, migrate the database, then start all instances on the new version. Before downgrading, stop all instances and run the corresponding downgrade migration to restore the compressed aggregates before starting the older version.

</details>

<a id="native"></a>
## Install from GitHub Releases

### 1. Download and verify the service packages

Open **Assets** on the [Server release page](https://github.com/ChengYen-Tang/Vigiloom/releases/tag/server-v0.1.0-preview.3). Use all ten packages for the same release and operating system, along with their `.sha256` files. Extract each service into its own directory and keep its dependencies together. The `vigiloom-deployment-…` archive contains deployment examples. Each service executable ships in its own archive.

Start in an empty directory and run the commands for your operating system. They download all ten packages and their checksum files, verify each SHA-256 checksum, and extract the packages. If you downloaded the files manually, skip the two download commands inside the loop.

**Linux x64** requires Bash, curl, sha256sum, and tar.

```bash
(
  set -e
  version=0.1.0-preview.3
  base="https://github.com/ChengYen-Tang/Vigiloom/releases/download/server-v$version"
  for service in migrator identity resources network observability operations host-monitoring security web gateway; do
    file="vigiloom-$service-$version-linux-x64.tar.gz"
    curl -fsSLO "$base/$file"
    curl -fsSLO "$base/$file.sha256"
    sha256sum -c "$file.sha256"
    mkdir "$service"
    tar -xzf "$file" -C "$service"
  done
)
```

Check that each executable in the table below has execute permission. For example, run `chmod +x gateway/Vigiloom.Gateway` from the download directory. Linux hosts still need system libraries such as ICU.

**Windows x64** uses PowerShell.

```powershell
$ErrorActionPreference = 'Stop'
$version = '0.1.0-preview.3'
$base = "https://github.com/ChengYen-Tang/Vigiloom/releases/download/server-v$version"
$services = 'migrator','identity','resources','network','observability','operations','host-monitoring','security','web','gateway'
foreach ($service in $services) {
    $file = "vigiloom-$service-$version-win-x64.zip"
    Invoke-WebRequest "$base/$file" -OutFile $file
    Invoke-WebRequest "$base/$file.sha256" -OutFile "$file.sha256"
    $expected = ((Get-Content "$file.sha256" -Raw).Trim() -split '\s+')[0]
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $expected) { throw "SHA-256 mismatch $file" }
    Expand-Archive -LiteralPath $file -DestinationPath $service
}
```

Windows executable names end in `.exe`. The packages include the .NET runtime and use ReadyToRun (R2R) precompilation starting with `0.1.0-preview.3`. The `web` package includes `Web.Client`. Docker images use a separate build process.

### 2. Prepare infrastructure and databases

Start SQL Server, Temporal backed by PostgreSQL, RabbitMQ, and Garnet. In this single-host example, internal services listen on loopback addresses. Users and Agents connect through the Gateway.

| Package | Executable | Example port | SQL database | Service's `ConnectionStrings__` suffix |
| --- | --- | --- | --- | --- |
| `migrator` | `Vigiloom.Migrator` | Runs once | All eight databases below | See step 3 |
| `identity` | `Vigiloom.Identity` | 5054 | VigiloomIdentity | `VigiloomIdentity` |
| `resources` | `Vigiloom.Resources` | 5055 | VigiloomResources | `Resources` |
| `network` | `Vigiloom.Network` | 5056 | VigiloomNetwork | `Network` |
| `observability` | `Vigiloom.Observability` | 5057 | VigiloomObservability | `Observability` |
| `operations` | `Vigiloom.Operations` | 5058 | VigiloomOperations | `Operations` |
| `host-monitoring` | `Vigiloom.HostMonitoring` | 5059 | VigiloomHost | `HostMonitoring` |
| `security` | `Vigiloom.Security` | 5060 | VigiloomSecurity | `Security` |
| `web` | `Vigiloom.Web` | 5043 | Vigiloom | `Vigiloom` |
| `gateway` | `Vigiloom.Gateway` | 5044, 7043 | — | — |

Create the eight empty databases with compatibility level 150 or higher. Compose's `sql-init` enables automatic shrinking and uses the SIMPLE recovery model for new databases. If you manage SQL Server yourself, choose these settings according to your backup requirements. Apply the following isolation settings to the new databases before starting the services.

```sql
ALTER DATABASE [VigiloomHost] SET ALLOW_SNAPSHOT_ISOLATION ON;
ALTER DATABASE [VigiloomHost] SET READ_COMMITTED_SNAPSHOT ON;
ALTER DATABASE [VigiloomNetwork] SET READ_COMMITTED_SNAPSHOT ON;
```

### 3. Initialize the databases

Set these eight environment variables for Migrator. Each value must be a full SQL Server connection string pointing to the specified database. The account running the migration needs permission to create tables and indexes.

| Environment variable | Database |
| --- | --- |
| `VIGILOOM_SCHEDULING_SQL_CONNECTION` | Vigiloom |
| `VIGILOOM_IDENTITY_SQL_CONNECTION` | VigiloomIdentity |
| `VIGILOOM_RESOURCES_SQL_CONNECTION` | VigiloomResources |
| `VIGILOOM_NETWORK_SQL_CONNECTION` | VigiloomNetwork |
| `VIGILOOM_HOST_SQL_CONNECTION` | VigiloomHost |
| `VIGILOOM_OBSERVABILITY_SQL_CONNECTION` | VigiloomObservability |
| `VIGILOOM_OPERATIONS_SQL_CONNECTION` | VigiloomOperations |
| `VIGILOOM_SECURITY_SQL_CONNECTION` | VigiloomSecurity |

From the Migrator directory, run `./Vigiloom.Migrator fresh-install` on Linux or `.\Vigiloom.Migrator.exe fresh-install` on Windows. This release initializes all eight databases in sequence. Check that the exit code is 0 before continuing.

### 4. Configure and start the services

Set the following variables in each process's environment. Use `x-platform-env` and each service's `environment` section in the [release configuration](https://github.com/ChengYen-Tang/Vigiloom/blob/server-v0.1.0-preview.3/compose.yaml) as a reference. Standalone executables do not automatically load Compose's `.env` file.

| Setting | Single-host example |
| --- | --- |
| Listening address | Give each internal service its own `ASPNETCORE_URLS` value. For Web, use `http://127.0.0.1:5043`. |
| Databases | Use the suffixes in step 2. For example, `ConnectionStrings__Network` points to VigiloomNetwork. The shared `ConnectionStrings__Scheduling` points to Vigiloom. |
| Service addresses | Set `Services__Identity__Url=http://127.0.0.1:5054`. Repeat for `Resources`, `Network`, `Observability`, `Operations`, `Security`, and `Web` using their ports. Both `Host` and `HostMonitoring` point to port 5059. |
| Infrastructure | Set `Temporal__Address` and `ConnectionStrings__Garnet` to the respective hosts and ports. Set `RabbitMQ__HostName`, `RabbitMQ__UserName`, and `RabbitMQ__Password`. |
| Persistent directories | Share `Vigiloom__DataProtection__KeyRingPath` across services. Web and Resources also share `Vigiloom__AgentPackages__CachePath`. Grant the relevant service accounts read and write access. |
| Initial setup | Set the same random `Vigiloom__SetupToken` on Web and Identity. You can generate it with `openssl rand -hex 32`. |
| Scheduling and instance identity | Set `Hangfire__Enabled=true` on Security. Give each instance a unique `Vigiloom__SelfTelemetry__InstanceId` such as `web-01` that stays the same across restarts. |

Check the service addresses and ports in the Gateway's `appsettings.json`. Set `Vigiloom__Gateway__SourceIdentityAddress=http://127.0.0.1:5057` on the Gateway. On the backends, set `Vigiloom__Gateway__TrustedProxies__0` to the actual source IP of the Gateway, `127.0.0.1` in this example.

For the HTTPS endpoint used in this guide, set `ASPNETCORE_URLS=http://127.0.0.1:5044` and `Vigiloom__Gateway__AutoCertificate=true` on the Gateway. Set `Vigiloom__Gateway__CertificatePath` to a persistent PFX file path and `Vigiloom__Gateway__CertificatePassword` to the certificate password.

Start the seven backend services first, then Web and Gateway. Use each service's extracted directory as its working directory. For example, run `./Vigiloom.Web` on Linux or `.\Vigiloom.Web.exe` on Windows from the Web directory. Keep each process running.

On the deployment host, open the [Gateway readiness check](http://127.0.0.1:5044/health/ready). A response of `Healthy` confirms that the Gateway is responding. Open [initial setup](https://localhost:7043/account/setup) to create the administrator and check the other services.

<a id="setup"></a>
## Create the first administrator

Have your deployment's setup key ready. The username and password you choose here are the credentials you will use to sign in to Vigiloom.

![Create an administrator form with fields for the setup key, administrator username, password, and password confirmation](images/en/initial-setup.jpg)

1. Open `/account/setup` on the Gateway. Enter the **Setup key**. For Docker, use `VIGILOOM_SETUP_TOKEN` from `.env`. For standalone services, use `Vigiloom__SetupToken`.
2. Enter the **Administrator username**, type the password twice, and select **Create an administrator**. Sign in with the new credentials. If an administrator already exists, the setup page redirects you to sign-in or the console.
3. Remove the setup key and restart Web and Identity.
   - **Docker Hub.** Remove both `Vigiloom__SetupToken` entries in `compose.yaml`, then delete `VIGILOOM_SETUP_TOKEN` from `.env`. Removing only the latter activates the example default. Run `docker compose up -d --no-deps --force-recreate vigiloom-identity vigiloom-web`.
   - **Standalone services.** Remove the `Vigiloom__SetupToken` environment variable from Web and Identity and restart both services.
4. Sign in again. Open **Platform settings → Platform health and jobs**, then select **Self** in **Overview**. Check that Vigiloom services are reporting. If the list is empty, check connectivity from each service to Observability.

By default, Self collects operational status and HTTP request metrics. To investigate DNS, connection, or other ASP.NET Core metrics, set `Vigiloom__SelfTelemetry__DetailedMetrics=true` on the relevant service and restart it.

Give the administrator a Gateway URL that users can reach. Follow the [administrator guide](administrator.en.md) to start monitoring the first resource.
