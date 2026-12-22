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

## 更新整套服務

1. 先備份八個 SQL 資料庫、其他持久資料、金鑰和部署設定，確認可還原。保留 Compose 專案名稱、磁碟區，以及資料庫與 RabbitMQ 的帳密。
2. 從同一個 Server 標籤取得 [Compose 與啟動腳本](docker.md)，合併自己的連接埠、網段和憑證設定。保留首次設定密鑰已移除的狀態。只更新 `.env` 的 `VIGILOOM_IMAGE_TAG`，不要重新產生密碼。
3. 先執行 `docker compose config --images` 核對版本，再執行 `docker compose pull`。安排停機，停止所有寫入服務和副本，再以相同專案名稱執行 `docker compose up -d --no-build`。
4. 依[啟動檢查](start.md)核對 Migrator 結果，再到 [Self](../administrator/self.md) 確認實例、依賴和檢查時間。讓 [MCP 用戶端](../administrator/mcp.md)重新連線，取得目前的工具清單和操作指南。

若手動部署服務包，停止寫入後用同版 [Migrator](databases.md) 執行一次 `fresh-install`，成功後再[啟動服務](services.md)。這個命令會依序套用八個資料庫尚未執行的移轉。
