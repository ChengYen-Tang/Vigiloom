# 保留 Docker 資料與升級前檢查

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/storage.md)

暫停和恢復服務可用 `docker compose stop` 與 `docker compose start`。如需重建容器，請沿用相同的 Compose 專案名稱、設定檔和資料磁碟區。

| 磁碟區 | 保留內容 |
| --- | --- |
| `sql-data` | 平台帳號、設定、監控資料及排程 |
| `postgres-data`、`rabbitmq-data` | Temporal 工作資料與 RabbitMQ 狀態 |
| `keys`、`packages` | 共用金鑰、Gateway 憑證及已下載的 Agent 套件 |

更換部署目錄前，請記下 `docker compose ls` 顯示的專案名稱。若名稱改變，Compose 可能建立空白磁碟區，讓既有資料看似消失。

**不要在需要保留資料的環境執行 `docker compose down -v`。** 一般的 `docker compose down` 會保留這些具名磁碟區。更新前另行備份資料庫、金鑰和部署設定。

在 Windows Docker Desktop 上請沿用具名磁碟區。直接把 Windows 資料夾掛到 SQL Server 的資料目錄可能導致啟動失敗。

## 從舊版預覽環境升級前要檢查什麼？

- **資料位置**　先停機並備份。若舊版使用 `data` 或 `VIGILOOM_DATA_PATH`，新版不會自動搬移。將 `sqlserver`、`postgres`、`keys`、`packages` 的內容分別移到對應的 `sql-data`、`postgres-data`、`keys`、`packages` 磁碟區，保留檔案權限。已使用具名磁碟區的項目可沿用。
- **資料庫版本**　SQL Server 升至 2025 後不能直接換回 2022。升級前請先確認能還原先前的備份。
- **既有密碼**　沿用初始化時的 `VIGILOOM_SQL_PASSWORD`、`VIGILOOM_TEMPORAL_PASSWORD`、`VIGILOOM_RABBITMQ_USER` 和 `VIGILOOM_RABBITMQ_PASSWORD`。若需輪替，先在對應的資料庫或 RabbitMQ 更新帳密，再同步修改部署設定。
- **多個 Observability 實例**　首次升級至支援指標彙總壓縮的版本時，先停止全部實例，完成資料庫升級後再一起啟動新版。降版前也要先全部停止，透過對應的降版移轉還原已壓縮的彙總，再啟動舊版。

---

[啟動容器與檢查服務](start.md)
