# 保留 Docker 資料與升級前檢查

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/storage.md)

暫停和恢復服務可用 `docker compose stop` 與 `docker compose start`。如需重建容器，請沿用相同的 Compose 專案名稱、設定檔和資料磁碟區。

外部 SQL 版不建立 `sql-data`。若主機已用資料夾保存金鑰與套件，請將 `VIGILOOM_DATA_PATH` 設為原本包含 `keys/` 與 `packages/` 的絕對路徑。搬移目錄時，將 `COMPOSE_PROJECT_NAME` 設為原專案名稱。

| 磁碟區 | 保留內容 |
| --- | --- |
| `sql-data` | 平台帳號、設定、監控資料及排程 |
| `rabbitmq-data` | RabbitMQ 狀態 |
| `keys`、`packages` | 共用金鑰、Gateway 憑證及已下載的 Agent 套件 |

更換部署目錄前，請記下 `docker compose ls` 顯示的專案名稱。若名稱改變，Compose 可能建立空白磁碟區，讓既有資料看似消失。

**不要在需要保留資料的環境執行 `docker compose down -v`。** 一般的 `docker compose down` 會保留這些具名磁碟區。更新前另行備份資料庫、金鑰和部署設定。

在 Windows Docker Desktop 上請沿用具名磁碟區。直接把 Windows 資料夾掛到 SQL Server 的資料目錄可能導致啟動失敗。

## 更新整套服務

替換 Compose 檔之前，先用 `docker compose exec rabbitmq rabbitmq-diagnostics -q server_version` 確認 RabbitMQ 版本。新安裝預設使用 4.4.2。若既有磁碟區使用 4.1.x，請先在 `.env` 將 `VIGILOOM_RABBITMQ_TAG` 設為目前的映像標籤（例如 `4.1.8-alpine`）。依 [RabbitMQ 升級指南](https://www.rabbitmq.com/docs/upgrade) 先升到 4.2.x，確認穩定版功能旗標已啟用，再升到 4.4.x。請勿用舊版 RabbitMQ 開啟已升級的磁碟區。

1. 先備份八個 SQL 資料庫、其他持久資料、金鑰和部署設定，確認可還原。保留 Compose 專案名稱、磁碟區，以及資料庫與 RabbitMQ 的帳密。
2. 從同一個 Server 標籤取得 [Compose 設定檔](docker.md)，合併自己的連接埠、網段和憑證設定。保留 `VIGILOOM_SETUP_TOKEN=''`。只更新 `.env` 的 `VIGILOOM_IMAGE_TAG`，不要重新產生密碼。
3. 先執行 `docker compose config --images` 核對版本，再執行 `docker compose pull`。安排停機，停止所有寫入服務和副本，再以相同專案名稱執行 `docker compose up -d --no-build`。
4. 依[啟動檢查](start.md)核對 Migrator 結果，再到 [Self](../administrator/self.md) 確認實例、依賴和檢查時間。讓 [MCP 用戶端](../administrator/mcp.md)重新連線，取得目前的工具清單和操作指南。

若手動部署服務包，停止寫入後用同版 [Migrator](databases.md) 執行一次 `fresh-install`，成功後再[啟動服務](services.md)。這個命令會依序套用八個資料庫尚未執行的移轉。
