# 準備基礎服務與初始化資料庫

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/databases.md)

## 準備服務和資料庫

先備妥 SQL Server、RabbitMQ 和 Garnet。下表為單機範例，內部服務只監聽回送位址，使用者和 Agent 透過 Gateway 連線。

| 套件代號 | 執行檔 | 範例連接埠 | SQL 資料庫 | 服務的 `ConnectionStrings__` 後綴 |
| --- | --- | --- | --- | --- |
| `migrator` | `Vigiloom.Migrator` | 一次性執行 | 下列八個資料庫 | 另見下方 |
| `identity` | `Vigiloom.Identity` | 5054 | VigiloomIdentity | `VigiloomIdentity` |
| `resources` | `Vigiloom.Resources` | 5055 | VigiloomResources | `Resources` |
| `network` | `Vigiloom.Network` | 5056 | VigiloomNetwork | `Network` |
| `observability` | `Vigiloom.Observability` | 5057 | VigiloomObservability | `Observability` |
| `operations` | `Vigiloom.Operations` | 5058 | VigiloomOperations | `Operations` |
| `host-monitoring` | `Vigiloom.HostMonitoring` | 5059 | VigiloomHost | `HostMonitoring` |
| `security` | `Vigiloom.Security` | 5060 | VigiloomSecurity | `Security` |
| `mcp` | `Vigiloom.Mcp` | 5061 | — | — |
| `web` | `Vigiloom.Web` | 5043 | Vigiloom | `Vigiloom` |
| `gateway` | `Vigiloom.Gateway` | 5044、7043 | — | — |

建立表中的八個空白資料庫，相容性層級至少為 150。Compose 的 `sql-init` 會為新資料庫開啟自動收縮並使用 SIMPLE 復原模式。自行管理 SQL Server 時可依備份需求決定這兩項設定。啟動服務前請在新資料庫套用下列隔離設定。

```sql
ALTER DATABASE [VigiloomHost] SET ALLOW_SNAPSHOT_ISOLATION ON;
ALTER DATABASE [VigiloomHost] SET READ_COMMITTED_SNAPSHOT ON;
ALTER DATABASE [VigiloomNetwork] SET READ_COMMITTED_SNAPSHOT ON;
```

## 執行資料庫初始化

為 Migrator 設定以下八個環境變數，每個值都是指向指定資料庫的完整 SQL Server 連線字串。執行帳號需有建立資料表及索引的權限。

| 環境變數 | 資料庫 |
| --- | --- |
| `VIGILOOM_SCHEDULING_SQL_CONNECTION` | Vigiloom |
| `VIGILOOM_IDENTITY_SQL_CONNECTION` | VigiloomIdentity |
| `VIGILOOM_RESOURCES_SQL_CONNECTION` | VigiloomResources |
| `VIGILOOM_NETWORK_SQL_CONNECTION` | VigiloomNetwork |
| `VIGILOOM_HOST_SQL_CONNECTION` | VigiloomHost |
| `VIGILOOM_OBSERVABILITY_SQL_CONNECTION` | VigiloomObservability |
| `VIGILOOM_OPERATIONS_SQL_CONNECTION` | VigiloomOperations |
| `VIGILOOM_SECURITY_SQL_CONNECTION` | VigiloomSecurity |

在 Migrator 目錄執行 `./Vigiloom.Migrator fresh-install`，Windows 使用 `.\Vigiloom.Migrator.exe fresh-install`。確認結束碼為 0。此版本的指令會依序初始化全部八個資料庫。

### 精簡既有監控歷史

移轉前先停止舊版 Operations、Host Monitoring、Observability 與 Security 實例，移轉完成後再啟動新版。Security 會壓縮既有 Microsoft 文件與符合條件的漏洞情報頁，並讓相同的 Windows 漏洞證據共用一份內容。Observability 會壓縮異常診斷資料。請為索引重建、交易記錄及可能的降版還原預留空間。

所有讀取日誌的 Operations 實例升級後，在 Migrator 環境設定 `VIGILOOM_OPERATIONS_SQL_CONNECTION`。已有歷史資料的環境各執行一次以下指令，中斷後可重跑。

```sh
./Vigiloom.Migrator compact-host-logs
./Vigiloom.Migrator compact-host-timeline
```

Windows 使用 `Vigiloom.Migrator.exe`。第一個指令分批轉換符合條件的 Windows XML、Linux Journal 與文字檔日誌。第二個指令移除時間線上可從原日誌重建的連結和摘要，保留內容不同的證據。

降版前先停止相關服務。若舊版需要已儲存的時間線連結，先執行 `./Vigiloom.Migrator restore-host-timeline`。用新版 EF 移轉程式將受影響的資料庫回退後，再啟動舊版程式。

| 資料庫內容 | 格式變更前的移轉版本 |
|---|---|
| `CentralLogsDbContext` | Linux 日誌回退至 `20261222103645_WindowsEventLayouts`，Windows XML 回退至 `20261220024615_CoverHostLogFacets` |
| `SecurityAnalysisDbContext` | 共用證據回退至 `20261222133512_CompressMsrcArtifacts`，MSRC 文件回退至 `20261220082730_YaraRuleLibrary` |
| `ServiceObservabilityDbContext` | 異常診斷資料回退至 `20261221170030_RemoveInstanceLimitsAndAdmission` |

### 永久刪除後的降版限制

永久刪除應用後，Operations 會保留已刪除的服務識別碼，防止延遲到達的日誌、事件或告警重新寫入。當 `operations.DeletedApplications` 有紀錄時，EF Core 會拒絕回退移轉 `20261222171204_FenceDeletedApplications`。請勿清空此表來強制降版。

---

[設定並啟動各服務](services.md)
