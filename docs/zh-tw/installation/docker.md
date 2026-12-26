# 選擇 Docker Compose 部署方式

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/docker.md)

三種方式都在 Linux x64 容器執行 Vigiloom、RabbitMQ 和 Garnet，對外只開放 Gateway。先依 SQL Server 的位置和平台映像來源選一種。

| 需求 | 在 `docker/` 使用的檔案 | 資料庫如何準備 |
| --- | --- | --- |
| [單機試用，直接用 Docker Hub 映像](start.md#bundled) | [compose.yaml](../../../docker/compose.yaml) 單獨使用 | 內建 SQL Server 2025 Developer，`sql-init` 建立缺少的資料庫 |
| [IT 已管理 SQL Server，平台使用 Docker Hub 映像](start.md#external-sql) | [compose.external-sql.yaml](../../../docker/compose.external-sql.yaml) 單獨使用 | 先在外部建立八個資料庫，容器不會啟動 `sqlserver` 或 `sql-init` |
| [開發或驗證尚未發布的程式碼](start.md#source) | 依序載入 `compose.yaml` 和 `compose.dev.yaml` | 沿用內建 SQL Server 和 `sql-init` |

三種方式都由 `migrator` 套用資料表結構。**不要把外部 SQL 版疊加在內建版上**，否則會保留內建 SQL 服務。`compose.dev.yaml` 只覆寫映像與建置設定，無法獨立啟動整套平台。

<a id="source"></a>

## 準備檔案與映像版本

- **指定版本**　從 [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases) 下載 `vigiloom-deployment-<version>.tar.gz`，解壓後進入 `docker/`。發布包的 `.env.example` 已指定 `VIGILOOM_IMAGE_TAG`，保留該值就能使用對應版本的 11 個 Vigiloom 映像。
- **追蹤 latest**　儲存庫的 `.env.example` 預設使用 `latest`。這個標籤指向的版本可能改變，執行 `pull` 再 `up` 才會套用拉回來的映像。需要重現部署時，建議指定完整版本號，省略 `server-v`。
- **從原始碼建置**　取得完整儲存庫後進入 `docker/`。部署壓縮檔沒有 `compose.dev.yaml` 和原始碼。開發版從各服務的 Dockerfile 建置 `vigiloom-preview-*:local`，`VIGILOOM_IMAGE_TAG` 不會切換這些映像的版本。SQL Server、RabbitMQ 和 Garnet 仍使用預建映像。

## 建立 .env

首次安裝在 `docker/` 執行 `cp -n .env.example .env`，將[設定範例](../../../docker/.env.example)複製為 `.env`。在 `.env` 填寫 `VIGILOOM_SQL_PASSWORD`、`VIGILOOM_RABBITMQ_PASSWORD` 和至少 32 個字元的隨機 `VIGILOOM_SETUP_TOKEN`。三者使用不同值。使用內建 SQL 也可以略過複製步驟，直接[自動產生設定](#credentials)。

預設專案名稱為 `vigiloom`。如果開發環境和正式環境在同一台主機，請在開發用的 `.env` 設定獨立的 `COMPOSE_PROJECT_NAME`、`VIGILOOM_HTTP_PORT` 和 `VIGILOOM_HTTPS_PORT`，並調整 `VIGILOOM_NETWORK_SUBNET`、`VIGILOOM_DYNAMIC_IP_RANGE` 和 `VIGILOOM_GATEWAY_IP`，使用不重疊的網段，避免共用資料或搶用連接埠。既有環境請先看[資料保存與升級](storage.md)。

若外部 SQL 版有設定 `VIGILOOM_HTTP_BIND` 或 `VIGILOOM_HTTPS_BIND`，對應的連接埠會優先使用這兩個設定。

使用內建 SQL 或開發版並已填好 `.env`，可直接[啟動與檢查](start.md)。

<a id="external-sql"></a>

## 使用現有 SQL Server

1. 在目標 SQL Server 2019 以上的執行個體，用 SSMS 或 sqlcmd 執行 [initialize-databases.sql](../../../docker/initialize-databases.sql)。預設略過已存在的資料庫。若已自行建立，請核對[隔離設定](databases.md)。設定 `@ConfigureExisting = 1` 也會套用 SIMPLE 復原模式與自動收縮，請先確認備份需求。
2. 在 `.env` 填入容器能連到的 `VIGILOOM_SQL_SERVER`（例如 `sql.example.com,1433`）、`VIGILOOM_SQL_USER` 和 `VIGILOOM_SQL_PASSWORD`。該帳號需要八個資料庫的結構移轉權限。分開使用移轉與執行帳號時，可依 [Docker 設定說明](../../../docker/README.md) 指定各資料庫的連線字串。

3. [以外部 SQL 模式啟動](start.md#external-sql)，確認 `migrator` 成功結束。

<a id="credentials"></a>

## 自動產生內建 SQL Server 的首次設定

若尚未建立 `.env`，可在 `docker/` 用 Bash 和 OpenSSL 執行下列指令。先在同一個 shell 設定 `version=版本號`，完整版本號請省略 `server-v`。開發版請用 `version=local`，後續依[開發版指令](start.md#source)建置。

```bash
(
  umask 077
  set -eC
  : "${version:?Set the Server version in this shell first}"
  test -f compose.yaml || exit 1
  sql=$(openssl rand -hex 20)
  rabbit=$(openssl rand -hex 24)
  setup=$(openssl rand -hex 32)
  tls=$(openssl rand -hex 24)
  cat > .env <<EOF
VIGILOOM_IMAGE_TAG=$version
VIGILOOM_SQL_PASSWORD=Aa1!$sql
VIGILOOM_RABBITMQ_PASSWORD=$rabbit
VIGILOOM_SETUP_TOKEN=$setup
VIGILOOM_HTTP_PORT=127.0.0.1:5044
VIGILOOM_GATEWAY_AUTO_CERTIFICATE=true
VIGILOOM_TLS_CERT_PASSWORD=$tls
EOF
)
```

妥善保存 `.env`，不要提交到 Git。若出現檔案已存在的錯誤，先確認是否為既有部署。重新產生密碼不會同步修改已初始化的資料庫或 RabbitMQ 帳密。

---

[啟動容器與檢查服務](start.md)
