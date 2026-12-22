# 準備基礎服務與初始化資料庫

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/databases.md)

## 準備服務和資料庫

先備妥 SQL Server、使用 PostgreSQL 的 Temporal、RabbitMQ 和 Garnet。下表為單機範例，內部服務只監聽回送位址，使用者和 Agent 透過 Gateway 連線。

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

### Windows 事件儲存格式切換

首次套用 `WindowsEventLayouts` 時，先停止所有舊版 Operations 實例，完成移轉後再啟動新版。舊版無法讀取拆成範本與數值的新事件。既有日誌保留原文，依原保存期限清除。

若要退回不支援範本的版本，先停止所有 Operations 實例，使用新版的 `CentralLogsDbContext` 將移轉回退至 `20261220024615_CoverHostLogFacets`，確認 XML 已還原後才啟動舊版。還原完整 XML 需要額外的資料檔與交易記錄空間。

### Linux 日誌與 Microsoft 安全性文件

移轉前先停止所有舊版 Operations 和 Security 實例。各自的資料庫移轉完成後，再啟動對應的新版服務。Operations 會在能節省空間時精簡新收到的 Journal 與文字檔日誌，既有日誌依原保存期限清除。Security 初始化時會逐份壓縮既有 MSRC 文件，已壓縮的文件會自動跳過。

若要降版，先停止受影響的服務，用新版移轉程式還原資料後再啟動舊版。`CentralLogsDbContext` 回退至 `20261222103645_WindowsEventLayouts`，`SecurityAnalysisDbContext` 回退至 `20261220082730_YaraRuleLibrary`。請預留還原資料和交易記錄所需的額外空間。

---

[設定並啟動各服務](services.md)
