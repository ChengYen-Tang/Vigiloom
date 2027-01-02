# 保留 Docker 資料與升級前檢查

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/storage.md)

在原部署的 `docker/` 目錄操作，沿用原本的 `.env`、專案名稱及磁碟區。若已變更設定或映像，請依下方更新步驟重建。

所有組合都用 `docker compose stop` 暫停、`docker compose start` 恢復。Compose 只管理本機容器，外部服務須另外備份和維護。只有內建 SQL 和 RabbitMQ 會分別建立 `sql-data` 和 `rabbitmq-data`。若主機已用資料夾保存金鑰與套件，請將 `VIGILOOM_DATA_PATH` 設為原本包含 `keys/` 與 `packages/` 的絕對路徑。搬移目錄時，將 `COMPOSE_PROJECT_NAME` 設為原專案名稱。

| 磁碟區 | 保留內容 |
| --- | --- |
| `sql-data` | 平台帳號、設定、監控資料及排程 |
| `rabbitmq-data` | RabbitMQ 狀態 |
| `keys`、`packages` | 共用金鑰、Gateway 憑證及已下載的 Agent 套件 |
| `diagnostics` | Host Monitoring 儲存的 Agent 壓縮診斷檔。使用主機目錄時為 `VIGILOOM_DATA_PATH` 下的 `diagnostics/` |

### Agent 診斷儲存

故障摘要保存在 Host Monitoring SQL 資料庫，檔案預設存於容器的 `/data/diagnostics`。所有 Host Monitoring 副本應掛載同一個可寫入的目錄，並使用相同容量設定。跨主機部署時需提供共享儲存。請一起備份摘要與檔案，並限制檔案存取權。

每天以 UTC 計算，每台設備最多接受 3 包自動樣本，每包最多 5 MB。同一天相同故障指紋只保留一份自動樣本，其他主機仍保留摘要。手動收集同樣受單檔及總容量限制。預設檔案容量為 1 GiB，在 `.env` 設定 `VIGILOOM_DIAGNOSTICS_BYTES` 可調整。容量不足時保留摘要。故障資料保存 14 天，Host 每小時清理過期資料和孤立檔案。請保持排程服務啟用。

分批更新時先執行資料庫移轉，再更新 Operations、Host Monitoring、Gateway 和 Web，最後更新 Agent 與 Updater。若需要回滾應用程式，可保留新增資料表。表內仍有資料時，移轉會拒絕刪表。

更換部署目錄前，請記下 `docker compose ls` 顯示的專案名稱。若名稱改變，Compose 可能建立空白磁碟區，讓既有資料看似消失。

**不要在需要保留資料的環境執行 `docker compose down -v`。** 一般的 `docker compose down` 會保留這些具名磁碟區。更新前另行備份資料庫、金鑰和部署設定。

在 Windows Docker Desktop 上請沿用具名磁碟區。直接把 Windows 資料夾掛到 SQL Server 的資料目錄可能導致啟動失敗。

## 更新整套服務

先備份八個 SQL 資料庫、其他持久資料、金鑰和部署設定，並確認可還原。保留原本的帳密、專案名稱、連接埠、網段、憑證設定及 `VIGILOOM_SETUP_TOKEN=''`。

替換檔案前，使用內建 RabbitMQ 時先執行 `docker compose exec rabbitmq rabbitmq-diagnostics -q server_version`。使用外部 RabbitMQ 可略過下方內建版本升級步驟。

新安裝預設使用 4.4.2。若既有磁碟區使用 4.1.x，請先在 `.env` 將 `VIGILOOM_RABBITMQ_TAG` 設為目前的映像標籤（例如 `4.1.8-alpine`）。依 [RabbitMQ 升級指南](https://www.rabbitmq.com/docs/upgrade) 先升到 4.2.x，確認穩定版功能旗標已啟用，再升到 4.4.x。請勿用舊版 RabbitMQ 開啟已升級的磁碟區。

更新時請保留原本的 `.env`，換入完整的 `docker/` 目錄，包括 `infrastructure/`。若首次改用模組化部署，先依[部署選擇](docker.md#modules)補上 `COMPOSE_PATH_SEPARATOR=,` 與 `COMPOSE_FILE`，保留原本的服務位置。使用內建 SQL 時移除範例中的外部 SQL 位址和帳號。若只有 SQL 在外部，請用 `COMPOSE_FILE=compose.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml`，不再加 `-f`。變更連線不會搬移資料，若要更換服務主機，請先安排資料移轉。

先核對 `docker compose config --services`，確認相依服務與預期相符。安排停機並停止其他寫入相同資料庫的程序。使用 Docker Hub 時，在 `.env` 更新 `VIGILOOM_IMAGE_TAG`。開發環境則先取得目標版本的完整原始碼。

若曾用 `--scale` 擴充服務，先用 `docker compose ps` 核對實例數，並在下方的 `up` 指令保留原本的 `--scale` 參數。例如要保留兩個 Network 實例，使用 Docker Hub 映像時執行 `docker compose up -d --no-build --scale vigiloom-network=2`，從原始碼建置時則將 `--no-build` 改成 `--build`。

### Docker Hub 映像

```bash
docker compose config --images
docker compose pull
docker compose stop
docker compose up -d --no-build
docker compose ps -a
docker compose logs --tail 80 migrator
```

### 從原始碼建置

```bash
docker compose config --images
docker compose stop
docker compose up -d --build
docker compose ps -a
docker compose logs --tail 80 migrator
```

### 更新後檢查

依[啟動檢查](start.md)核對 Migrator 結果，再到 [Self](../administrator/self.md) 確認實例、依賴和檢查時間。讓 [MCP 用戶端](../administrator/mcp.md)重新連線，取得目前的工具清單和操作指南。

若手動部署服務包，停止寫入後用同版 [Migrator](databases.md) 執行一次 `fresh-install`，成功後再[啟動服務](services.md)。這個命令會依序套用八個資料庫尚未執行的移轉。
