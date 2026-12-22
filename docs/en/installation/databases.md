# Prepare infrastructure and initialize the databases

[Documentation](../README.md) › [Installation and deployment](README.md) · [繁體中文](../../zh-tw/installation/databases.md)

## Prepare infrastructure and databases

Start SQL Server, Temporal backed by PostgreSQL, RabbitMQ, and Garnet. In this single-host example, internal services listen on loopback addresses. Users and Agents connect through the Gateway.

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

### Switching Windows event storage formats

Before applying `WindowsEventLayouts` for the first time, stop all older Operations instances. Start the updated instances after migration. Older instances cannot read events stored as templates and values. Existing log entries keep their original text and expire under the configured retention policy.

To return to a version without template support, stop all Operations instances. Use the updated `CentralLogsDbContext` to migrate back to `20261220024615_CoverHostLogFacets`. Verify that the XML has been restored before starting the older binaries. Allow extra space for the expanded data and the transaction log.

### Linux logs and Microsoft security documents

Stop all older Operations and Security instances before migrating their databases. Start each updated service only after its migration completes. Operations stores new journal and text file entries in a compact format when it saves space. Existing logs expire normally. The Security initializer compresses existing MSRC documents individually and skips those already compressed.

To roll back, stop the affected services and use the updated migrations to restore the original data before starting older binaries. For `CentralLogsDbContext`, target `20261222103645_WindowsEventLayouts`. For `SecurityAnalysisDbContext`, target `20261220082730_YaraRuleLibrary`. Allow extra space for the restored data and transaction logs.

---

[Configure and start the services](services.md)
