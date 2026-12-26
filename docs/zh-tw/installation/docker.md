# 選擇 Docker Compose 部署方式

[文件首頁](../README.md) › [安裝與部署](README.md) · [English](../../en/installation/docker.md)

在 Linux x64 上部署，只有 Gateway 對外開放連接埠。請保留完整的 `docker/` 目錄與子目錄。單機試用可直接[產生首次設定](#credentials)，再[啟動平台](start.md)。已有部署先看[升級注意事項](storage.md)。

<a id="modules"></a>

## 選擇要在本機啟動的服務

在 `docker/` 複製 [.env.example](../../../docker/.env.example) 為 `.env`，填入不同的 SQL 和 RabbitMQ 密碼，另設至少 32 個字元的隨機 `VIGILOOM_SETUP_TOKEN`。在檔案裡保留下列兩行，**使用外部服務時，從第二行移除對應的檔名並設定連線**。

```dotenv
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/sqlserver.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml
```

[compose.yaml](../../../docker/compose.yaml) 必須排第一，檔名之間用逗號分隔，不加空格。沒有指定 `COMPOSE_FILE` 或 `-f` 時，Compose 會自動載入 [compose.override.yaml](../../../docker/compose.override.yaml)，啟動全部內建服務。單獨指定 `COMPOSE_FILE=compose.yaml` 則代表三者都在外部。請使用容器連得到的位址，`localhost` 指容器本身。

| 內建時保留 | 改用外部時填寫 |
| --- | --- |
| [infrastructure/sqlserver.yaml](../../../docker/infrastructure/sqlserver.yaml) | [先準備八個資料庫](#external-sql)，設定 SQL 位址、帳號、密碼。所有組合都會執行 `migrator` |
| [infrastructure/rabbitmq.yaml](../../../docker/infrastructure/rabbitmq.yaml) | 設定 `VIGILOOM_RABBITMQ_HOST`、`VIGILOOM_RABBITMQ_USER`、`VIGILOOM_RABBITMQ_PASSWORD`。可調整 `VIGILOOM_RABBITMQ_PORT`（預設 5672）與 `VIGILOOM_RABBITMQ_VHOST`（預設 `/`）。先建立 Virtual Host 並授予帳號設定、讀寫權限。目前使用未加密 AMQP，限可信網路，指定 5671 不會開啟 TLS |
| [infrastructure/garnet.yaml](../../../docker/infrastructure/garnet.yaml) | 用 `VIGILOOM_GARNET_CONNECTION` 提供完整連線字串，例如 `'cache.example.com:6379,password=replace-me'` |

例如已有 SQL Server 和 RabbitMQ，只要平台代管 Garnet，請在 `.env` 修改下列項目，其他設定保留。

```dotenv
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/garnet.yaml
VIGILOOM_SQL_SERVER='sql.example.com,1433'
VIGILOOM_SQL_USER=vigiloom
VIGILOOM_SQL_PASSWORD='replace-sql-password'
VIGILOOM_RABBITMQ_HOST=mq.example.com
VIGILOOM_RABBITMQ_USER=vigiloom
VIGILOOM_RABBITMQ_PASSWORD='replace-mq-password'
VIGILOOM_RABBITMQ_VHOST=/vigiloom
```

<a id="source"></a>

## 準備檔案與映像版本

- **指定版本**　從 [GitHub Releases](https://github.com/ChengYen-Tang/Vigiloom/releases) 下載 `vigiloom-deployment-<version>.tar.gz`，解壓後進入 `docker/`。發布包的 `.env.example` 已指定 `VIGILOOM_IMAGE_TAG`，保留該值就能使用對應版本的 11 個 Vigiloom 映像。
- **追蹤 latest**　儲存庫的 `.env.example` 預設使用 `latest`。這個標籤指向的版本可能改變，執行 `pull` 再 `up` 才會套用拉回來的映像。需要重現部署時，建議指定完整版本號，省略 `server-v`。
- **從原始碼建置**　取得完整儲存庫後進入 `docker/`。部署壓縮檔沒有 `compose.dev.yaml` 和原始碼。開發版從各服務的 Dockerfile 建置 `vigiloom-preview-*:local`，`VIGILOOM_IMAGE_TAG` 不會切換這些映像的版本。SQL Server、RabbitMQ 和 Garnet 仍使用預建映像。

**只有從原始碼建置時**，才在 `COMPOSE_FILE` 最後加上 `,compose.dev.yaml`，其餘服務沿用上面的選擇。全部內建的開發環境可用下列設定，再依[啟動步驟](start.md#source)建置。

```dotenv
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/sqlserver.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml,compose.dev.yaml
```

預設專案名稱為 `vigiloom`。如果開發環境和正式環境在同一台主機，請在開發用的 `.env` 設定獨立的 `COMPOSE_PROJECT_NAME`、`VIGILOOM_HTTP_PORT` 和 `VIGILOOM_HTTPS_PORT`，並調整 `VIGILOOM_NETWORK_SUBNET`、`VIGILOOM_DYNAMIC_IP_RANGE` 和 `VIGILOOM_GATEWAY_IP`，使用不重疊的網段，避免共用資料或搶用連接埠。既有環境請先看[資料保存與升級](storage.md)。

若有設定 `VIGILOOM_HTTP_BIND` 或 `VIGILOOM_HTTPS_BIND`，對應的連接埠會優先使用這兩個設定。

<a id="external-sql"></a>

## 使用現有 SQL Server

1. 在目標 SQL Server 2019 以上的執行個體，用 SSMS 或 sqlcmd 執行 [initialize-databases.sql](../../../docker/scripts/initialize-databases.sql)。預設略過已存在的資料庫。若已自行建立，請核對[隔離設定](databases.md)。設定 `@ConfigureExisting = 1` 也會套用 SIMPLE 復原模式與自動收縮，請先確認備份需求。
2. 在 `.env` 填入容器能連到的 `VIGILOOM_SQL_SERVER`（例如 `sql.example.com,1433`）、`VIGILOOM_SQL_USER` 和 `VIGILOOM_SQL_PASSWORD`。該帳號需要八個資料庫的結構移轉權限。分開使用移轉與執行帳號時，可依 [Docker 設定說明](../../../docker/README.md) 指定各資料庫的連線字串。
3. [以外部 SQL 模式啟動](start.md#external-sql)，確認 `migrator` 成功結束。

<a id="credentials"></a>

## 自動產生內建 SQL Server 的首次設定

若尚未建立 `.env`，可在 `docker/` 用 Bash 和 OpenSSL 執行下列指令。先在同一個 shell 設定 `version=版本號`，完整版本號請省略 `server-v`。開發版請用 `version=local`，產生後依[原始碼建置說明](#source)加入開發檔。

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
COMPOSE_PATH_SEPARATOR=,
COMPOSE_FILE=compose.yaml,infrastructure/sqlserver.yaml,infrastructure/rabbitmq.yaml,infrastructure/garnet.yaml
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
