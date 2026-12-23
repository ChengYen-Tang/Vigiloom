# Prepare infrastructure and initialize the databases

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/databases.md)

## Prepare infrastructure and databases

Start SQL Server, RabbitMQ, and Garnet. In this single-host example, internal services listen on loopback addresses. Users and Agents connect through the Gateway.

| Package | Executable | Example port | SQL database | Service's `ConnectionStrings__` suffix |
| --- | --- | --- | --- | --- |
| `migrator` | `Vigiloom.Migrator` | Runs once | All eight databases below | See the Migrator settings below |
| `identity` | `Vigiloom.Identity` | 5054 | VigiloomIdentity | `VigiloomIdentity` |
| `resources` | `Vigiloom.Resources` | 5055 | VigiloomResources | `Resources` |
| `network` | `Vigiloom.Network` | 5056 | VigiloomNetwork | `Network` |
| `observability` | `Vigiloom.Observability` | 5057 | VigiloomObservability | `Observability` |
| `operations` | `Vigiloom.Operations` | 5058 | VigiloomOperations | `Operations` |
| `host-monitoring` | `Vigiloom.HostMonitoring` | 5059 | VigiloomHost | `HostMonitoring` |
| `security` | `Vigiloom.Security` | 5060 | VigiloomSecurity | `Security` |
| `mcp` | `Vigiloom.Mcp` | 5061 | — | — |
| `web` | `Vigiloom.Web` | 5043 | Vigiloom | `Vigiloom` |
| `gateway` | `Vigiloom.Gateway` | 5044, 7043 | — | — |

Create the eight empty databases with compatibility level 150 or higher. Compose's `sql-init` enables automatic shrinking and uses the SIMPLE recovery model for new databases. If you manage SQL Server yourself, choose these settings according to your backup requirements. Apply the following isolation settings to the new databases before starting the services.

```sql
ALTER DATABASE [VigiloomHost] SET ALLOW_SNAPSHOT_ISOLATION ON;
ALTER DATABASE [VigiloomHost] SET READ_COMMITTED_SNAPSHOT ON;
ALTER DATABASE [VigiloomNetwork] SET READ_COMMITTED_SNAPSHOT ON;
```

## Initialize the databases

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

### Compact existing monitoring history

Stop older Operations, Host Monitoring, Observability and Security instances before migrating their databases. Start the updated services after migration. Security compresses existing Microsoft documents and eligible advisory pages and shares identical Windows finding evidence. Observability compresses incident payloads. Keep enough free space for index rebuilds, transaction logs and any rollback.

After upgrading all Operations readers, set `VIGILOOM_OPERATIONS_SQL_CONNECTION` in the Migrator environment. Run these commands once on an existing installation. Both can be run again after an interruption.

```sh
./Vigiloom.Migrator compact-host-logs
./Vigiloom.Migrator compact-host-timeline
```

On Windows, use `Vigiloom.Migrator.exe`. The first command converts eligible Windows XML, Linux Journal and text entries in batches. The second removes links and summaries that Operations can reconstruct from the original logs. Distinct evidence remains intact.

For a rollback, stop the affected services. Run `./Vigiloom.Migrator restore-host-timeline` before starting readers that require stored links. Use the updated EF migrations to roll back the affected contexts before starting older binaries.

| Context | Target before the format change |
|---|---|
| `CentralLogsDbContext` | `20261222103645_WindowsEventLayouts` for Linux logs, or `20261220024615_CoverHostLogFacets` for Windows XML |
| `SecurityAnalysisDbContext` | `20261222133512_CompressMsrcArtifacts` for shared evidence, or `20261220082730_YaraRuleLibrary` for MSRC documents |
| `ServiceObservabilityDbContext` | `20261221170030_RemoveInstanceLimitsAndAdmission` for incident payloads |

### Rollback after permanent deletion

Operations retains deleted application IDs to prevent delayed logs, events or alerts from recreating history. The EF migration `20261222171204_FenceDeletedApplications` blocks rollback while `operations.DeletedApplications` contains records. Do not empty this table to force a rollback.

---

[Configure and start the services](services.md)
