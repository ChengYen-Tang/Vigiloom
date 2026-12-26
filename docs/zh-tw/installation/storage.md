# 保留 Docker 資料與升級前檢查

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/storage.md)

在原部署的 `docker/` 目錄操作，沿用原本的 `.env`、專案名稱及磁碟區。臨時停機用 `stop`，要恢復相同容器時用 `start`。若已變更設定或映像，請依下方更新步驟重建。

| 部署方式 | 暫停 | 恢復 |
| --- | --- | --- |
| 內建 SQL Server | `docker compose stop` | `docker compose start` |
| 外部 SQL Server | `docker compose -f compose.external-sql.yaml stop` | `docker compose -f compose.external-sql.yaml start` |
| 從原始碼建置 | `docker compose -f compose.yaml -f compose.dev.yaml stop` | `docker compose -f compose.yaml -f compose.dev.yaml start` |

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

先備份八個 SQL 資料庫、其他持久資料、金鑰和部署設定，並確認可還原。保留原本的帳密、專案名稱、連接埠、網段、憑證設定及 `VIGILOOM_SETUP_TOKEN=''`。

在替換檔案前，依部署方式確認 RabbitMQ 版本。

| 部署方式 | 檢查 RabbitMQ 版本 |
| --- | --- |
| 內建 SQL Server | `docker compose exec rabbitmq rabbitmq-diagnostics -q server_version` |
| 外部 SQL Server | `docker compose -f compose.external-sql.yaml exec rabbitmq rabbitmq-diagnostics -q server_version` |
| 從原始碼建置 | `docker compose -f compose.yaml -f compose.dev.yaml exec rabbitmq rabbitmq-diagnostics -q server_version` |

新安裝預設使用 4.4.2。若既有磁碟區使用 4.1.x，請先在 `.env` 將 `VIGILOOM_RABBITMQ_TAG` 設為目前的映像標籤（例如 `4.1.8-alpine`）。依 [RabbitMQ 升級指南](https://www.rabbitmq.com/docs/upgrade) 先升到 4.2.x，確認穩定版功能旗標已啟用，再升到 4.4.x。請勿用舊版 RabbitMQ 開啟已升級的磁碟區。

選擇下面一組更新指令。使用 Docker Hub 時，先取得目標 Server 版本的 Compose 檔，在現有 `.env` 更新 `VIGILOOM_IMAGE_TAG`，核對映像後再拉取。使用原始碼時，先切換到目標版本的完整原始碼。執行 `stop` 前安排停機，並停止這套部署以外、仍會寫入相同資料庫的服務及副本。

### 內建 SQL Server

```bash
docker compose config --images
docker compose pull
docker compose stop
docker compose up -d --no-build
docker compose ps -a
docker compose logs --tail 80 migrator
```

### 外部 SQL Server

```bash
docker compose -f compose.external-sql.yaml config --images
docker compose -f compose.external-sql.yaml pull
docker compose -f compose.external-sql.yaml stop
docker compose -f compose.external-sql.yaml up -d --no-build
docker compose -f compose.external-sql.yaml ps -a
docker compose -f compose.external-sql.yaml logs --tail 80 migrator
```

### 從原始碼建置

```bash
docker compose -f compose.yaml -f compose.dev.yaml config --images
docker compose -f compose.yaml -f compose.dev.yaml stop
docker compose -f compose.yaml -f compose.dev.yaml up -d --build
docker compose -f compose.yaml -f compose.dev.yaml ps -a
docker compose -f compose.yaml -f compose.dev.yaml logs --tail 80 migrator
```

### 更新後檢查

依[啟動檢查](start.md)核對 Migrator 結果，再到 [Self](../administrator/self.md) 確認實例、依賴和檢查時間。讓 [MCP 用戶端](../administrator/mcp.md)重新連線，取得目前的工具清單和操作指南。

若手動部署服務包，停止寫入後用同版 [Migrator](databases.md) 執行一次 `fresh-install`，成功後再[啟動服務](services.md)。這個命令會依序套用八個資料庫尚未執行的移轉。
